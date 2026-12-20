// SPDX-License-Identifier: MIT
using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
#if UNITY_EDITOR_WIN
using Microsoft.Win32.SafeHandles;
#endif

namespace CodingRiver.UPilot
{
    internal static class UStatusSnapshotFile
    {
        // The writer closes staging before publishing. Both names are in the same directory.
        internal static void Publish(string staging, string destination)
        {
#if UNITY_EDITOR_WIN
            const uint moveReplaceExisting = 1;
            if (MoveFileExW(staging, destination, moveReplaceExisting)) return;
            int error = Marshal.GetLastWin32Error();
            // MoveFileEx can deny replacement even when an existing reader shares deletion.
            // FileRenameInfoEx allows that reader to finish on the old file, and still honors a deny-delete handle.
            if (error == 5 || error == 32)
            {
                error = RenameOverOpenDestination(staging, destination);
                if (error == 0) return;
            }
#else
            if (Rename(staging, destination) == 0) return;
            int error = Marshal.GetLastWin32Error();
#endif
            throw new IOException($"Atomic snapshot rename failed (OS error {error}): {staging} -> {destination}",
                new Win32Exception(error));
        }

#if UNITY_EDITOR_WIN
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct FileRenameInfo
        {
            public uint Flags;
            public IntPtr RootDirectory;
            public uint FileNameLength;
            public char FileName; // First UTF-16 code unit of the variable-length filename.
        }

        private static int RenameOverOpenDestination(string staging, string destination)
        {
            const uint deleteAccess = 0x10000, openExisting = 3;
            using var file = CreateFileW(staging, deleteAccess, FileShare.ReadWrite | FileShare.Delete,
                IntPtr.Zero, openExisting, 0, IntPtr.Zero);
            if (file.IsInvalid) return Marshal.GetLastWin32Error();

            const uint replaceIfExists = 1, posixSemantics = 2;
            const int fileRenameInfoEx = 22;
            var header = new FileRenameInfo {
                Flags = replaceIfExists | posixSemantics, FileNameLength = checked((uint)destination.Length * 2)
            };
            int offset = Marshal.OffsetOf<FileRenameInfo>(nameof(FileRenameInfo.FileName)).ToInt32();
            int endOfName = checked(offset + (int)header.FileNameLength);
            // Win32 resolves the absolute path as a NUL-terminated string. FileNameLength excludes that terminator.
            int size = Math.Max(Marshal.SizeOf<FileRenameInfo>(), checked(endOfName + sizeof(char)));
            IntPtr info = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(header, info, false);
                Marshal.Copy(destination.ToCharArray(), 0, IntPtr.Add(info, offset), destination.Length);
                Marshal.WriteInt16(info, endOfName, 0);
                return SetFileInformationByHandle(file, fileRenameInfoEx, info, (uint)size) ? 0 : Marshal.GetLastWin32Error();
            }
            finally { Marshal.FreeHGlobal(info); }
        }

        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool MoveFileExW(string source, string destination, uint flags);

        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string name, uint access, FileShare share,
            IntPtr securityAttributes, uint disposition, uint flags, IntPtr template);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, IntPtr info, uint size);
#else
        [DllImport("libc", EntryPoint = "rename", CallingConvention = CallingConvention.Cdecl, SetLastError = true)]
        private static extern int Rename([MarshalAs(UnmanagedType.LPUTF8Str)] string source,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string destination);
#endif
    }
}
