// SPDX-License-Identifier: MIT
using System;
using System.IO;

namespace CodingRiver.UPilot.Lifecycle
{
    public static class LifecycleIdentity
    {
        public static bool SamePath(string left, string right)
        {
            if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
            try
            {
                var comparison = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                return string.Equals(Normalize(left), Normalize(right), comparison);
            }
            catch (ArgumentException) { return false; }
            catch (NotSupportedException) { return false; }
            catch (PathTooLongException) { return false; }
            catch (System.Security.SecurityException) { return false; }
        }

        private static string Normalize(string path)
        {
            var absolute = Path.GetFullPath(path.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar));
            var root = Path.GetPathRoot(absolute);
            while (absolute.Length > root.Length && absolute[absolute.Length - 1] == Path.DirectorySeparatorChar)
                absolute = absolute.Substring(0, absolute.Length - 1);
            return absolute;
        }
    }
}
