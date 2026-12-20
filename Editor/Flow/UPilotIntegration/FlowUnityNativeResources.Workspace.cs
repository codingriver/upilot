using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;

namespace CodingRiver.UPilot.Flow
{
    internal sealed partial class FlowUnityNativeResources
    {
        [Serializable] private sealed class WorkspaceFile { public string path, content; }
        [Serializable] private sealed class WorkspaceManifest
        {
            public string owner, directory, marker; public bool importAssets;
            public WorkspaceFile[] files; public string[] ownedPaths;
        }
        private FlowNativeResourceObservation PrepareWorkspace(FlowNativeResourceRequest request)
        {
            var root = FlowCapabilityJson.Object(request.PayloadJson, "importAssets", "files", "ownedPaths");
            var manifest = UnityEngine.JsonUtility.FromJson<WorkspaceManifest>(request.PayloadJson);
            manifest.files ??= Array.Empty<WorkspaceFile>(); manifest.ownedPaths ??= Array.Empty<string>();
            if (manifest.files.Length + manifest.ownedPaths.Length > 64) throw new FormatException("FLOW_WORKSPACE_FILE_LIMIT");
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string path in manifest.files.Select(f => f?.path).Concat(manifest.ownedPaths))
            {
                if (string.IsNullOrWhiteSpace(path) || path.Length > 200 || path.Contains("\\") || path.Contains(":")
                    || path.Split('/').Any(p => p == "" || p == "." || p == ".." || p.StartsWith(".", StringComparison.Ordinal) || p.EndsWith(".") || p.EndsWith(" ") || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                    || path.EndsWith(".meta", StringComparison.OrdinalIgnoreCase) || !paths.Add(path))
                    throw new FormatException("FLOW_WORKSPACE_RELATIVE_PATH_INVALID");
                if (manifest.importAssets && new[] { ".cs", ".asmdef", ".asmref", ".rsp", ".dll" }.Contains(Path.GetExtension(path).ToLowerInvariant()))
                    throw new FormatException("FLOW_WORKSPACE_CODE_IMPORT_FORBIDDEN");
            }
            if (manifest.files.Sum(f => (long)new UTF8Encoding(false, true).GetByteCount(f.content ?? "")) > 1024 * 1024)
                throw new FormatException("FLOW_WORKSPACE_CONTENT_LIMIT");
            manifest.owner = request.RunId + ":" + request.ResourceId;
            manifest.marker = Guid.NewGuid().ToString("N");
            manifest.directory = SafePath(Path.Combine(_projectRoot, manifest.importAssets ? UPilotOutputPaths.ImportedWorkspaces : UPilotOutputPaths.FlowWorkspaces, manifest.marker));
            return Result(new Facts { runId = request.RunId, instanceId = request.InstanceId, resourceId = request.ResourceId,
                editorIdentity = _editorIdentity, path = manifest.directory, manifestJson = Encode(manifest) });
        }
        private FlowNativeResourceObservation ExecuteWorkspaceImport(FlowCommittedResourcePhase phase, Action guard)
        {
            FlowExecutionService.RequireMainThread();
            var facts = Decode<Facts>(phase.OwnedFactsJson); Identity(phase.Resource, facts);
            if (phase.Operation != FlowNativeResourceOperation.Import) throw new InvalidOperationException("FLOW_WORKSPACE_IMPORT_PHASE_REQUIRED");
            var manifest = Decode<WorkspaceManifest>(facts.manifestJson);
            if (manifest.importAssets)
            {
                guard();
                AssetDatabase.ImportAsset("Assets/__UPilotFlowWorkspaces/" + manifest.marker, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ImportRecursive);
            }
            return Result(facts);
        }
        private FlowNativeResourceObservation ExecuteWorkspaceDisk(FlowCommittedResourcePhase phase, Action guard)
        {
            var facts = Decode<Facts>(phase.OwnedFactsJson); Identity(phase.Resource, facts);
            var manifest = Decode<WorkspaceManifest>(facts.manifestJson);
            string directory = SafePath(manifest.directory), marker = Path.Combine(directory, ".flow-owner");
            // A release reports its own outcome. The accepted create/verify fault remains in the original Step/journal.
            if (phase.Operation == FlowNativeResourceOperation.Release)
                facts.nativeErrorCode = facts.nativeErrorType = facts.nativeErrorStack = "";
            try
            {
                RejectReparseParents(Path.Combine(directory, "_probe")); guard();
                if (phase.Operation == FlowNativeResourceOperation.Acquire)
                {
                    if (Directory.Exists(directory) || File.Exists(directory) || File.Exists(directory + ".meta")) throw new IOException("FLOW_WORKSPACE_ALREADY_EXISTS");
                    Directory.CreateDirectory(directory); guard();
                    File.WriteAllText(marker, manifest.owner, new UTF8Encoding(false));
                    foreach (var file in manifest.files)
                    {
                        string target = SafePath(Path.Combine(directory, file.path)); RejectReparseParents(target); guard();
                        Directory.CreateDirectory(Path.GetDirectoryName(target));
                        using var stream = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                        byte[] bytes = new UTF8Encoding(false, true).GetBytes(file.content ?? ""); stream.Write(bytes, 0, bytes.Length);
                    }
                    facts.acquired = true; return Result(facts);
                }
                if (phase.Operation == FlowNativeResourceOperation.Release && !Directory.Exists(directory)
                    && !File.Exists(directory) && !File.Exists(directory + ".meta"))
                {
                    facts.released = facts.terminal = facts.verified = true; return Result(facts);
                }
                if (!File.Exists(marker) || File.ReadAllText(marker) != manifest.owner) throw new IOException("FLOW_WORKSPACE_OWNER_MARKER_MISMATCH");
                if (phase.Operation == FlowNativeResourceOperation.Verify)
                {
                    foreach (var file in manifest.files)
                    {
                        string target = Path.Combine(directory, file.path); RejectReparseParents(target); guard();
                        byte[] expected = new UTF8Encoding(false, true).GetBytes(file.content ?? "");
                        using var input = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read);
                        if (input.Length != expected.Length) throw new IOException("FLOW_WORKSPACE_READBACK_MISMATCH");
                        using var reader = new BinaryReader(input);
                        if (!reader.ReadBytes(expected.Length).SequenceEqual(expected)) throw new IOException("FLOW_WORKSPACE_READBACK_MISMATCH");
                    }
                    facts.terminal = facts.verified = true; return Result(facts);
                }
                if (phase.Operation != FlowNativeResourceOperation.Release) throw new InvalidOperationException("FLOW_WORKSPACE_OPERATION_INVALID");
                // Validate the complete inventory before deleting any file; never follow a junction.
                var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { marker };
                var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { directory };
                foreach (string relative in manifest.files.Select(f => f.path).Concat(manifest.ownedPaths))
                {
                    string file = Path.Combine(directory, relative).Replace('/', Path.DirectorySeparatorChar);
                    allowed.Add(file); if (manifest.importAssets) allowed.Add(file + ".meta");
                    for (string parent = Path.GetDirectoryName(file); parent != null && parent.StartsWith(directory, StringComparison.OrdinalIgnoreCase); parent = Path.GetDirectoryName(parent))
                    { directories.Add(parent); if (manifest.importAssets) allowed.Add(parent + ".meta"); }
                }
                var inventory = new List<string>();
                void Visit(string folder)
                {
                    RejectReparseParents(Path.Combine(folder, "_probe")); guard();
                    foreach (string entry in Directory.EnumerateFileSystemEntries(folder))
                    {
                        var attributes = File.GetAttributes(entry);
                        if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("FLOW_WORKSPACE_REPARSE_POINT");
                        if ((attributes & FileAttributes.Directory) != 0)
                        { if (!directories.Contains(entry)) throw new IOException("FLOW_WORKSPACE_UNOWNED_DIRECTORY"); Visit(entry); }
                        else { if (!allowed.Contains(entry)) throw new IOException("FLOW_WORKSPACE_UNOWNED_FILE"); inventory.Add(entry); }
                    }
                }
                Visit(directory);
                foreach (string file in inventory.Where(f => f != marker)) { guard(); File.Delete(file); }
                foreach (string folder in directories.Where(Directory.Exists).OrderByDescending(f => f.Length))
                {
                    guard(); if (folder == directory) { File.Delete(marker); } Directory.Delete(folder, false);
                }
                if (manifest.importAssets && File.Exists(directory + ".meta")) { guard(); RejectReparseParents(directory + ".meta"); DeleteFileWithRetry(directory + ".meta", guard); }
                if (Directory.Exists(directory) || File.Exists(directory + ".meta")) throw new IOException("FLOW_WORKSPACE_RELEASE_UNVERIFIED");
                facts.released = facts.terminal = facts.verified = true; return Result(facts);
            }
            catch (Exception error) { facts.terminal = facts.verified = false; return Result(facts, "FLOW_WORKSPACE_IO_UNVERIFIED", error); }
        }
        // AssetDatabase import can briefly keep the workspace .meta open after the
        // synchronous import. Retry a small, bounded number of times without
        // changing ownership or marking a failed release verified.
        internal static void DeleteFileWithRetry(string path, Action guard, Action<string, Action> delete = null, int attempts = 4, int delayMs = 50)
        {
            for (int attempt = 0; ; attempt++)
            {
                guard();
                try
                {
                    if (delete == null) File.Delete(path);
                    else delete(path, guard);
                    return;
                }
                catch (IOException) when (attempt + 1 < attempts)
                {
                    System.Threading.Thread.Sleep(delayMs);
                }
            }
        }
    }
}
