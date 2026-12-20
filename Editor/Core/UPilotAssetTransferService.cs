using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace CodingRiver.UPilot
{
    [Serializable]
    public sealed class AssetTransferBatchResultPayload
    {
        public bool ok, verified, changed, refreshAttempted, refreshed;
        public string status = "running", operation, batchId, requestId, receiptPath;
        public string refreshStatus = "not_requested", error = "", stage = "preflight";
        public bool compilationVerified; // Refresh is not compilation acceptance.
        public int total, succeeded, failed, skipped;
        public List<AssetMutationResultPayload> results = new List<AssetMutationResultPayload>();
    }

    // Per-call fault injection keeps tests from changing another request's dependencies.
    internal sealed class AssetTransferHooks
    {
        public Action RequireReady, Refresh, DisallowAutoRefresh, AllowAutoRefresh;
        public Func<int, CancellationToken, Task> BeforeItemIO;
        public Action<int> AfterAssetIO;
    }

    /// <summary>File/meta transfers only. Unity owns GUID assignment during the final Refresh.</summary>
    internal static partial class UPilotAssetTransferService
    {
        private static int _occupied;
        private static readonly Regex MetaGuid = new Regex(@"^guid: ([0-9a-fA-F]{32})[ \t]*\r?$", RegexOptions.Multiline);

        private sealed class Entry
        {
            public string source, destination, sourceAbsolute, destinationAbsolute, guid, hash, metaHash;
            public bool folder;
        }

        private sealed class Item
        {
            public string source, destination, sourceAbsolute, destinationAbsolute, parent;
            public bool folder;
            public readonly List<Entry> entries = new List<Entry>();
        }

        internal static void RequireReady()
        {
            UPilotPlayModeCompilePolicy.RequireEditMode("asset transfer");
            UPilotEditorAutomationService.RequireMutationAllowed();
        }

        // Shared by the standalone refresh command and transfers. Call only on the main thread.
        internal static void RefreshAssets()
        {
            UPilotPlayModeCompilePolicy.RequireEditMode("asset.refresh");
            if (EditorApplication.isCompiling || EditorApplication.isUpdating)
                throw new InvalidOperationException("Editor is compiling or updating; asset refresh was not dispatched.");
            AssetDatabase.Refresh();
        }

        internal static async Task<AssetTransferBatchResultPayload> TransferAsync(
            IReadOnlyList<AssetPathPairPayload> items, bool move, string receiptId = null,
            CancellationToken token = default, AssetTransferHooks hooks = null)
        {
            // This entry is invoked on the Unity main thread. All awaits retain that context.
            var result = new AssetTransferBatchResultPayload {
                operation = move ? "asset.move" : "asset.copy", batchId = Guid.NewGuid().ToString("N"),
                requestId = receiptId ?? "", total = items?.Count ?? 0 };
            if (items != null)
                foreach (var pair in items)
                    result.results.Add(new AssetMutationResultPayload { ok = false, status = "skipped",
                        operation = result.operation, sourcePath = pair?.sourcePath,
                        destinationPath = pair?.destinationPath });
            if (Interlocked.CompareExchange(ref _occupied, 1, 0) != 0)
            {
                result.status = "failed";
                result.error = "Another asset transfer is still active.";
                Logger.LogError("ASSET", "Asset transfer rejected: " + result.error);
                Finish(result);
                return result;
            }

            bool suppressed = false;
            bool reloadLocked = false;
            bool subscribed = false;
            string project = null;
            List<Item> prepared = null;
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            cancellation.CancelAfter(TimeSpan.FromSeconds(30));
            var ct = cancellation.Token;
            void CheckReady() { ct.ThrowIfCancellationRequested(); RequireReady(); hooks?.RequireReady?.Invoke(); }
            void ReleaseRefresh()
            {
                if (!suppressed) return;
                suppressed = false;
                if (hooks?.AllowAutoRefresh != null) hooks.AllowAutoRefresh();
                else AssetDatabase.AllowAutoRefresh();
            }
            void ReleaseReload()
            {
                if (!reloadLocked) return;
                reloadLocked = false;
                EditorApplication.UnlockReloadAssemblies();
            }
            void ModeChanged(PlayModeStateChange state)
            {
                if (state != PlayModeStateChange.EnteredEditMode) cancellation.Cancel();
            }
            void BeforeReload()
            {
                // The persisted pre-refresh receipt remains unverified if this domain disappears.
                cancellation.Cancel();
                try { ReleaseRefresh(); }
                catch (Exception ex) { Logger.LogException(ex); }
            }
            try
            {
                CheckReady();
                if (items == null || items.Count == 0)
                    throw new ArgumentException("A non-empty list of sourcePath/destinationPath pairs is required.");
                project = Path.GetDirectoryName(Application.dataPath);
                result.receiptPath = Path.Combine(UPilotOutputPaths.Resolve(UPilotOutputPaths.AssetTransfers, project), result.batchId + ".json");
                // Copy caller data before suspending: accepted membership never changes.
                var frozen = items.Select(p => p == null ? null : new AssetPathPairPayload {
                    sourcePath = p.sourcePath, destinationPath = p.destinationPath }).ToArray();
                prepared = await Task.Run(() => Prepare(project, frozen, ct), ct);
                CheckReady();
                ValidateDatabase(prepared);
                for (int i = 0; i < prepared.Count; i++)
                {
                    result.results[i].sourceGuid = prepared[i].entries[0].guid;
                    result.results[i].assetType = AssetDatabase.GetMainAssetTypeAtPath(prepared[i].source)?.FullName ?? "Unknown";
                }
                // A domain must not disappear while a worker is mutating an asset/meta pair.
                // This only delays assembly reload; it never blocks the Editor update loop.
                EditorApplication.LockReloadAssemblies();
                reloadLocked = true;
                await PersistAsync(result);
                CheckReady();
                if (hooks?.DisallowAutoRefresh != null) hooks.DisallowAutoRefresh();
                else AssetDatabase.DisallowAutoRefresh();
                suppressed = true;
                EditorApplication.playModeStateChanged += ModeChanged;
                AssemblyReloadEvents.beforeAssemblyReload += BeforeReload;
                subscribed = true;

                for (int i = 0; i < prepared.Count; i++)
                {
                    int index = i;
                    var item = prepared[i];
                    var receipt = result.results[i];
                    try
                    {
                        CheckReady();
                        if (hooks?.BeforeItemIO != null)
                            await Task.Run(() => hooks.BeforeItemIO(index, ct), ct);
                        CheckReady();
                        ValidateDatabase(new List<Item> { item });
                        result.stage = "file_operation";
                        receipt.status = "running";
                        // Persist dispatch intent before any project mutation; never replay this receipt.
                        await PersistAsync(result);
                        CheckReady();
                        await Task.Run(() => TransferFiles(item, move, receipt, index, hooks, ct), ct);
                        receipt.saved = true;
                        receipt.status = "unverified";
                    }
                    catch (Exception ex)
                    {
                        receipt.status = ex is OperationCanceledException ? "cancelled" : "failed";
                        receipt.error = ex.Message;
                        result.error = ex.Message;
                        if (ex is OperationCanceledException) result.status = "cancelled";
                        if (!(ex is OperationCanceledException))
                            Logger.LogException(new IOException(result.operation + " failed for " + item.source + " -> " + item.destination, ex));
                        await PersistAsync(result);
                        break;
                    }
                    await PersistAsync(result);
                }

                result.changed = result.results.Any(r => r.changed);
                if (result.changed)
                {
                    // A cancellation/mode change cannot initiate a new import or repair operation.
                    CheckReady();
                    result.stage = "before_refresh";
                    result.refreshStatus = "pending";
                    await PersistAsync(result);
                    CheckReady();
                    ReleaseReload();
                    CheckReady();
                    result.refreshAttempted = true;
                    if (hooks?.Refresh != null) hooks.Refresh();
                    else RefreshAssets();
                    result.refreshed = true;
                    result.refreshStatus = "completed";
                    result.stage = "verifying";
                    // The compiler may now be active. Verification reads identities; it never requests compilation.
                    ct.ThrowIfCancellationRequested();
                    var disk = await Task.Run(() => ObserveDestinations(prepared, move, ct), ct);
                    ct.ThrowIfCancellationRequested();
                    Verify(prepared, result, disk, move);
                }
            }
            catch (OperationCanceledException)
            {
                result.status = "cancelled";
                result.error = "Asset transfer was cancelled, timed out, or interrupted by an Editor mode/domain change; inspect the retained receipt.";
                if (!result.refreshed) result.refreshStatus = "not_completed";
                foreach (var item in result.results.Where(r => r.status == "running")) item.status = "unverified";
            }
            catch (Exception ex)
            {
                result.status = "failed";
                result.error = ex.Message;
                if (result.refreshAttempted && !result.refreshed) result.refreshStatus = "failed";
                Logger.LogException(new InvalidOperationException(result.operation + " failed during " + result.stage + ". Inspect the receipt; do not replay the operation.", ex));
            }
            finally
            {
                if (subscribed)
                {
                    EditorApplication.playModeStateChanged -= ModeChanged;
                    AssemblyReloadEvents.beforeAssemblyReload -= BeforeReload;
                }
                try { ReleaseRefresh(); }
                catch (Exception ex)
                {
                    result.status = "failed";
                    result.error = "Restoring automatic refresh failed: " + ex.Message;
                    Logger.LogException(ex);
                }
                Finish(result);
                try { if (!string.IsNullOrEmpty(result.receiptPath)) await PersistAsync(result); }
                catch (Exception ex)
                {
                    result.ok = result.verified = false;
                    result.status = "failed";
                    result.error = "Saving the terminal asset transfer receipt failed: " + ex.Message;
                    Finish(result);
                    Logger.LogException(ex);
                }
                try { ReleaseReload(); }
                catch (Exception ex)
                {
                    result.status = "failed";
                    result.error = "Releasing the assembly reload lock failed: " + ex.Message;
                    Finish(result);
                    Logger.LogException(ex);
                }
                Interlocked.Exchange(ref _occupied, 0);
            }
            return result;
        }

        private static void Finish(AssetTransferBatchResultPayload result)
        {
            result.changed = result.results.Any(r => r.changed);
            result.succeeded = result.results.Count(r => r.ok && r.verified);
            bool successful = result.status != "failed" && result.status != "cancelled"
                && result.total > 0 && result.succeeded == result.total && result.refreshed;
            result.ok = result.verified = successful;
            result.status = successful ? "completed" : result.status == "cancelled" ? "cancelled" : "failed";
            foreach (var item in result.results)
            {
                item.batchId = result.batchId;
                item.receiptPath = result.receiptPath;
                item.refreshStatus = result.refreshStatus;
                item.refreshAttempted = result.refreshAttempted;
                item.refreshed = result.refreshed;
                if (!successful && result.total == 1)
                {
                    item.ok = item.verified = false;
                    if (string.IsNullOrEmpty(item.error)) item.error = result.error;
                    if (result.status == "cancelled" || item.status == "skipped" || item.status == "completed") item.status = result.status;
                }
            }
            result.succeeded = result.results.Count(r => r.ok && r.verified);
            result.failed = result.results.Count(r => r.status == "failed" || r.status == "cancelled");
            result.skipped = result.results.Count(r => r.status == "skipped");
        }

        private static Task PersistAsync(AssetTransferBatchResultPayload result)
        {
            // JsonUtility runs on the calling main thread; disk IO never does.
            string json = JsonUtility.ToJson(result, true);
            string path = result.receiptPath;
            return Task.Run(() => { Directory.CreateDirectory(Path.GetDirectoryName(path)); UPilotPortRegistry.AtomicWrite(path, json); });
        }

        private static string Absolute(string project, string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !path.StartsWith("Assets/", StringComparison.Ordinal)
                || path.EndsWith(".meta", StringComparison.OrdinalIgnoreCase) || path.IndexOf('\\') >= 0)
                throw new ArgumentException("An exact project-relative Assets/ path, not a .meta path, is required: " + path);
            foreach (string segment in path.Split('/'))
                if (segment.Length == 0 || segment == "." || segment == ".." || segment != segment.Trim()
                    || segment.EndsWith(".", StringComparison.Ordinal) || segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                    || segment.Any(char.IsControl)) throw new ArgumentException("Non-canonical asset path: " + path);
            string full = Path.GetFullPath(Path.Combine(project, path));
            string root = Path.GetFullPath(Path.Combine(project, "Assets")) + Path.DirectorySeparatorChar;
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Asset path escapes Assets: " + path);
            UPilotPlayModeCompilePolicy.RejectLinks(full);
            UPilotPlayModeCompilePolicy.RejectLinks(full + ".meta");
            return full;
        }

        private static bool Overlaps(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase)
            || a.StartsWith(b + "/", StringComparison.OrdinalIgnoreCase) || b.StartsWith(a + "/", StringComparison.OrdinalIgnoreCase);

        private static List<Item> Prepare(string project, AssetPathPairPayload[] pairs, CancellationToken ct)
        {
            var paths = new List<string>();
            var result = new List<Item>();
            foreach (var pair in pairs)
            {
                ct.ThrowIfCancellationRequested();
                if (pair == null) throw new ArgumentException("Asset path pair cannot be null.");
                var item = new Item { source = pair.sourcePath, destination = pair.destinationPath,
                    sourceAbsolute = Absolute(project, pair.sourcePath), destinationAbsolute = Absolute(project, pair.destinationPath) };
                foreach (string path in new[] { item.source, item.destination })
                {
                    if (paths.Any(p => Overlaps(p, path))) throw new ArgumentException("Source/destination paths overlap within the batch: " + path);
                    paths.Add(path);
                }
                RequireAbsent(item.destinationAbsolute);
                RequireAbsent(item.destinationAbsolute + ".meta");
                item.parent = item.destination.Substring(0, item.destination.LastIndexOf('/'));
                if (!Directory.Exists(Path.GetDirectoryName(item.destinationAbsolute)))
                    throw new DirectoryNotFoundException("Destination parent must already exist: " + item.parent);
                item.folder = (File.GetAttributes(item.sourceAbsolute) & FileAttributes.Directory) != 0;
                Collect(item, item.sourceAbsolute, "", ct);
                result.Add(item);
            }
            return result;
        }

        private static void RequireAbsent(string path)
        {
            try { File.GetAttributes(path); }
            catch (FileNotFoundException) { return; }
            catch (DirectoryNotFoundException) { return; }
            throw new IOException("Destination already exists: " + path);
        }

        private static void Collect(Item item, string absolute, string suffix, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            UPilotPlayModeCompilePolicy.RejectLinks(absolute);
            UPilotPlayModeCompilePolicy.RejectLinks(absolute + ".meta");
            bool folder = (File.GetAttributes(absolute) & FileAttributes.Directory) != 0;
            string guid = ReadGuid(absolute + ".meta");
            item.entries.Add(new Entry { source = item.source + suffix, destination = item.destination + suffix,
                sourceAbsolute = absolute, destinationAbsolute = item.destinationAbsolute + suffix.Replace('/', Path.DirectorySeparatorChar),
                folder = folder, guid = guid, hash = folder ? "" : Hash(absolute), metaHash = Hash(absolute + ".meta") });
            if (!folder) return;
            foreach (string child in Directory.EnumerateFileSystemEntries(absolute).OrderBy(p => p, StringComparer.Ordinal))
            {
                if (child.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
                {
                    // Orphan metadata is not an asset and must not be silently replicated.
                    File.GetAttributes(child.Substring(0, child.Length - 5));
                    continue;
                }
                Collect(item, child, suffix + "/" + Path.GetFileName(child), ct);
            }
        }

        private static string ReadGuid(string meta)
        {
            var matches = MetaGuid.Matches(File.ReadAllText(meta));
            if (matches.Count != 1) throw new IOException("Asset .meta must contain exactly one valid top-level GUID: " + meta);
            return matches[0].Groups[1].Value.ToLowerInvariant();
        }

        private static string Hash(string path)
        {
            using var stream = File.OpenRead(path);
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }

        private static void ValidateDatabase(List<Item> items)
        {
            var sourcePaths = new HashSet<string>(items.SelectMany(i => i.entries.Select(e => e.source)), StringComparer.OrdinalIgnoreCase);
            foreach (var item in items)
            {
                if (!AssetDatabase.IsValidFolder(item.parent)) throw new IOException("Destination parent is not an imported asset folder: " + item.parent);
                if (!string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(item.destination, AssetPathToGUIDOptions.OnlyExistingAssets)))
                    throw new IOException("Destination is already registered in AssetDatabase: " + item.destination);
                foreach (var entry in item.entries)
                {
                    if (AssetDatabase.AssetPathToGUID(entry.source, AssetPathToGUIDOptions.OnlyExistingAssets) != entry.guid
                        || AssetDatabase.GUIDToAssetPath(entry.guid) != entry.source
                        || AssetDatabase.IsValidFolder(entry.source) != entry.folder)
                        throw new IOException("Source file/meta/AssetDatabase identity is inconsistent: " + entry.source);
                    var importer = AssetImporter.GetAtPath(entry.source);
                    if (importer != null && EditorUtility.IsDirty(importer)) throw new IOException("Source importer has unsaved changes: " + entry.source);
                }
            }
            foreach (var obj in Resources.FindObjectsOfTypeAll<UnityEngine.Object>())
                if (obj != null && EditorUtility.IsDirty(obj) && sourcePaths.Contains(AssetDatabase.GetAssetPath(obj)))
                    throw new IOException("Source asset has unsaved changes: " + AssetDatabase.GetAssetPath(obj));
            for (int i = 0; i < EditorSceneManager.sceneCount; i++)
            {
                var scene = EditorSceneManager.GetSceneAt(i);
                if (scene.isDirty && sourcePaths.Contains(scene.path)) throw new IOException("Source scene has unsaved changes: " + scene.path);
            }
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (stage != null && stage.scene.isDirty && sourcePaths.Contains(stage.assetPath))
                throw new IOException("Source Prefab stage has unsaved changes: " + stage.assetPath);
        }

        private static void ConfirmSource(Item item, CancellationToken ct)
        {
            var current = new Item { source = item.source, destination = item.destination,
                sourceAbsolute = item.sourceAbsolute, destinationAbsolute = item.destinationAbsolute };
            Collect(current, item.sourceAbsolute, "", ct);
            if (current.entries.Count != item.entries.Count) throw new IOException("Source tree changed after preflight: " + item.source);
            for (int i = 0; i < current.entries.Count; i++)
            {
                var a = current.entries[i]; var b = item.entries[i];
                if (a.source != b.source || a.folder != b.folder || a.hash != b.hash || a.metaHash != b.metaHash)
                    throw new IOException("Source changed after preflight: " + b.source);
            }
            RequireAbsent(item.destinationAbsolute);
            RequireAbsent(item.destinationAbsolute + ".meta");
            UPilotPlayModeCompilePolicy.RejectLinks(item.destinationAbsolute);
        }

        private static void TransferFiles(Item item, bool move, AssetMutationResultPayload result, int index,
            AssetTransferHooks hooks, CancellationToken ct)
        {
            ConfirmSource(item, ct);
            bool assetCompleted = false, metaCompleted = false;
            var createdFiles = new List<string>();
            var createdDirectories = new List<string>();
            try
            {
                ct.ThrowIfCancellationRequested();
                if (move)
                {
                    if (item.folder) Directory.Move(item.sourceAbsolute, item.destinationAbsolute);
                    else File.Move(item.sourceAbsolute, item.destinationAbsolute);
                }
                else if (item.folder)
                {
                    foreach (var entry in item.entries)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (entry.folder)
                        {
                            RequireAbsent(entry.destinationAbsolute);
                            Directory.CreateDirectory(entry.destinationAbsolute);
                            createdDirectories.Add(entry.destinationAbsolute);
                        }
                        else
                        {
                            File.Copy(entry.sourceAbsolute, entry.destinationAbsolute, false);
                            createdFiles.Add(entry.destinationAbsolute);
                        }
                        if (entry != item.entries[0])
                        {
                            File.Copy(entry.sourceAbsolute + ".meta", entry.destinationAbsolute + ".meta", false);
                            createdFiles.Add(entry.destinationAbsolute + ".meta");
                        }
                        result.changed = true;
                    }
                }
                else
                {
                    File.Copy(item.sourceAbsolute, item.destinationAbsolute, false);
                    createdFiles.Add(item.destinationAbsolute);
                }
                assetCompleted = result.changed = true;
                hooks?.AfterAssetIO?.Invoke(index);
                ct.ThrowIfCancellationRequested();
                if (move) File.Move(item.sourceAbsolute + ".meta", item.destinationAbsolute + ".meta");
                else
                {
                    File.Copy(item.sourceAbsolute + ".meta", item.destinationAbsolute + ".meta", false);
                    createdFiles.Add(item.destinationAbsolute + ".meta");
                }
                metaCompleted = true;
            }
            catch (Exception original)
            {
                try
                {
                    // Restore this item only; prior successful items are never replayed or rolled back.
                    if (move && assetCompleted && !metaCompleted)
                    {
                        RequireAbsent(item.sourceAbsolute);
                        RequireAbsent(item.destinationAbsolute + ".meta");
                        VerifyDestinationBytes(item, false);
                        if (item.folder) Directory.Move(item.destinationAbsolute, item.sourceAbsolute);
                        else File.Move(item.destinationAbsolute, item.sourceAbsolute);
                    }
                    else if (!move)
                    {
                        // Only successful, content-matching writes belong to this operation.
                        foreach (string file in createdFiles.AsEnumerable().Reverse())
                        {
                            string source = item.sourceAbsolute + file.Substring(item.destinationAbsolute.Length);
                            if (Hash(file) != Hash(source)) throw new IOException("Partial destination changed; it was not removed: " + file);
                            File.Delete(file);
                        }
                        foreach (string directory in createdDirectories.AsEnumerable().Reverse()) Directory.Delete(directory, false);
                    }
                    // A failed native call can have unknown partial effects: retain actual observations.
                    result.changed = File.Exists(item.destinationAbsolute) || Directory.Exists(item.destinationAbsolute)
                        || File.Exists(item.destinationAbsolute + ".meta") || !File.Exists(item.sourceAbsolute + ".meta")
                        || !File.Exists(item.sourceAbsolute) && !Directory.Exists(item.sourceAbsolute);
                }
                catch (Exception recovery)
                {
                    result.changed = true;
                    throw new AggregateException("Current asset/meta pair could not be restored; inspect the receipt and disk state.", original, recovery);
                }
                throw;
            }
        }

        private static void VerifyDestinationBytes(Item item, bool includeRootMeta)
        {
            foreach (var entry in item.entries)
            {
                if (entry.folder) { if (!Directory.Exists(entry.destinationAbsolute)) throw new IOException("Missing moved directory."); }
                else if (Hash(entry.destinationAbsolute) != entry.hash) throw new IOException("Destination changed during transfer.");
                if ((includeRootMeta || entry != item.entries[0]) && Hash(entry.destinationAbsolute + ".meta") != entry.metaHash)
                    throw new IOException("Destination metadata changed during transfer.");
            }
        }

        private sealed class Observation
        {
            public string sourceGuid, destinationGuid, hash, error;
            public bool sourceExists, destinationExists, sourceMetaExists, destinationMetaExists;
        }

        private static Dictionary<string, Observation> ObserveDestinations(List<Item> items, bool move, CancellationToken ct)
        {
            var result = new Dictionary<string, Observation>(StringComparer.Ordinal);
            foreach (var entry in items.SelectMany(i => i.entries))
            {
                ct.ThrowIfCancellationRequested();
                var observed = new Observation();
                result.Add(entry.destination, observed);
                try
                {
                    observed.sourceExists = entry.folder ? Directory.Exists(entry.sourceAbsolute) : File.Exists(entry.sourceAbsolute);
                    observed.destinationExists = entry.folder ? Directory.Exists(entry.destinationAbsolute) : File.Exists(entry.destinationAbsolute);
                    observed.sourceMetaExists = File.Exists(entry.sourceAbsolute + ".meta");
                    observed.destinationMetaExists = File.Exists(entry.destinationAbsolute + ".meta");
                    observed.sourceGuid = observed.sourceMetaExists ? ReadGuid(entry.sourceAbsolute + ".meta") : "";
                    observed.destinationGuid = observed.destinationMetaExists ? ReadGuid(entry.destinationAbsolute + ".meta") : "";
                    observed.hash = !entry.folder && observed.destinationExists ? Hash(entry.destinationAbsolute) : "";
                }
                catch (Exception ex) { observed.error = ex.ToString(); }
            }
            return result;
        }

        private static void Verify(List<Item> items, AssetTransferBatchResultPayload result,
            Dictionary<string, Observation> observations, bool move)
        {
            var destinationGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var originalGuids = new HashSet<string>(items.SelectMany(i => i.entries.Select(e => e.guid)), StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < items.Count; i++)
            {
                var receipt = result.results[i];
                if (receipt.status != "unverified") continue;
                try
                {
                    foreach (var entry in items[i].entries)
                    {
                        var observed = observations[entry.destination];
                        if (!string.IsNullOrEmpty(observed.error)) throw new IOException(observed.error);
                        if (!entry.folder && observed.hash != entry.hash)
                            throw new IOException("Destination content changed during transfer/import: " + entry.destination);
                        string guid = AssetDatabase.AssetPathToGUID(entry.destination, AssetPathToGUIDOptions.OnlyExistingAssets);
                        if (!observed.destinationExists || !observed.destinationMetaExists || string.IsNullOrEmpty(guid)
                            || guid != observed.destinationGuid || AssetDatabase.GUIDToAssetPath(guid) != entry.destination
                            || AssetDatabase.IsValidFolder(entry.destination) != entry.folder || !destinationGuids.Add(guid))
                            throw new IOException("Destination file/meta/AssetDatabase identity was not verified: " + entry.destination);
                        if (move)
                        {
                            if (observed.sourceExists || observed.sourceMetaExists || guid != entry.guid)
                                throw new IOException("Move did not preserve the original GUID and remove the original paths: " + entry.source);
                        }
                        else if (!observed.sourceExists || !observed.sourceMetaExists || observed.sourceGuid != entry.guid
                            || AssetDatabase.AssetPathToGUID(entry.source, AssetPathToGUIDOptions.OnlyExistingAssets) != entry.guid
                            || AssetDatabase.GUIDToAssetPath(entry.guid) != entry.source || originalGuids.Contains(guid))
                            throw new IOException("Unity did not preserve the source GUID and assign a unique copy GUID: " + entry.source);
                    }
                    var first = observations[items[i].destination];
                    receipt.destinationGuid = first.destinationGuid;
                    receipt.guidPreserved = receipt.sourceGuid == receipt.destinationGuid;
                    receipt.sha256 = first.hash;
                    receipt.assetType = AssetDatabase.GetMainAssetTypeAtPath(receipt.destinationPath)?.FullName ?? "Unknown";
                    receipt.ok = receipt.verified = true;
                    receipt.status = "completed";
                }
                catch (Exception ex)
                {
                    receipt.status = "failed";
                    receipt.error = ex.Message;
                    result.error = ex.Message;
                    Logger.LogException(new IOException("Asset transfer verification failed. GUIDs and references were not rewritten by UPilot.", ex));
                }
            }
        }
    }
}
