using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace CodingRiver.UPilot
{
    /// <summary>Expiry of owner-committed output inventories. Never an execution/lifecycle authority.</summary>
    public static class UPilotOutputRetention
    {
        private static readonly object Gate = new();
        private static readonly StringComparison Comparison = Path.DirectorySeparatorChar == '\\'
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        public static Action<string, Exception> ReportFailure;

        [DataContract]
        public sealed class Record
        {
            [DataMember(IsRequired = true)] public int version;
            [DataMember(IsRequired = true)] public string owner;
            [DataMember(IsRequired = true)] public long completedAtUtcMs;
            [DataMember(IsRequired = true)] public string[] directories;
            [DataMember(IsRequired = true)] public string[] files;
            [DataMember(IsRequired = true)] public string[] fileSha256;
        }
        public sealed class SweepResult
        {
            public int Deleted, Protected, Errors;
            public bool BudgetElapsed;
        }

        public static bool IsInside(string path, string root)
        {
            path = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return string.Equals(path, root, Comparison) || path.StartsWith(root + Path.DirectorySeparatorChar, Comparison);
        }
        public static void RequireSafePath(string path)
        {
            for (string current = Path.GetFullPath(path); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            {
                try
                {
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("Output path contains a symbolic link or junction: " + current);
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
            }
        }
        private static string Target(string project, string path)
        {
            string target = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(project, path));
            RequireSafePath(target);
            string outputRoot = UPilotOutputPaths.Resolve(UPilotOutputPaths.Root, project);
            string relative = Path.GetRelativePath(outputRoot, target).Replace('\\', '/');
            string runName = relative.Split('/')[0];
            if (System.Text.RegularExpressions.Regex.IsMatch(runName, @"^Flow-\d{4}-\d{2}-\d{2}_\d{2}-\d{2}-\d{2}(?:-\d{2,})?$"))
                return target;
            var roots = UPilotOutputPaths.ExpirableRoots;
            if (roots.Any(relative => string.Equals(target, UPilotOutputPaths.Resolve(relative, project), Comparison)))
                throw new IOException("An output category root cannot be expired: " + target);
            if (!roots.Any(relative => {
                string root = UPilotOutputPaths.Resolve(relative, project);
                return !string.Equals(target, root, Comparison) && IsInside(target, root);
            })) throw new IOException("Output expiry target is not inside a managed output category: " + target);
            return target;
        }
        private static string Hash(byte[] bytes)
        {
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }
        private static string HashFile(string path, Action guard = null)
        {
            using var sha = SHA256.Create();
            using var stream = File.OpenRead(path);
            byte[] buffer = new byte[64 * 1024];
            int count;
            while ((count = stream.Read(buffer, 0, buffer.Length)) != 0)
            { guard?.Invoke(); sha.TransformBlock(buffer, 0, count, buffer, 0); }
            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
        }
        private static string Relative(string root, string path) => path.Substring(root.TrimEnd('\\', '/').Length + 1).Replace('\\', '/');

        private static FileStream OpenRecord(string marker)
        {
            RequireSafePath(marker);
            // Records are published by atomic replacement. A protection scan must not
            // block that replacement or another sweep's deletion on Windows.
            return new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        }

        private static Record ReadRecord(string marker)
        {
            using var stream = OpenRecord(marker);
            if (stream.Length > UPilotOutputPaths.MaximumRecordBytes)
                throw new InvalidDataException("Output registry entry is too large.");
            return (Record)new DataContractJsonSerializer(typeof(Record)).ReadObject(stream);
        }

        /// <summary>Call only after verified operation/resource completion. Outside-L exports are not enrolled.</summary>
        public static bool Complete(string projectRoot, string owner, long completedAtUtcMs,
            string[] directories = null, string[] files = null)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(owner) || owner.Length > 1024 || completedAtUtcMs <= 0)
                    throw new ArgumentException("A bounded owner identity and verified completion time are required.");
                string project = UPilotOutputPaths.Resolve("", projectRoot).TrimEnd('\\', '/');
                directories ??= Array.Empty<string>(); files ??= Array.Empty<string>();
                string outputRoot = UPilotOutputPaths.Resolve(UPilotOutputPaths.Root, project);
                if (directories.Concat(files).Any(path => !IsInside(Path.IsPathRooted(path) ? path : Path.Combine(project, path), outputRoot)))
                    return false;
                lock (Gate)
                {
                    string[] dirs = directories.Select(path => Target(project, path)).ToArray();
                    string[] paths = files.Select(path => Target(project, path)).ToArray();
                    if (dirs.Length + paths.Length == 0) return false;
                    if (dirs.Any(path => !Directory.Exists(path))) throw new DirectoryNotFoundException("Completed output directory is missing.");
                    var record = new Record { version = UPilotOutputPaths.RecordVersion, owner = owner,
                        completedAtUtcMs = completedAtUtcMs, directories = dirs.Select(path => Relative(project, path)).ToArray(),
                        files = paths.Select(path => Relative(project, path)).ToArray(),
                        fileSha256 = paths.Select(path => HashFile(path)).ToArray() };
                    using var payload = new MemoryStream();
                    new DataContractJsonSerializer(typeof(Record)).WriteObject(payload, record);
                    if (payload.Length > UPilotOutputPaths.MaximumRecordBytes)
                        throw new InvalidDataException("Output registry entry is too large.");
                    string registry = UPilotOutputPaths.Resolve(UPilotOutputPaths.OutputRecords, project);
                    RequireSafePath(registry); Directory.CreateDirectory(registry);
                    string path = Path.Combine(registry, Hash(Encoding.UTF8.GetBytes(owner)) + ".json");
                    RequireSafePath(path);
                    string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        {
                            payload.Position = 0;
                            payload.CopyTo(stream);
                            stream.Flush(true);
                        }
                        if (File.Exists(path)) File.Replace(temporary, path, null); else File.Move(temporary, path);
                    }
                    finally { if (File.Exists(temporary)) File.Delete(temporary); }
                }
                return true;
            }
            catch (Exception ex) { Report("Record completed output owner=" + owner, ex); return false; }
        }

        public static SweepResult Sweep(string projectRoot, DateTimeOffset now, int days,
            IEnumerable<string> protectedPaths, IEnumerable<string> allowedRoots, double budgetSeconds = UPilotOutputPaths.SweepBudgetSeconds)
            => Sweep(projectRoot, now, days, protectedPaths, allowedRoots, budgetSeconds, CancellationToken.None);

        public static SweepResult Sweep(string projectRoot, DateTimeOffset now, int days,
            IEnumerable<string> protectedPaths, IEnumerable<string> allowedRoots, double budgetSeconds, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            bool Interrupted(Exception error) => token.IsCancellationRequested &&
                (error is ThreadAbortException || error is OperationCanceledException canceled && canceled.CancellationToken == token);
            var result = new SweepResult();
            string project = UPilotOutputPaths.Resolve("", projectRoot).TrimEnd('\\', '/');
            string[] allowed = allowedRoots.Select(root => Path.GetFullPath(Path.IsPathRooted(root) ? root : Path.Combine(project, root))).ToArray();
            string[] protectedItems = protectedPaths.Select(path => Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(project, path))).ToArray();
            DateTime cutoff = now.ToLocalTime().Date.AddDays(1 - UPilotOutputPaths.NormalizeRetention(days));
            var clock = Stopwatch.StartNew();
            void Guard()
            {
                token.ThrowIfCancellationRequested();
                if (clock.Elapsed.TotalSeconds >= Math.Max(.01, Math.Min(30, budgetSeconds))) throw new TimeoutException();
            }
            string CheckedTarget(string path) { Guard(); return Target(project, path); }
            string registry = UPilotOutputPaths.Resolve(UPilotOutputPaths.OutputRecords, project);
            try
            {
                Guard(); RequireSafePath(registry);
                if (!Directory.Exists(registry)) return result;
                // A younger report may reference an older capture. Keep that capture for the
                // report's full retention window, regardless of the producer's earlier finish.
                var recent = new List<string>(protectedItems);
                foreach (string marker in Directory.EnumerateFiles(registry, "*.json"))
                {
                    Guard();
                    var record = ReadRecord(marker); Guard();
                    if (record?.version != UPilotOutputPaths.RecordVersion || string.IsNullOrEmpty(record.owner)
                        || Path.GetFileNameWithoutExtension(marker) != Hash(Encoding.UTF8.GetBytes(record.owner))
                        || record.completedAtUtcMs < 0 || record.directories == null || record.files == null)
                        throw new InvalidDataException("Output registry identity is incomplete.");
                    if (record.completedAtUtcMs == 0 || DateTimeOffset.FromUnixTimeMilliseconds(record.completedAtUtcMs).ToLocalTime().Date >= cutoff)
                        recent.AddRange(record.directories.Concat(record.files).Select(CheckedTarget));
                }
                protectedItems = recent.Distinct().ToArray();
                foreach (string marker in Directory.EnumerateFiles(registry, "*.json"))
                {
                    Guard();
                    try
                    {
                        lock (Gate)
                        {
                            Guard();
                            var record = ReadRecord(marker); Guard();
                            if (record?.version != UPilotOutputPaths.RecordVersion || string.IsNullOrEmpty(record.owner)
                                || Path.GetFileNameWithoutExtension(marker) != Hash(Encoding.UTF8.GetBytes(record.owner))
                                || record.completedAtUtcMs < 0 || record.directories == null || record.files == null
                                || record.fileSha256 == null || record.files.Length != record.fileSha256.Length)
                                throw new InvalidDataException("Output registry identity or inventory is invalid.");
                            if (record.completedAtUtcMs == 0 || DateTimeOffset.FromUnixTimeMilliseconds(record.completedAtUtcMs).ToLocalTime().Date >= cutoff) continue;
                            string[] dirs = record.directories.Select(CheckedTarget).ToArray();
                            string[] files = record.files.Select(CheckedTarget).ToArray();
                            string[] targets = dirs.Concat(files).ToArray();
                            if (targets.Length == 0) throw new InvalidDataException("Output registry inventory is empty.");
                            if (!targets.All(target => allowed.Any(root => IsInside(target, root))
                                || ((record.owner.StartsWith("flow/", StringComparison.Ordinal) || record.owner.StartsWith("flow-batch/", StringComparison.Ordinal))
                                    && dirs.Any(directory => Path.GetDirectoryName(directory) == UPilotOutputPaths.Resolve(UPilotOutputPaths.Root, project)
                                        && System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(directory), @"^Flow-\d{4}-\d{2}-\d{2}_\d{2}-\d{2}-\d{2}(?:-\d{2,})?$")
                                        && IsInside(target, directory))))) continue;
                            if (targets.Any(target => protectedItems.Any(item => IsInside(target, item) || IsInside(item, target))))
                            { result.Protected++; continue; }
                            if (files.Where((path, index) => File.Exists(path) && HashFile(path, Guard) != record.fileSha256[index]).Any())
                            { result.Protected++; continue; }
                            foreach (string directory in dirs) CheckTree(directory, Guard);
                            foreach (string directory in dirs) DeleteTree(directory, Guard);
                            foreach (string file in files) { Guard(); RequireSafePath(file); if (File.Exists(file)) { Guard(); File.Delete(file); } }
                            Guard(); File.Delete(marker); result.Deleted++;
                        }
                    }
                    catch (TimeoutException) { throw; }
                    catch (Exception ex) when (!Interrupted(ex)) { result.Errors++; Report("Expire output marker=" + marker, ex); }
                }
            }
            catch (TimeoutException) { result.BudgetElapsed = true; }
            catch (Exception ex) when (!Interrupted(ex)) { result.Errors++; Report("Enumerate output registry project=" + project, ex); }
            token.ThrowIfCancellationRequested();
            return result;
        }
        private static void CheckTree(string path, Action guard)
        {
            guard(); RequireSafePath(path);
            if (!Directory.Exists(path)) return;
            foreach (string child in Directory.EnumerateFileSystemEntries(path))
            { guard(); RequireSafePath(child); if (Directory.Exists(child)) CheckTree(child, guard); }
        }
        private static void DeleteTree(string path, Action guard)
        {
            guard(); RequireSafePath(path);
            if (!Directory.Exists(path)) return;
            foreach (string child in Directory.EnumerateFileSystemEntries(path))
            {
                guard(); RequireSafePath(child);
                if (Directory.Exists(child)) DeleteTree(child, guard); else { guard(); File.Delete(child); }
            }
            guard(); Directory.Delete(path, false);
        }
        private static void Report(string operation, Exception ex)
        {
            try { if (ReportFailure != null) ReportFailure(operation, ex); else Trace.TraceError(operation + "\n" + ex); }
            catch (Exception diagnostic) { Trace.TraceError(operation + "\n" + ex + "\n" + diagnostic); }
        }
    }
}
