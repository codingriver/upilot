using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;

namespace Codingriver.AssetProbe.Editor
{
    internal sealed class CleanupCandidatesScanner : AuditScanner
    {
        internal const string Candidate = "CleanupCandidate";
        internal const string Retained = "Retained";
        internal const string Review = "NeedsReview";

        internal CleanupCandidatesScanner(AuditRequest request, AuditResultSet result) : base(request, result) { }

        // A predecessor per visited asset preserves a representative path even for cyclic dependencies.
        internal static IEnumerable<string> Trace(IEnumerable<string> roots, Dictionary<string, string[]> edges,
            Dictionary<string, string> parents)
        {
            var queue = new Queue<string>();
            foreach (string root in roots)
            {
                if (parents.ContainsKey(root)) continue;
                parents.Add(root, null);
                queue.Enqueue(root);
            }
            while (queue.Count > 0)
            {
                string source = queue.Dequeue();
                if (edges.TryGetValue(source, out var targets))
                    foreach (string target in targets)
                    {
                        if (parents.ContainsKey(target)) continue;
                        parents.Add(target, source);
                        queue.Enqueue(target);
                    }
                yield return source;
            }
        }

        private static string Chain(string path, Dictionary<string, string> parents)
        {
            var chain = new Stack<string>();
            for (string at = path; at != null; at = parents[at]) chain.Push(at);
            return string.Join(" -> ", chain);
        }

        private static HashSet<string> Resolve(string[] entries)
        {
            var roots = new HashSet<string>(StringComparer.Ordinal);
            foreach (string entry in entries ?? Array.Empty<string>())
            {
                if (entry == "Assets") { roots.Add(entry); continue; }
                if (string.IsNullOrEmpty(entry)) throw new ArgumentException("Empty cleanup root.");
                string guid = entry;
                if (!Guid.TryParseExact(entry, "N", out _))
                {
                    if (!(entry.StartsWith("Assets/", StringComparison.Ordinal) || entry.StartsWith("Packages/", StringComparison.Ordinal))
                        || entry.Contains("\\") || entry.Split('/').Any(part => part.Length == 0 || part == ".." || part == "."))
                        throw new ArgumentException("Invalid cleanup asset path: " + entry);
                    guid = AssetDatabase.AssetPathToGUID(entry, AssetPathToGUIDOptions.OnlyExistingAssets);
                }
                string path = AssetDatabase.GUIDToAssetPath(guid);
                if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets)))
                    throw new ArgumentException("Unknown cleanup asset or folder: " + entry);
                roots.Add(path);
            }
            return roots;
        }

        private static bool Matches(string path, HashSet<string> roots)
        {
            for (string at = path; at.Length > 0;)
            {
                if (roots.Contains(at)) return true;
                int slash = at.LastIndexOf('/');
                if (slash < 0) break;
                at = at.Substring(0, slash);
            }
            return false;
        }

        // Only expand declared roots and candidate chains. For unrelated external files,
        // an exact union query skips the whole batch when no member points into the candidate set.
        private static IEnumerable<string> LoadRootEdges(IEnumerable<string> roots, Dictionary<string, string[]> edges)
        {
            var queue = new Queue<string>(roots);
            while (queue.Count > 0)
            {
                string path = queue.Dequeue();
                if (!edges.TryGetValue(path, out _))
                {
                    var targets = AssetDatabase.GetDependencies(path, false);
                    edges.Add(path, targets);
                    foreach (string target in targets)
                        if (target != path && !edges.ContainsKey(target)) queue.Enqueue(target);
                }
                yield return path;
            }
        }

        internal override IEnumerable<AuditResultItem> Scan()
        {
            // Time spent waiting for the next Editor update is outside the main-thread work budget.
            var slice = System.Diagnostics.Stopwatch.StartNew();
            foreach (var item in InspectAssets())
            {
                if (item == null && slice.ElapsedMilliseconds < 8) continue;
                yield return item;
                slice.Restart();
            }
        }

        private IEnumerable<AuditResultItem> InspectAssets()
        {
            var keep = Resolve(Request.keepPaths);
            var review = Resolve(Request.reviewPaths);
            var keepRoots = new List<string>();
            var reviewRoots = new List<string>();
            var external = new List<string>();
            var candidates = new HashSet<string>(StringComparer.Ordinal);
            var edges = new Dictionary<string, string[]>(StringComparer.Ordinal);
            string folder = Request.folder == "Assets" ? "Assets" : AssetDatabase.GUIDToAssetPath(AssetDatabase.AssetPathToGUID(Request.folder));
            string prefix = folder + "/";
            string[] paths = AssetDatabase.GetAllAssetPaths();
            Array.Sort(paths, StringComparer.Ordinal);
            for (int index = 0; index < paths.Length; index++)
            {
                if (index % 32 == 0)
                    yield return YieldHeartbeat("枚举 Assets 和 Packages 的文件", 0.2f * index / paths.Length);
                string path = paths[index];
                if ((!path.StartsWith("Assets/", StringComparison.Ordinal) && !path.StartsWith("Packages/", StringComparison.Ordinal))
                    || AssetDatabase.IsValidFolder(path)) continue;
                if (path.StartsWith(prefix, StringComparison.Ordinal))
                {
                    candidates.Add(path);
                    ScanReport.RegisterCandidate(path);
                }
                else external.Add(path);
                if (Matches(path, keep)) keepRoots.Add(path);
                if (Matches(path, review)) reviewRoots.Add(path);
            }

            foreach (var path in LoadRootEdges(keepRoots.Concat(reviewRoots), edges))
                yield return YieldHeartbeat("读取声明入口的依赖");
            foreach (string path in candidates)
            {
                if (!edges.ContainsKey(path)) edges.Add(path, AssetDatabase.GetDependencies(path, false));
                yield return YieldHeartbeat("读取候选资产依赖");
            }

            var kept = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var path in Trace(keepRoots, edges, kept))
                yield return YieldHeartbeat("检查保留资源及其依赖");

            // First preserve evidence for user-declared dynamic roots, then propagate external references.
            var uncertain = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var path in Trace(reviewRoots, edges, uncertain))
                yield return YieldHeartbeat("检查待核查资源及其依赖");
            var boundary = new List<string>();
            const int batchSize = 64;
            for (int offset = 0; candidates.Count > 0 && offset < external.Count; offset += batchSize)
            {
                string[] batch = external.GetRange(offset, Math.Min(batchSize, external.Count - offset)).ToArray();
                if (AssetDatabase.GetDependencies(batch, false).Any(candidates.Contains))
                {
                    foreach (string source in batch)
                    {
                        if (!edges.TryGetValue(source, out var targets))
                            targets = AssetDatabase.GetDependencies(source, false);
                        if (targets.Any(candidates.Contains))
                        {
                            edges[source] = targets;
                            boundary.Add(source);
                        }
                        yield return YieldHeartbeat("定位目录外引用");
                    }
                }
                yield return YieldHeartbeat("检查目录外引用", 0.2f + 0.7f * offset / external.Count);
            }
            foreach (var path in Trace(boundary, edges, uncertain))
                yield return YieldHeartbeat("传播目录外引用");

            CurrentResult.CoverageGaps.Add("Dynamic string loads, project settings and undeclared runtime roots are outside the imported asset dependency graph.");
            foreach (string path in candidates.OrderBy(value => value, StringComparer.Ordinal))
            {
                var disposition = Candidate;
                string chain = "", detail = "扫描范围内仅有批内引用，或没有已知引用。";
                if (kept.ContainsKey(path))
                {
                    disposition = Retained;
                    chain = Chain(path, kept);
                    detail = "明确保留项或其依赖。";
                }
                else if (uncertain.ContainsKey(path))
                {
                    disposition = Review;
                    chain = Chain(path, uncertain);
                    detail = "待核查项、目录外引用或其下游依赖。";
                }
                var info = new FileInfo(path);
                string guid = AssetDatabase.AssetPathToGUID(path);
                if (string.IsNullOrEmpty(guid) || !info.Exists)
                    throw new IOException("Cannot verify asset file and GUID: " + path);
                long bytes = info.Length;
                ScanReport.RegisterSuccess(path);
                yield return new AuditResultItem {
                    Id = guid, Guid = guid, Name = info.Name, AssetPath = path, FileSizeBytes = bytes,
                    ResultType = disposition, Status = disposition == Review ? AuditResultStatus.Warning : AuditResultStatus.Info,
                    DependencyPath = chain, Detail = detail + " 文件字节数：" + bytes
                };
            }
        }
    }
}
