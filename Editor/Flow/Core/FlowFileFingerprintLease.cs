using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace CodingRiver.UPilot.Flow.Core
{
    /// <summary>Keep the sampled file open until the accepting continuation has verified the original
    /// pathname.</summary>
    public sealed class FlowFileFingerprintLease : IDisposable
    {
        private readonly FileStream stream;
        private readonly string root, path, identity;
        private readonly long modified, created;
        public FlowReportArtifact Sample { get; }
        private FlowFileFingerprintLease(string projectRoot, string filename, long limit, bool allowMissing,
                                         CancellationToken ct)
        {
            root = Path.GetFullPath(projectRoot);
            path = Path.GetFullPath(filename);
            try
            {
                if (FlowReportWriter.CheckFingerprintPath(root, path, allowMissing))
                {
                    stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    identity = FileIdentity(stream.SafeFileHandle);
                    modified = File.GetLastWriteTimeUtc(path).Ticks;
                    created = File.GetCreationTimeUtc(path).Ticks;
                    Sample = FlowReportWriter.ReadFileFingerprint("file", path, root, limit, false, ct);
                }
                ct.ThrowIfCancellationRequested();
                Verify();
            }
            catch
            {
                stream?.Dispose();
                throw;
            }
        }
        public static FlowFileFingerprintLease Read(string root, string path, long limit, bool allowMissing,
                                                    CancellationToken token) =>
            new FlowFileFingerprintLease(root, path, limit, allowMissing, token);
        /// <summary>No file data is read on the owner thread; deny writes/replacements until release where the OS
        /// supports it.</summary>
        public void Verify()
        {
            bool exists = FlowReportWriter.CheckFingerprintPath(root, path, true);
            if (!exists && stream == null)
                return;
            if (!exists || stream == null)
                throw new IOException("FLOW_FINGERPRINT_CHANGED");
            using var current = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (FileIdentity(current.SafeFileHandle) != identity || current.Length != Sample.bytes ||
                stream.Length != Sample.bytes || File.GetLastWriteTimeUtc(path).Ticks != modified ||
                File.GetCreationTimeUtc(path).Ticks != created)
                throw new IOException("FLOW_FINGERPRINT_CHANGED");
        }
        public void Dispose() => stream?.Dispose();

        [StructLayout(LayoutKind.Sequential)]
        private struct HandleFacts
        {
            public uint attributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME creation, access, modified;
            public uint volume, sizeHigh, sizeLow, links, indexHigh, indexLow;
        }
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out HandleFacts info);
        private static string FileIdentity(SafeFileHandle handle)
        {
            if (Path.DirectorySeparatorChar == '\\')
            {
                if (!GetFileInformationByHandle(handle, out var s))
                    throw new IOException("File identity unavailable: " + Marshal.GetLastWin32Error());
                return $"{s.volume:x}:{s.indexHigh:x8}{s.indexLow:x8}";
            }
            return UnixFileId.Read(handle);
        }
        // Unity Editor uses Mono. Resolve the platform-owned stat layout rather than guessing its ABI across OS /
        // architectures.
        private static class UnixFileId
        {
            private static readonly Type Syscall = Type.GetType("Mono.Unix.Native.Syscall, Mono.Posix", false);
            private static readonly Type Stat = Syscall?.Assembly.GetType("Mono.Unix.Native.Stat");
            private static readonly MethodInfo Fstat =
                Stat == null ? null : Syscall.GetMethod("fstat", new[] { typeof(int), Stat.MakeByRefType() });
            private static readonly FieldInfo Device = Stat?.GetField("st_dev"), Inode = Stat?.GetField("st_ino");
            public static string Read(SafeFileHandle h)
            {
                if (Fstat == null || Device == null || Inode == null)
                    throw new IOException("Cannot establish device/inode for this Editor runtime.");
                var args = new object[] { h.DangerousGetHandle().ToInt32(), null };
                if ((int)Fstat.Invoke(null, args) != 0)
                    throw new IOException("Cannot stat the open fingerprint file.");
                return Device.GetValue(args[1]) + ":" + Inode.GetValue(args[1]);
            }
        }
    }
}
