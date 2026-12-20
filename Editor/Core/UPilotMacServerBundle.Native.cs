// SPDX-License-Identifier: MIT
using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CodingRiver.UPilot
{
    internal static partial class UPilotMacServerBundle
    {
        // Apple xnu sys/stat.h __DARWIN_STRUCT_STAT64; Actions compares these
        // offsets with a C probe compiled against each runner's actual SDK.
        internal const int StatSize = 144, ModeOffset = 4, SizeOffset = 96;

        [StructLayout(LayoutKind.Explicit, Size = StatSize)]
        internal struct NativeStat
        {
            [FieldOffset(ModeOffset)] internal ushort Mode;
            [FieldOffset(6)] internal ushort Links;
            [FieldOffset(16)] internal uint User;
            [FieldOffset(SizeOffset)] internal long Size;
        }

        private static class Native
        {
            private const string Lib = "/usr/lib/libSystem.B.dylib";
            internal const int Regular = 0x8000, Directory = 0x4000, Link = 0xa000;
            private const int NoFollow = 0x100, CloseOnExec = 0x1000000, DirectoryOnly = 0x100000;

            // On x64 Darwin preserves the historical inode32 symbol; arm64 is
            // inode64-only and therefore uses the unsuffixed symbol (sys/cdefs.h).
            [DllImport(Lib, EntryPoint = "lstat$INODE64", SetLastError = true)]
            private static extern int LStatX64([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out NativeStat value);
            [DllImport(Lib, EntryPoint = "lstat", SetLastError = true)]
            private static extern int LStatArm([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out NativeStat value);
            [DllImport(Lib, EntryPoint = "fstat$INODE64", SetLastError = true)]
            private static extern int FStatX64(int descriptor, out NativeStat value);
            [DllImport(Lib, EntryPoint = "fstat", SetLastError = true)]
            private static extern int FStatArm(int descriptor, out NativeStat value);
            [DllImport(Lib, EntryPoint = "open", SetLastError = true)]
            private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
            [DllImport(Lib, EntryPoint = "fchmod", SetLastError = true)]
            private static extern int FChmod(int descriptor, ushort mode);
            [DllImport(Lib, EntryPoint = "mkdir", SetLastError = true)]
            private static extern int Mkdir([MarshalAs(UnmanagedType.LPUTF8Str)] string path, ushort mode);
            [DllImport(Lib, EntryPoint = "symlink", SetLastError = true)]
            private static extern int Symlink([MarshalAs(UnmanagedType.LPUTF8Str)] string target,
                [MarshalAs(UnmanagedType.LPUTF8Str)] string path);
            [DllImport(Lib, EntryPoint = "readlink", SetLastError = true)]
            private static extern IntPtr Readlink([MarshalAs(UnmanagedType.LPUTF8Str)] string path, byte[] buffer, UIntPtr count);
            [DllImport(Lib, EntryPoint = "renamex_np", SetLastError = true)]
            private static extern int RenameExclusive([MarshalAs(UnmanagedType.LPUTF8Str)] string from,
                [MarshalAs(UnmanagedType.LPUTF8Str)] string to, uint flags);
            [DllImport(Lib, EntryPoint = "unlink", SetLastError = true)]
            private static extern int Unlink([MarshalAs(UnmanagedType.LPUTF8Str)] string path);
            [DllImport(Lib, EntryPoint = "rmdir", SetLastError = true)]
            private static extern int Rmdir([MarshalAs(UnmanagedType.LPUTF8Str)] string path);
            [DllImport(Lib, EntryPoint = "realpath", SetLastError = true)]
            private static extern IntPtr Realpath([MarshalAs(UnmanagedType.LPUTF8Str)] string path, IntPtr buffer);
            [DllImport(Lib, EntryPoint = "free")]
            private static extern void Free(IntPtr memory);
            [DllImport(Lib, EntryPoint = "geteuid")]
            private static extern uint GetEffectiveUser();

            internal static int Type(NativeStat value) => value.Mode & 0xf000;
            internal static int Mode(NativeStat value) => value.Mode & 0xfff;
            private static bool Intel => RuntimeInformation.ProcessArchitecture == Architecture.X64;
            internal static IOException Failure(string operation, string path, int error) =>
                new IOException("Mac Server bundle " + operation + " failed errno=" + error + " path=" + path);

            internal static bool TryStat(string path, out NativeStat value)
            {
                if ((Intel ? LStatX64(path, out value) : LStatArm(path, out value)) == 0) return true;
                var error = Marshal.GetLastWin32Error();
                if (error == 2) return false;
                throw Failure("lstat", path, error);
            }

            internal static NativeStat Stat(string path)
            {
                if (!TryStat(path, out var value)) throw new FileNotFoundException("Mac Server bundle member is missing.", path);
                if (value.User != GetEffectiveUser()) throw Invalid("Bundle/cache member belongs to a different user: " + path);
                return value;
            }

            internal static string CanonicalHome(string home)
            {
                if (string.IsNullOrWhiteSpace(home) || !Path.IsPathRooted(home)) throw Invalid("User home is unavailable.");
                var memory = Realpath(home, IntPtr.Zero);
                if (memory == IntPtr.Zero) throw Failure("realpath", home, Marshal.GetLastWin32Error());
                try
                {
                    var result = Marshal.PtrToStringUTF8(memory);
                    if (Type(Stat(result)) != Directory) throw Invalid("User home is not a directory.");
                    return result;
                }
                finally { Free(memory); }
            }

            internal static void MakeDirectory(string path, ushort mode, bool allowExisting = false)
            {
                if (Mkdir(path, mode) == 0)
                {
                    SetMode(path, mode, true);
                    return;
                }
                var error = Marshal.GetLastWin32Error();
                if (!allowExisting || error != 17) throw Failure("mkdir", path, error);
                var existing = Stat(path);
                if (Type(existing) != Directory || (Mode(existing) & 0x12) != 0)
                    throw Invalid("Cache ancestor is not an owned, non-writable-by-others directory: " + path);
            }

            private static SafeFileHandle OpenHandle(string path, int flags)
            {
                var descriptor = Open(path, flags | NoFollow | CloseOnExec);
                if (descriptor < 0) throw Failure("open nofollow", path, Marshal.GetLastWin32Error());
                return new SafeFileHandle(new IntPtr(descriptor), true);
            }

            private static NativeStat StatHandle(SafeFileHandle handle, string path)
            {
                var descriptor = handle.DangerousGetHandle().ToInt32();
                if ((Intel ? FStatX64(descriptor, out var value) : FStatArm(descriptor, out value)) != 0)
                    throw Failure("fstat", path, Marshal.GetLastWin32Error());
                if (value.User != GetEffectiveUser()) throw Invalid("Open member belongs to a different user.");
                return value;
            }

            internal static FileStream OpenRead(string path)
            {
                var handle = OpenHandle(path, 0);
                try
                {
                    var value = StatHandle(handle, path);
                    if (Type(value) != Regular || value.Links != 1) throw Invalid("Expected an ordinary unlinked payload file: " + path);
                    return new FileStream(handle, FileAccess.Read, 65536, false);
                }
                catch { handle.Dispose(); throw; }
            }

            internal static FileStream CreateFile(string path, ushort mode)
            {
                // FileMode.CreateNew uses O_EXCL and refuses an existing symlink.
                // Let the runtime supply open's variadic creation mode correctly
                // on Apple Silicon; fixed-argument P/Invoke isn't that ABI.
                var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                try
                {
                    var handle = stream.SafeFileHandle;
                    if (Type(StatHandle(handle, path)) != Regular) throw Invalid("New payload is not a regular file.");
                    if (FChmod(handle.DangerousGetHandle().ToInt32(), mode) != 0)
                        throw Failure("fchmod new file", path, Marshal.GetLastWin32Error());
                    return stream;
                }
                catch { stream.Dispose(); throw; }
            }

            internal static void SetMode(string path, ushort mode, bool directory)
            {
                using var handle = OpenHandle(path, directory ? DirectoryOnly : 0);
                if (Type(StatHandle(handle, path)) != (directory ? Directory : Regular)) throw Invalid("Permission target changed type.");
                if (FChmod(handle.DangerousGetHandle().ToInt32(), mode) != 0)
                    throw Failure("fchmod", path, Marshal.GetLastWin32Error());
            }

            internal static void MakeLink(string path, string target)
            {
                if (Symlink(target, path) != 0) throw Failure("symlink", path, Marshal.GetLastWin32Error());
            }

            internal static string LinkTarget(string path)
            {
                var bytes = new byte[MaximumPathBytes + 1];
                var count = Readlink(path, bytes, new UIntPtr((uint)bytes.Length)).ToInt64();
                if (count < 0) throw Failure("readlink", path, Marshal.GetLastWin32Error());
                if (count > MaximumPathBytes) throw Invalid("Link target exceeds format limit.");
                return Utf8.GetString(bytes, 0, checked((int)count));
            }

            internal static bool Publish(string staging, string destination)
            {
                if (RenameExclusive(staging, destination, 4) == 0) return true; // RENAME_EXCL
                var error = Marshal.GetLastWin32Error();
                if (error == 17) return false;
                throw Failure("rename exclusive", destination, error);
            }

            internal static void RemoveOwnedTree(string path)
            {
                if (!TryStat(path, out var value)) return;
                if (Type(value) == Directory)
                {
                    foreach (var child in System.IO.Directory.EnumerateFileSystemEntries(path)) RemoveOwnedTree(child);
                    if (Rmdir(path) != 0) throw Failure("cleanup rmdir", path, Marshal.GetLastWin32Error());
                }
                else if (Unlink(path) != 0) throw Failure("cleanup unlink", path, Marshal.GetLastWin32Error());
            }
        }
    }
}
