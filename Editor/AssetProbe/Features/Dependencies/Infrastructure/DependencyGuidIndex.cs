using System;
using PackageDiagnostics = CodingRiver.UPilot.PackageDiagnostics;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    internal readonly struct DependencyReferenceKey : IEquatable<DependencyReferenceKey>
    {
        public readonly string Guid;
        public readonly long LocalFileId;
        public readonly bool HasLocalFileId;

        public DependencyReferenceKey(string guid, long localFileId, bool hasLocalFileId)
        {
            Guid = (guid ?? string.Empty).ToLowerInvariant();
            LocalFileId = localFileId;
            HasLocalFileId = hasLocalFileId;
        }

        public bool Equals(DependencyReferenceKey other)
        {
            return LocalFileId == other.LocalFileId && HasLocalFileId == other.HasLocalFileId &&
                   string.Equals(Guid, other.Guid, StringComparison.OrdinalIgnoreCase);
        }

        public override bool Equals(object obj)
        {
            return obj is DependencyReferenceKey other && Equals(other);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = StringComparer.OrdinalIgnoreCase.GetHashCode(Guid ?? string.Empty);
                hash = (hash * 397) ^ LocalFileId.GetHashCode();
                hash = (hash * 397) ^ HasLocalFileId.GetHashCode();
                return hash;
            }
        }
    }

    internal sealed class DependencyGuidIndexEntry
    {
        public string AssetPath;
        public string AssetGuid;
        public bool SourceTextIndexed;
        public bool MetaIndexed;
        public List<DependencyReferenceKey> References = new List<DependencyReferenceKey>();
    }

    internal sealed class DependencyGuidIndexSnapshot
    {
        private static readonly IReadOnlyList<DependencyReferenceKey> EmptyReferences =
            Array.Empty<DependencyReferenceKey>();

        private static readonly IReadOnlyList<string> EmptyPaths = Array.Empty<string>();

        private readonly Dictionary<string, DependencyGuidIndexEntry> m_entriesByPath;
        private readonly Dictionary<string, List<string>> m_reverseByGuid;
        private readonly Dictionary<DependencyReferenceKey, List<string>> m_reverseExact;

        public readonly string ScopeKey;
        public readonly string VersionId;
        public readonly DateTime BuiltUtc;
        public readonly int ReferenceCount;
        public readonly int TextAssetCount;
        public readonly int WorkerCount;

        public int AssetCount => m_entriesByPath.Count;
        public IEnumerable<string> AssetPaths => m_entriesByPath.Keys;

        public DependencyGuidIndexSnapshot(string scopeKey, IEnumerable<DependencyGuidIndexEntry> entries,
            int workerCount)
        {
            ScopeKey = scopeKey;
            VersionId = DateTime.UtcNow.Ticks.ToString("x");
            BuiltUtc = DateTime.UtcNow;
            WorkerCount = workerCount;
            m_entriesByPath = new Dictionary<string, DependencyGuidIndexEntry>(StringComparer.OrdinalIgnoreCase);
            m_reverseByGuid = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            m_reverseExact = new Dictionary<DependencyReferenceKey, List<string>>();

            int referenceCount = 0;
            int textAssetCount = 0;
            foreach (DependencyGuidIndexEntry entry in entries.OrderBy(item => item.AssetPath, StringComparer.OrdinalIgnoreCase))
            {
                m_entriesByPath[entry.AssetPath] = entry;
                if (entry.SourceTextIndexed) textAssetCount++;

                for (int i = 0; i < entry.References.Count; i++)
                {
                    DependencyReferenceKey reference = entry.References[i];
                    referenceCount++;
                    AddReverse(m_reverseByGuid, reference.Guid, entry.AssetPath);
                    if (reference.HasLocalFileId) AddReverse(m_reverseExact, reference, entry.AssetPath);
                }
            }

            ReferenceCount = referenceCount;
            TextAssetCount = textAssetCount;
        }

        public bool TryGetEntry(string assetPath, out DependencyGuidIndexEntry entry)
        {
            return m_entriesByPath.TryGetValue(assetPath ?? string.Empty, out entry);
        }

        public IReadOnlyList<DependencyReferenceKey> GetDirectReferences(string assetPath)
        {
            return TryGetEntry(assetPath, out DependencyGuidIndexEntry entry)
                ? entry.References
                : EmptyReferences;
        }

        public IReadOnlyList<string> GetReverseSources(string guid)
        {
            return !string.IsNullOrEmpty(guid) && m_reverseByGuid.TryGetValue(guid, out List<string> paths)
                ? paths
                : EmptyPaths;
        }

        public IReadOnlyList<string> GetExactReverseSources(string guid, long localFileId)
        {
            var key = new DependencyReferenceKey(guid, localFileId, true);
            return m_reverseExact.TryGetValue(key, out List<string> paths) ? paths : EmptyPaths;
        }

        private static void AddReverse<TKey>(Dictionary<TKey, List<string>> dictionary, TKey key, string path)
        {
            if (!dictionary.TryGetValue(key, out List<string> paths))
            {
                paths = new List<string>();
                dictionary.Add(key, paths);
            }

            if (paths.Count == 0 || !string.Equals(paths[paths.Count - 1], path, StringComparison.OrdinalIgnoreCase))
            {
                paths.Add(path);
            }
        }
    }

    internal sealed class DependencyGuidIndexBuildHandle
    {
        private readonly DependencyGuidIndexBuildProgress m_progress;
        private readonly CancellationTokenSource m_cancellation;
        private int m_consumers;
        public void Acquire() { Interlocked.Increment(ref m_consumers); }
        public void Release()
        {
            if (Interlocked.Decrement(ref m_consumers) <= 0 && !Task.IsCompleted) Cancel();
        }
        public void Cancel() { if (!Task.IsCompleted) m_cancellation?.Cancel(); }


        public readonly Task<DependencyGuidIndexSnapshot> Task;
        public readonly int TotalCount;
        public readonly int WorkerCount;
        public readonly bool IsCached;

        public int ProcessedCount => Volatile.Read(ref m_progress.ProcessedCount);
        public float Progress => TotalCount <= 0 ? 1f : Mathf.Clamp01(ProcessedCount / (float)TotalCount);

        public DependencyGuidIndexBuildHandle(Task<DependencyGuidIndexSnapshot> task, int totalCount,
            DependencyGuidIndexBuildProgress progress, int workerCount, bool isCached = false, CancellationTokenSource cancellation = null)
        {
            Task = task;
            TotalCount = totalCount;
            m_progress = progress;
            WorkerCount = workerCount;
            IsCached = isCached;
            m_cancellation = cancellation;
        }

        public DependencyGuidIndexBuildHandle(DependencyGuidIndexSnapshot snapshot)
            : this(System.Threading.Tasks.Task.FromResult(snapshot), snapshot.AssetCount,
                new DependencyGuidIndexBuildProgress { ProcessedCount = snapshot.AssetCount }, snapshot.WorkerCount, true)
        {
        }
    }

    internal sealed class DependencyGuidIndexBuildProgress
    {
        public int ProcessedCount;
    }

    internal sealed class DependencyGuidIndexStatus
    {
        public string State;
        public int AssetCount;
        public int TextAssetCount;
        public int ReferenceCount;
        public int ProcessedCount;
        public int TotalCount;
        public string VersionId;
        public DateTime BuiltUtc;
    }

    internal sealed class DependencyGuidIndexInvalidatedException : InvalidOperationException
    {
        internal static bool Contains(Exception exception)
        {
            if (exception is DependencyGuidIndexInvalidatedException) return true;
            if (exception is AggregateException aggregate) return aggregate.InnerExceptions.Any(Contains);
            return exception?.InnerException != null && Contains(exception.InnerException);
        }

        internal static bool IsExpectedInterruption(Exception exception)
        {
            if (exception is DependencyGuidIndexInvalidatedException || exception is OperationCanceledException) return true;
            if (exception is AggregateException aggregate) return aggregate.InnerExceptions.All(IsExpectedInterruption);
            return false;
        }

        public DependencyGuidIndexInvalidatedException()
            : base("资源已发生变化，当前 GUID 索引已失效，请重新扫描。")
        {
        }
    }

    internal static class DependencyGuidIndexService
    {
        private static readonly object SyncRoot = new object();
        // Test seam for a genuinely suspended production read. Runs only on the indexing worker.
        internal static Action<CancellationToken> BeforeSourceRead;
        private static readonly Dictionary<string, DependencyGuidIndexSnapshot> Snapshots =
            new Dictionary<string, DependencyGuidIndexSnapshot>(StringComparer.OrdinalIgnoreCase);

        private static readonly Dictionary<string, DependencyGuidIndexBuildHandle> Handles =
            new Dictionary<string, DependencyGuidIndexBuildHandle>(StringComparer.OrdinalIgnoreCase);

        private static readonly HashSet<Task> Workers = new HashSet<Task>();
        public static long Generation { get { lock (SyncRoot) return s_generation; } }
        public static bool HasPendingWork { get { lock (SyncRoot) return Workers.Any(task => !task.IsCompleted); } }
        public static void CancelAll()
        {
            lock (SyncRoot) foreach (var handle in Handles.Values) handle.Cancel();
        }
        private static long s_generation;
        private static int s_windowSessionCount;

        public static void OpenWindowSession()
        {
            lock (SyncRoot)
            {
                // Window ownership does not invalidate an independently owned scan.
                s_windowSessionCount++;
            }
        }

        public static void CloseWindowSession()
        {
            lock (SyncRoot)
            {
                if (s_windowSessionCount > 0) s_windowSessionCount--;
                // Window ownership does not invalidate an independently owned scan.
            }
        }

        public static DependencyGuidIndexBuildHandle BeginBuild(string folder, bool includePackages, bool forceRebuild = false, AuditConfigTemplate frozenRules = null, DependencyIndexLocalSettings frozenSettings = null)
        {
            folder = AuditScanUtility.NormalizeAssetFolder(folder);
            AuditConfigTemplate rules = frozenRules ?? AuditConfigStore.ActiveTemplate.Clone(AuditConfigStore.ActiveTemplate.Name);
            string scopeKey = GetScopeKey(folder, includePackages) + "|" + Hash128.Compute(JsonUtility.ToJson(rules));
            while (true)
            {
                long generation;
                lock (SyncRoot)
                {
                    generation = s_generation;
                    if (!forceRebuild && Snapshots.TryGetValue(scopeKey, out DependencyGuidIndexSnapshot snapshot))
                    {
                        return new DependencyGuidIndexBuildHandle(snapshot);
                    }

                    if (Handles.TryGetValue(scopeKey, out DependencyGuidIndexBuildHandle running) &&
                        !running.Task.IsCompleted)
                    {
                        return running;
                    }
                }

                List<DependencyGuidIndexSource> sources = CollectSources(folder, includePackages, rules);
                DependencyIndexLocalSettings settings = (frozenSettings ?? AuditConfigStore.DependencyIndexSettings).Clone();
                int workerCount = ResolveWorkerCount(settings, sources.Count);
                var progress = new DependencyGuidIndexBuildProgress();
                DependencyGuidIndexBuildHandle handle;
                lock (SyncRoot)
                {
                    if (generation != s_generation) continue;

                    var cancellation = new CancellationTokenSource();
                    var task = System.Threading.Tasks.Task.Run(() =>
                    {
                        DependencyGuidIndexSnapshot built = BuildSnapshot(scopeKey, sources, workerCount, progress, cancellation.Token);
                        lock (SyncRoot)
                        {
                            cancellation.Token.ThrowIfCancellationRequested();
                            if (generation != s_generation) throw new DependencyGuidIndexInvalidatedException();
                            if (Snapshots.Count >= 8) Snapshots.Clear();
                            Snapshots[scopeKey] = built;
                        }
                        return built;
                    });
                    handle = new DependencyGuidIndexBuildHandle(task, sources.Count, progress, workerCount, false, cancellation);
                    Workers.Add(task);
                    Handles[scopeKey] = handle;
                }

                handle.Task.ContinueWith(completed =>
                {
                    Exception failure = completed.IsFaulted ? completed.Exception.GetBaseException() : null;
                    if (failure != null && !DependencyGuidIndexInvalidatedException.IsExpectedInterruption(failure))
                        PackageDiagnostics.LogException("AssetProbe", new InvalidOperationException("[AssetProbe] GUID 索引构建失败：" + folder, failure));
                    lock (SyncRoot)
                    {
                        Workers.Remove(completed);
                        if (completed.IsFaulted) { var observedError = completed.Exception; }
                        if (Handles.TryGetValue(scopeKey, out DependencyGuidIndexBuildHandle current) &&
                            ReferenceEquals(current, handle))
                        {
                            Handles.Remove(scopeKey);
                        }
                    }
                }, TaskScheduler.Default);
                return handle;
            }
        }

        public static DependencyGuidIndexStatus GetStatus(string folder, bool includePackages)
        {
            string scopeKey = GetScopeKey(AuditScanUtility.NormalizeAssetFolder(folder), includePackages) + "|" + Hash128.Compute(JsonUtility.ToJson(AuditConfigStore.ActiveTemplate));
            lock (SyncRoot)
            {
                if (Handles.TryGetValue(scopeKey, out DependencyGuidIndexBuildHandle handle))
                {
                    if (handle.Task.IsFaulted)
                    {
                        return new DependencyGuidIndexStatus { State = "构建失败" };
                    }

                    return new DependencyGuidIndexStatus
                    {
                        State = handle.Task.IsCompleted ? "正在完成" : "正在构建",
                        ProcessedCount = handle.ProcessedCount,
                        TotalCount = handle.TotalCount
                    };
                }

                if (Snapshots.TryGetValue(scopeKey, out DependencyGuidIndexSnapshot snapshot))
                {
                    return new DependencyGuidIndexStatus
                    {
                        State = "已就绪",
                        AssetCount = snapshot.AssetCount,
                        TextAssetCount = snapshot.TextAssetCount,
                        ReferenceCount = snapshot.ReferenceCount,
                        VersionId = snapshot.VersionId,
                        BuiltUtc = snapshot.BuiltUtc
                    };
                }
            }

            return new DependencyGuidIndexStatus { State = "未建立" };
        }

        public static void MarkDirty(string folder, bool includePackages)
        {
            MarkAllDirty();
        }

        public static void MarkAllDirty()
        {
            lock (SyncRoot)
            {
                InvalidateAllLocked();
            }
        }

        public static void EnsureCurrent(DependencyGuidIndexSnapshot snapshot)
        {
            if (snapshot == null) throw new ArgumentNullException(nameof(snapshot));
            lock (SyncRoot)
            {
                if (!Snapshots.TryGetValue(snapshot.ScopeKey, out DependencyGuidIndexSnapshot current) ||
                    !ReferenceEquals(current, snapshot))
                {
                    throw new DependencyGuidIndexInvalidatedException();
                }
            }
        }

        private static void InvalidateAllLocked()
        {
            s_generation++;
            Snapshots.Clear();
            foreach (var handle in Handles.Values) handle.Cancel();
            // Keep live handles observable until their own completion callback removes them.
            Handles.Clear();
        }

        private static int ResolveWorkerCount(DependencyIndexLocalSettings settings, int sourceCount)
        {
            if (sourceCount <= 0) return 0;
            int configuredWorkers = settings.AutomaticWorkerCount
                ? Math.Min(8, Math.Max(2, Environment.ProcessorCount / 2))
                : Math.Min(32, Math.Max(1, settings.MaxWorkerCount));
            return Math.Min(configuredWorkers, sourceCount);
        }

        private static DependencyGuidIndexSnapshot BuildSnapshot(string scopeKey,
            IReadOnlyList<DependencyGuidIndexSource> sources, int workerCount,
            DependencyGuidIndexBuildProgress progress, CancellationToken cancellation)
        {
            var entries = new ConcurrentDictionary<string, DependencyGuidIndexEntry>(StringComparer.OrdinalIgnoreCase);

            Parallel.ForEach(sources,
                new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, workerCount), CancellationToken = cancellation }, source =>
            {
                try
                {
                    cancellation.ThrowIfCancellationRequested();
                    BeforeSourceRead?.Invoke(cancellation);
                    entries[source.AssetPath] = ParseSource(source, cancellation);
                }
                finally
                {
                    Interlocked.Increment(ref progress.ProcessedCount);
                }
            });

            List<DependencyGuidIndexEntry> ordered = entries.Values
                .OrderBy(item => item.AssetPath, StringComparer.OrdinalIgnoreCase)
                .ToList();

            return new DependencyGuidIndexSnapshot(scopeKey, ordered, workerCount);
        }

        private static List<DependencyGuidIndexSource> CollectSources(string folder, bool includePackages, AuditConfigTemplate rules)
        {
            var paths = new HashSet<string>(AuditScanUtility.FindAssetPaths(folder, "", rules), StringComparer.OrdinalIgnoreCase);
            if (includePackages)
            {
                string[] allPaths = AssetDatabase.GetAllAssetPaths();
                for (int i = 0; i < allPaths.Length; i++)
                {
                    string path = allPaths[i];
                    if (!path.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase) ||
                        AssetDatabase.IsValidFolder(path) || !AuditConfigStore.ShouldScanAssetPath(path, out _, rules)) continue;
                    paths.Add(path);
                }
            }

            var sources = new List<DependencyGuidIndexSource>(paths.Count);
            foreach (string path in paths.OrderBy(item => item, StringComparer.OrdinalIgnoreCase))
            {
                string absolutePath = ResolveAbsolutePath(path);
                if (string.IsNullOrEmpty(absolutePath)) continue;
                sources.Add(new DependencyGuidIndexSource
                {
                    AssetPath = path,
                    AssetGuid = AssetDatabase.AssetPathToGUID(path),
                    AbsolutePath = absolutePath,
                    MetaPath = absolutePath + ".meta"
                });
            }

            return sources;
        }

        private static string ResolveAbsolutePath(string assetPath)
        {
            string projectRoot = Directory.GetParent(Application.dataPath)?.FullName ?? Application.dataPath;
            if (assetPath.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(assetPath, "Assets", StringComparison.OrdinalIgnoreCase))
            {
                return Path.GetFullPath(Path.Combine(projectRoot, assetPath));
            }

            if (assetPath.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase))
            {
                UnityEditor.PackageManager.PackageInfo package =
                    UnityEditor.PackageManager.PackageInfo.FindForAssetPath(assetPath);
                if (package != null && !string.IsNullOrEmpty(package.resolvedPath))
                {
                    string prefix = $"Packages/{package.name}/";
                    string relative = assetPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                        ? assetPath.Substring(prefix.Length)
                        : string.Empty;
                    return Path.GetFullPath(Path.Combine(package.resolvedPath, relative));
                }

                return Path.GetFullPath(Path.Combine(projectRoot, assetPath));
            }

            return string.Empty;
        }

        private static DependencyGuidIndexEntry ParseSource(DependencyGuidIndexSource source, CancellationToken cancellation)
        {
            var references = new HashSet<DependencyReferenceKey>();
            bool sourceTextIndexed = false;
            bool metaIndexed = false;

            if (IsTextSerializedPath(source.AssetPath) && File.Exists(source.AbsolutePath))
            {
                sourceTextIndexed = TryParseFile(source.AbsolutePath, references, cancellation);
            }

            if (File.Exists(source.MetaPath))
            {
                metaIndexed = TryParseFile(source.MetaPath, references, cancellation);
            }

            return new DependencyGuidIndexEntry
            {
                AssetPath = source.AssetPath,
                AssetGuid = source.AssetGuid,
                SourceTextIndexed = sourceTextIndexed,
                MetaIndexed = metaIndexed,
                References = references
                    .OrderBy(item => item.Guid, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(item => item.HasLocalFileId ? item.LocalFileId : long.MinValue)
                    .ToList()
            };
        }

        internal static IReadOnlyList<DependencyReferenceKey> ParseReferences(string text)
        {
            var references = new HashSet<DependencyReferenceKey>();
            ParseReferences(text, references);
            return references.ToList();
        }

        private static bool TryParseFile(string path, HashSet<DependencyReferenceKey> references, CancellationToken cancellation)
        {
            try
            {
                var initial = new FileInfo(path);
                long initialLength = initial.Length;
                DateTime initialWrite = initial.LastWriteTimeUtc;
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                           FileShare.ReadWrite | FileShare.Delete))
                {
                    if (stream.Length > 64L * 1024 * 1024) throw new IOException("索引源超过单文件 64 MiB 读取预算。");
                    int sampleLength = (int)Math.Min(4096L, stream.Length);
                    var sample = new byte[sampleLength];
                    int bytesRead = stream.Read(sample, 0, sampleLength);
                    for (int i = 0; i < bytesRead; i++)
                    {
                        if (sample[i] == 0) return false;
                    }

                    stream.Position = 0L;
                    using (var reader = new StreamReader(stream, Encoding.UTF8, true, 4096, false))
                    {
                        var text = new StringBuilder();
                        var chars = new char[16384];
                        int count;
                        while ((count = reader.Read(chars, 0, chars.Length)) > 0)
                        {
                            cancellation.ThrowIfCancellationRequested();
                            text.Append(chars, 0, count);
                        }
                        cancellation.ThrowIfCancellationRequested();
                        ParseReferences(text.ToString(), references);
                        cancellation.ThrowIfCancellationRequested();
                    }
                }
                initial.Refresh();
                if (!initial.Exists || initial.Length != initialLength || initial.LastWriteTimeUtc != initialWrite)
                    throw new DependencyGuidIndexInvalidatedException();
                return true;
            }
            catch (DependencyGuidIndexInvalidatedException) { throw; }
            catch (OperationCanceledException) { throw; }
            catch (Exception exception)
            {
                throw new IOException("读取依赖索引源失败：" + path, exception);
            }
        }

        private static void ParseReferences(string text, HashSet<DependencyReferenceKey> references)
        {
            if (string.IsNullOrEmpty(text)) return;
            MatchCollection objectMatches = DependencyGuidPatterns.ObjectReference.Matches(text);
            for (int i = 0; i < objectMatches.Count; i++)
            {
                Match match = objectMatches[i];
                if (!long.TryParse(match.Groups[1].Value, out long localFileId)) continue;
                references.Add(new DependencyReferenceKey(match.Groups[2].Value, localFileId, true));
            }

            MatchCollection guidMatches = DependencyGuidPatterns.GuidReference.Matches(text);
            for (int i = 0; i < guidMatches.Count; i++)
            {
                references.Add(new DependencyReferenceKey(guidMatches[i].Groups[1].Value, 0L, false));
            }
        }

        private static bool IsTextSerializedPath(string assetPath)
        {
            return DependencyGuidPatterns.TextExtensions.Contains(Path.GetExtension(assetPath));
        }

        private static string GetScopeKey(string folder, bool includePackages)
        {
            return $"{folder.Replace('\\', '/').TrimEnd('/')}|packages:{includePackages}";
        }

        private sealed class DependencyGuidIndexSource
        {
            public string AssetPath;
            public string AssetGuid;
            public string AbsolutePath;
            public string MetaPath;
        }

        private static class DependencyGuidPatterns
        {
            public static readonly Regex ObjectReference = new Regex(
                @"fileID\s*:\s*(-?\d+)\s*,\s*guid\s*:\s*([0-9a-fA-F]{32})",
                RegexOptions.Compiled | RegexOptions.CultureInvariant);

            public static readonly Regex GuidReference = new Regex(
                "\"GUID:([0-9a-fA-F]{32})\"",
                RegexOptions.Compiled | RegexOptions.CultureInvariant);

            public static readonly HashSet<string> TextExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                ".prefab", ".unity", ".asset", ".mat", ".anim", ".controller", ".overrideController",
                ".playable", ".spriteatlas", ".renderTexture", ".cubemap", ".mask", ".shader", ".compute",
                ".shadergraph", ".shadersubgraph", ".vfx", ".asmdef", ".asmref", ".json", ".yaml", ".yml"
            };
        }
    }

    internal static class DependencyScanStrategyToolbar
    {
        private static readonly GUIContent[] StrategyLabels =
        {
            new GUIContent("GUID快速索引", "读取文本序列化引用并使用 GUID/localFileId 索引，速度最快。"),
            new GUIContent("混合校验", "先用 GUID 索引缩小范围，再用 Unity API 校验命中项。"),
            new GUIContent("Unity完整依赖", "使用 AssetDatabase.GetDependencies，口径最完整。")
        };

        public static void Draw(ref DependencyScanStrategy strategy, ref bool overridden,
            bool isRunning, string folder, bool includePackages)
        {
            using (new EditorGUI.DisabledScope(isRunning))
            {
                EditorGUILayout.BeginVertical(EditorStyles.helpBox);
                EditorGUILayout.BeginHorizontal();
                EditorGUILayout.LabelField("依赖解析方式", EditorStyles.boldLabel);
                GUILayout.FlexibleSpace();
                if (GUILayout.Button(new GUIContent("模板默认", "恢复当前配置模板的默认依赖解析方式"),
                        EditorStyles.miniButton, GUILayout.Width(68f)))
                {
                    strategy = AuditConfigStore.DefaultDependencyScanStrategy;
                    overridden = false;
                }
                EditorGUILayout.EndHorizontal();

                int next = GUILayout.Toolbar((int)strategy, StrategyLabels, GUILayout.Height(24f));
                if (next != (int)strategy)
                {
                    strategy = (DependencyScanStrategy)next;
                    overridden = true;
                }

                if (strategy != DependencyScanStrategy.UnityAssetDatabase)
                {
                    DrawIndexStatus(folder, includePackages);
                }
                EditorGUILayout.EndVertical();
            }
        }

        public static void DrawExactStatus(string folder, bool includePackages)
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField("精确解析方式", "GUID + localFileId", EditorStyles.boldLabel);
            DrawIndexStatus(folder, includePackages);
            EditorGUILayout.EndVertical();
        }

        public static string GetDisplayName(DependencyScanStrategy strategy)
        {
            switch (strategy)
            {
                case DependencyScanStrategy.GuidIndex: return "GUID快速索引";
                case DependencyScanStrategy.UnityAssetDatabase: return "Unity完整依赖";
                default: return "混合校验";
            }
        }

        private static void DrawIndexStatus(string folder, bool includePackages)
        {
            DependencyGuidIndexStatus status = DependencyGuidIndexService.GetStatus(folder, includePackages);
            EditorGUILayout.BeginHorizontal();
            string detail = status.State;
            if (status.State == "已就绪")
            {
                detail += $" · 资产 {status.AssetCount} · 文本 {status.TextAssetCount} · 引用 {status.ReferenceCount}";
            }
            else if (status.TotalCount > 0)
            {
                detail += $" · {status.ProcessedCount}/{status.TotalCount}";
            }
            EditorGUILayout.LabelField("索引：" + detail, EditorStyles.miniLabel);
            GUIContent refresh = EditorGUIUtility.IconContent("Refresh");
            refresh.tooltip = "标记索引过期，下次检查时重新读取变化内容";
            if (GUILayout.Button(refresh, EditorStyles.miniButton, GUILayout.Width(24f)))
            {
                DependencyGuidIndexService.MarkDirty(folder, includePackages);
            }
            EditorGUILayout.EndHorizontal();
        }
    }

    internal sealed class DependencyGuidIndexPostprocessor : AssetPostprocessor
    {
        private static void OnPostprocessAllAssets(string[] importedAssets, string[] deletedAssets,
            string[] movedAssets, string[] movedFromAssetPaths)
        {
            if ((importedAssets != null && importedAssets.Length > 0) ||
                (deletedAssets != null && deletedAssets.Length > 0) ||
                (movedAssets != null && movedAssets.Length > 0) ||
                (movedFromAssetPaths != null && movedFromAssetPaths.Length > 0))
            {
                DependencyGuidIndexService.MarkAllDirty();
            }
        }
    }

}
