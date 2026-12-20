// SPDX-License-Identifier: MIT
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace CodingRiver.UPilot
{
    // OS path identity belongs to the connection/ownership adapter, independent of diagnostics.
    internal static class UPilotIdentityPaths
    {
        internal static bool SamePath(string left, string right) =>
            !string.IsNullOrWhiteSpace(left) && !string.IsNullOrWhiteSpace(right) &&
            string.Equals(RealPath(left), RealPath(right),
                Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

        internal static string RealPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return "";
            var full = Path.GetFullPath(path);
#if UNITY_EDITOR_WIN
            using var handle = CreateFile(full, 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
            if (!handle.IsInvalid)
            {
                var buffer = new StringBuilder(32768);
                var length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
                if (length > 0 && length < buffer.Capacity)
                {
                    full = buffer.ToString();
                    if (full.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) full = @"\\" + full.Substring(8);
                    else if (full.StartsWith(@"\\?\", StringComparison.Ordinal)) full = full.Substring(4);
                }
            }
#endif
            return full.Replace('\\', '/').TrimEnd('/');
        }

#if UNITY_EDITOR_WIN
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security,
            uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint size, uint flags);
#endif
    }
}
