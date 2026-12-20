using System;
using System.Collections.Generic;
using CodingRiver.UPilot.Flow.Core;
using System.IO;
using System.Runtime.InteropServices;
using UnityEngine;

namespace CodingRiver.UPilot.Flow.Acceptance
{
    [FlowStep("upilot.acceptance.file_boundary", Subtitle = "文件边界夹具",
              Description = "创建并释放当前 Case 独占的大小、锁、链接或目录边界。")]
    public sealed class FileBoundaryFixtureStep : FlowObjectStepBase
    {
        private static readonly Dictionary<string, FileStream> Locks = new Dictionary<string, FileStream>();
        private const string Owned = "fingerprint.fixture.path";
        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateSymbolicLinkW(string link, string target, uint flags);
        [DllImport("libc", SetLastError = true)]
        private static extern int symlink(string target, string link);
        protected override FlowArgumentSchema Arguments =>
            new FlowArgumentSchema()
                .String("action", required: true, allowed: new[] { "create", "release" })
                .String("variant")
                .String("path");
        protected override FlowArgumentSchema Outputs => new FlowArgumentSchema().String("assetPath");
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext c)
        {
            if (c.Arguments.String("action") == "release")
            {
                if (Locks.TryGetValue(phase.RunId, out var stream))
                {
                    stream.Dispose();
                    Locks.Remove(phase.RunId);
                }
                if (c.Case.State.Contains(Owned))
                {
                    var path = c.Case.State.Get(Owned).String();
                    var kind = c.Case.State.Get(Owned + ".kind").String();
                    if (kind == "directory" && Directory.Exists(path))
                        Directory.Delete(path, false);
                    if (kind == "link" && File.Exists(path))
                    {
                        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
                            throw new IOException("Fixture link replaced.");
                        File.Delete(path);
                    }
                    if (kind == "asset" && File.Exists(path))
                    {
                        if (File.ReadAllText(path) != "abc" || File.Exists(path + ".meta"))
                            throw new IOException("Unexpected change to isolated unhashed fixture.");
                        File.Delete(path);
                    }
                }
                Succeed();
                return;
            }
            var folder = Path.GetFullPath(c.Arguments.String("path"));
            var workspaceRoot =
                Path.GetFullPath(Path.Combine(Application.dataPath, "..", UPilotOutputPaths.FlowWorkspaces));
            var legacyRoot = Path.GetFullPath(Path.Combine(Application.dataPath, "..", UPilotOutputPaths.LegacyFlowWorkspaces));
            var parent = Path.GetDirectoryName(folder);
            if (!(string.Equals(parent, workspaceRoot, StringComparison.OrdinalIgnoreCase) ||
                  string.Equals(parent, legacyRoot, StringComparison.OrdinalIgnoreCase)) ||
                !File.ReadAllText(Path.Combine(folder, ".flow-owner"))
                     .StartsWith(phase.RunId + ":", StringComparison.Ordinal))
                throw new IOException("Workspace owner mismatch.");
            var variant = c.Arguments.String("variant");
            var file = variant == "asset" ? Path.Combine(Application.dataPath,
                                                         "UPilot-fingerprint-" + Guid.NewGuid().ToString("N") + ".txt")
                                          : Path.Combine(folder, "probe.bin");
            if (File.Exists(file) || Directory.Exists(file))
                throw new IOException("Fixture collision.");
            c.Case.State.Set(Owned, file);
            c.Case.State.Set(Owned + ".kind", variant);
            switch (variant)
            {
            case "oversize":
                using (var f = new FileStream(file, FileMode.CreateNew, FileAccess.Write))
                    f.SetLength(64L * 1024 * 1024 + 1);
                break;
            case "locked":
                Locks.Add(phase.RunId, new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None));
                break;
            case "directory":
                Directory.CreateDirectory(file);
                break;
            case "link":
                var target = Path.Combine(folder, "seed.txt");
                bool made = Application.platform == RuntimePlatform.WindowsEditor ? CreateSymbolicLinkW(file, target, 2)
                                                                                  : symlink(target, file) == 0;
                if (!made)
                    throw new IOException("Cannot create test-owned symlink: " + Marshal.GetLastWin32Error());
                break;
            case "interleaved-replace":
                using (var writer = File.OpenWrite(file)) writer.WriteByte(97);
                using (var sample = FlowFileFingerprintLease.Read(workspaceRoot, file, 1024, false, default))
                {
                    // Replace at the verification boundary, never rely on scheduler timing. On Windows the still-open
                    // lease must deny the writer. On filesystems allowing rename, inode verification must reject it.
                    var replacement = Path.Combine(folder, "replacement.tmp");
                    File.WriteAllBytes(replacement, new byte[] { 98 });
                    try
                    {
                        bool replaced = false;
                        try
                        {
                            File.Replace(replacement, file, null);
                            replaced = true;
                        }
                        catch (IOException) when (Application.platform == RuntimePlatform.WindowsEditor)
                        {
                        }
                        if (replaced)
                        {
                            bool rejected = false;
                            try
                            {
                                sample.Verify();
                            }
                            catch (IOException)
                            {
                                rejected = true;
                            }
                            if (!rejected)
                                throw new Exception("Replacement was accepted.");
                        }
                        else
                        {
                            sample.Verify();
                            if (File.ReadAllBytes(file)[0] != 97)
                                throw new Exception("Original lease file changed.");
                        }
                    }
                    finally
                    {
                        if (File.Exists(replacement))
                            File.Delete(replacement);
                    }
                }
                using (var exclusive = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) {}
                break;
            case "absent-changed":
                using (var sample = FlowFileFingerprintLease.Read(workspaceRoot, file, 1024, true, default))
                {
                    using (File.Create(file)) {}
                    bool rejected = false;
                    try
                    {
                        sample.Verify();
                    }
                    catch (IOException)
                    {
                        rejected = true;
                    }
                    if (!rejected)
                        throw new Exception("Appearing file was accepted as missing.");
                }
                break;
            case "asset":
                using (var f = new FileStream(file, FileMode.CreateNew, FileAccess.Write))
                {
                    f.WriteByte(97);
                    f.WriteByte(98);
                    f.WriteByte(99);
                }
                c.PublishOutput("assetPath", "Assets/" + Path.GetFileName(file));
                break;
            default:
                throw new ArgumentOutOfRangeException("variant");
            }
            Succeed();
        }
    }
}
