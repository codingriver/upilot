using System;
using System.IO;

namespace CodingRiver.UPilot.Flow.Core
{
    /// <summary>Physical FileStream spelling only; persisted paths and owner identities stay unchanged.</summary>
    internal static class FlowFileStreamPath
    {
        internal static string ForIO(string path)
        {
            if (Path.DirectorySeparatorChar != '\\') return path;
            // Preserve already explicit device/extended paths; never add a second prefix or
            // reinterpret their namespace. FileStream retains its existing validation.
            if (path != null && (path.StartsWith(@"\\?\", StringComparison.Ordinal)
                || path.StartsWith(@"\\.\", StringComparison.Ordinal))) return path;
            // Resolve relative paths, separators and dot segments before extended Win32 IO,
            // which does not perform ordinary path normalization itself.
            string full = Path.GetFullPath(path);
            if (full.Length < 260) return path;
            return full.StartsWith(@"\\", StringComparison.Ordinal)
                ? @"\\?\UNC\" + full.Substring(2) : @"\\?\" + full;
        }
    }
}
