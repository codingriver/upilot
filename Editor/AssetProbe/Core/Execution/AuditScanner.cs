using System;
using PackageDiagnostics = CodingRiver.UPilot.PackageDiagnostics;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Codingriver.AssetProbe.Editor
{
    /// <summary>扫描算法的无界面上下文；Unity API 仍由 Editor 主线程执行。</summary>
    internal abstract class AuditScanner : IDisposable
    {
        internal readonly AuditRequest Request;
        protected readonly AuditResultSet CurrentResult;
        protected readonly AuditScannerAssets Assets;
        protected readonly IAuditUiProvider UiProvider;
        private readonly List<DependencyGuidIndexBuildHandle> m_leases = new List<DependencyGuidIndexBuildHandle>();
        internal bool CancelRequested;
        private double m_lastHeartbeat;
        internal float Progress;
        internal string ProgressText;
        protected AuditMode Mode { get; }
        protected AuditScanReport ScanReport => CurrentResult.ScanReport;
        protected bool IsCancellationRequested => CancelRequested;
        protected AuditScanner(AuditRequest request, AuditResultSet result)
        {
            Request = request;
            UiProvider = AuditUiAccess.Provider;
            CurrentResult = result;
            Mode = (AuditMode)Enum.Parse(typeof(AuditMode), request.mode);
            Assets = new AuditScannerAssets(request, result.ScanReport);
        }
        internal abstract IEnumerable<AuditResultItem> Scan();
        internal static void RecordCoverageGap(AuditResultSet result, string gap, string explanation)
        {
            if (result.CoverageGaps.Contains(gap)) return;
            result.CoverageGaps.Add(gap);
            PackageDiagnostics.Log("AssetProbe", LogType.Warning, "[AssetProbe] " + result.Id + " | " + gap + " | " + explanation);
        }
        protected bool ShouldYieldHeartbeat()
        {
            double now = EditorApplication.timeSinceStartup;
            if (!CancelRequested && now - m_lastHeartbeat < 0.008) return false;
            m_lastHeartbeat = now;
            return true;
        }
        protected AuditResultItem YieldHeartbeat(string text = null, float progress = -1f)
        {
            if (text != null) ProgressText = text;
            if (progress >= 0f) Progress = progress;
            return null;
        }
        protected void SetDependencyScanMetadata(DependencyScanStrategy strategy, string indexVersion = null,
            int indexAssetCount = 0, int indexReferenceCount = 0)
        {
            CurrentResult.HasDependencyScanMetadata = true;
            CurrentResult.DependencyScanStrategy = strategy;
            CurrentResult.DependencyIndexVersion = indexVersion;
            CurrentResult.DependencyIndexAssetCount = indexAssetCount;
            CurrentResult.DependencyIndexReferenceCount = indexReferenceCount;
        }
        protected void AddDependencyValidationCount(int count = 1) => CurrentResult.ValidatedCandidateCount += count;
        protected void AddDependencyFallbackCount(int count = 1) => CurrentResult.FallbackCount += count;
        protected DependencyGuidIndexBuildHandle AcquireIndex(string folder, bool packages)
        {
            var handle = DependencyGuidIndexService.BeginBuild(folder, packages, false, Request.rules, Request.indexSettings);
            handle.Acquire();
            m_leases.Add(handle);
            foreach (string path in Assets.FindAssetPaths(folder)) { }
            return handle;
        }
        public void Dispose()
        {
            CancelRequested = true;
            foreach (var lease in m_leases) lease.Release();
            m_leases.Clear();
        }
        protected static Regex CompileRegex(string pattern) => string.IsNullOrWhiteSpace(pattern) ? null :
            new Regex(pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

        internal static UnityEngine.Object ResolveTarget(AuditRequest request)
        {
            if (!string.IsNullOrEmpty(request.targetGlobalObjectId)) return AuditRequestIdentity.Resolve(request.targetGlobalObjectId);
            string path = request.targetAssetPath;
            if (!string.IsNullOrEmpty(request.targetGuid))
            {
                path = AssetDatabase.GUIDToAssetPath(request.targetGuid);
                if (!string.IsNullOrEmpty(request.targetAssetPath) && !string.Equals(path, request.targetAssetPath, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("目标 GUID 与路径不匹配。");
            }
            if (string.IsNullOrEmpty(path)) return null;
            if (request.targetLocalFileId != 0)
                return AssetDatabase.LoadAllAssetsAtPath(path).FirstOrDefault(item =>
                    AssetDatabase.TryGetGUIDAndLocalFileIdentifier(item, out string _, out long localId) && localId == request.targetLocalFileId);
            return AssetDatabase.LoadMainAssetAtPath(path);
        }
        protected static Transform ResolveRoot(AuditRequest request)
        {
            UnityEngine.Object target = AuditRequestIdentity.Resolve(request.rootGlobalObjectId);
            return target is GameObject gameObject ? gameObject.transform : (target as Component)?.transform;
        }
        protected static Type ResolveComponent(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            Type[] matches = TypeCache.GetTypesDerivedFrom<Component>()
                .Where(type => type.FullName == name || type.Name == name).ToArray();
            if (matches.Length != 1) throw new ArgumentException("组件类型不存在或名称不唯一：" + name);
            return matches[0];
        }
    }

    internal sealed class AuditScannerAssets
    {
        private readonly AuditConfigTemplate m_rules;
        private readonly AuditRequest m_request;
        private readonly AuditScanReport m_report;
        private readonly Dictionary<string, string[]> m_assetSets = new Dictionary<string, string[]>();
        internal AuditScannerAssets(AuditRequest request, AuditScanReport report) { m_request = request; m_rules = request.rules; m_report = report; }
        internal IEnumerable<string> FindAssetPaths(string folder, string filter = "")
        {
            string key = folder + "|" + filter;
            if (!m_assetSets.TryGetValue(key, out string[] paths))
            {
                paths = AuditScanUtility.FindAssetPaths(folder, filter, m_rules).OrderBy(path => path, StringComparer.Ordinal).ToArray();
                m_assetSets.Add(key, paths);
                foreach (var path in paths) m_report.RegisterCandidate(path);
            }
            return paths;
        }
        internal IEnumerable<string> FindPrefabPaths(UnityEngine.Object target, string folder)
        {
            string path = target == null ? null : AssetDatabase.GetAssetPath(target);
            if (!string.IsNullOrEmpty(path) && path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
            {
                m_report.RegisterCandidate(path);
                return new[] { path };
            }
            return FindAssetPaths(folder, "t:Prefab");
        }
        internal IReadOnlyList<Scene> AcceptedScenes() => AuditSceneScopes.Resolve(m_request);
        internal IEnumerable<GameObject> EnumerateSceneGameObjects(Transform root, bool all, bool inactive)
        {
            var objects = AuditScanUtility.EnumerateSceneGameObjects(root, all, inactive, m_rules, AcceptedScenes()).ToArray();
            foreach (var item in objects) m_report.RegisterCandidate("scene-object:" + item.GetInstanceID());
            return objects;
        }
    }

    public static class AuditRequestIdentity
    {
        public static string GlobalId(UnityEngine.Object value) => value == null || EditorUtility.IsPersistent(value)
            ? null : GlobalObjectId.GetGlobalObjectIdSlow(value).ToString();
        public static long LocalId(UnityEngine.Object value) => value != null &&
            AssetDatabase.TryGetGUIDAndLocalFileIdentifier(value, out string _, out long id) ? id : 0;
        internal static UnityEngine.Object Resolve(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            if (!GlobalObjectId.TryParse(id, out GlobalObjectId parsed)) throw new ArgumentException("GlobalObjectId 无效。");
            var value = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(parsed);
            if (value == null) throw new ArgumentException("场景对象已经失效。");
            return value;
        }
    }
}
