using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using CodingRiver.UPilot.Flow.Core;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Immutable raw-byte SHA-256 inventory. C# callers own the directory and explicitly select the paths.
    /// This helper neither discovers files nor resolves package aliases or grants a Flow plan filesystem access.</summary>
    public sealed class FlowFileSet
    {
        public const int MaxFiles = 256;
        public const long MaxFileBytes = 64L * 1024 * 1024, MaxTotalBytes = 256L * 1024 * 1024;
        private static readonly Regex DeviceName = new Regex(@"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        public IReadOnlyDictionary<string, string> Hashes { get; }
        private FlowFileSet(SortedDictionary<string, string> entries) { Hashes = new ReadOnlyDictionary<string, string>(entries); }
        private static string AddName(string path, HashSet<string> seen, int limit)
        {
            if (path == null || path.Length == 0 || path.Length > 1024) throw new ArgumentException("Expected a relative file name.", nameof(path));
            string key = path.Replace('\\', '/');
            if (key.Split('/').Any(s => s.Length == 0 || s == "." || s == ".." || s.EndsWith(".", StringComparison.Ordinal)
                || s.EndsWith(" ", StringComparison.Ordinal) || s.IndexOfAny(new[] { ':', '*', '?', '"', '<', '>', '|' }) >= 0
                || s.Any(char.IsControl) || DeviceName.IsMatch(s))) throw new ArgumentException("Unsafe relative file name: " + path);
            if (!seen.Add(key)) throw new ArgumentException("Duplicate or case-aliased file name: " + key);
            if (seen.Count > limit) throw new ArgumentException("File set exceeds its entry limit.");
            return key;
        }
        /// <summary>Capture explicit relative names under a caller-authorized absolute directory. Absent names are omitted.
        /// Synchronous IO: use a worker for nontrivial files. All leases, including on error/cancellation, close before return.</summary>
        public static FlowFileSet Capture(string directory, IEnumerable<string> relativePaths, CancellationToken token = default,
            int maxFiles = MaxFiles, long maxFileBytes = MaxFileBytes, long maxTotalBytes = MaxTotalBytes)
        {
            if (relativePaths == null) throw new ArgumentNullException(nameof(relativePaths));
            if (maxFiles < 1 || maxFiles > MaxFiles || maxFileBytes < 0 || maxFileBytes > MaxFileBytes || maxTotalBytes < 0 || maxTotalBytes > MaxTotalBytes)
                throw new ArgumentOutOfRangeException("File set limits cannot exceed hard bounds.");
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathRooted(directory)) throw new ArgumentException("An absolute directory is required.");
            string volume = Path.GetPathRoot(directory);
            // On Windows both a drive-relative path (C:x) and a rooted path without a drive (\\x) can pass IsPathRooted.
            if (Path.DirectorySeparatorChar == '\\' && (volume.Length < 3 || directory.StartsWith(@"\\?\", StringComparison.Ordinal)
                || directory.StartsWith(@"\\.\", StringComparison.Ordinal))) throw new ArgumentException("Use an ordinary fully qualified directory.");
            var info = new DirectoryInfo(Path.GetFullPath(directory));
            if (info.Parent == null) throw new ArgumentException("Select a directory below the volume root.");
            void VerifyDirectory()
            {
                for (var parent = info; parent != null; parent = parent.Parent)
                {
                    var attributes = File.GetAttributes(parent.FullName);
                    if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                        throw new IOException("File set root must not traverse a link or non-directory.");
                }
            }
            VerifyDirectory();
            string root = info.FullName.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var entries = new SortedDictionary<string, string>(StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase); var leases = new List<FlowFileFingerprintLease>();
            try
            {
                foreach (var path in relativePaths)
                {
                    token.ThrowIfCancellationRequested(); string key = AddName(path, seen, maxFiles);
                    var lease = FlowFileFingerprintLease.Read(root, Path.Combine(root, key), Math.Min(maxFileBytes, maxTotalBytes), true, token);
                    leases.Add(lease);
                    if (lease.Sample == null) continue;
                    maxTotalBytes -= lease.Sample.bytes; entries.Add(key, lease.Sample.sha256);
                }
                VerifyDirectory();
                foreach (var lease in leases) { token.ThrowIfCancellationRequested(); lease.Verify(); }
                token.ThrowIfCancellationRequested(); return new FlowFileSet(entries);
            }
            finally { foreach (var lease in leases) lease.Dispose(); }
        }
        /// <summary>Pure import of an already authorized inventory. Reads no files and resolves no paths.</summary>
        public static FlowFileSet FromHashes(IEnumerable<KeyValuePair<string, string>> inventory)
        {
            if (inventory == null) throw new ArgumentNullException(nameof(inventory));
            var entries = new SortedDictionary<string, string>(StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in inventory)
            {
                string key = AddName(pair.Key, seen, MaxFiles);
                if (pair.Value == null || pair.Value.Length != 64 || !pair.Value.All(Uri.IsHexDigit)) throw new ArgumentException("Invalid SHA-256 for " + key);
                entries.Add(key, pair.Value.ToLowerInvariant());
            }
            return new FlowFileSet(entries);
        }
        public sealed class Changes
        {
            public IReadOnlyList<string> Added { get; }
            public IReadOnlyList<string> Removed { get; }
            public IReadOnlyList<string> Changed { get; }
            internal Changes(FlowFileSet a, FlowFileSet b)
            {
                Added = Array.AsReadOnly(b.Hashes.Keys.Where(k => !a.Hashes.ContainsKey(k)).ToArray());
                Removed = Array.AsReadOnly(a.Hashes.Keys.Where(k => !b.Hashes.ContainsKey(k)).ToArray());
                Changed = Array.AsReadOnly(a.Hashes.Keys.Where(k => b.Hashes.TryGetValue(k, out var hash) && hash != a.Hashes[k]).ToArray());
            }
        }
        /// <summary>Compare portable relative names using ordinal case and stable ordering; reads no files.</summary>
        public static Changes Diff(FlowFileSet before, FlowFileSet after) => new Changes(
            before ?? throw new ArgumentNullException(nameof(before)), after ?? throw new ArgumentNullException(nameof(after)));
    }
}
