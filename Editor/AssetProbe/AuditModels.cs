using System;
using System.Collections.Generic;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    public enum AuditPageId
    {
        ReverseDependency = 0,
        Dependency = 1,
        Prefab = 2,
        Scene = 3,
        Missing = 4,
        Statistics = 5,
        Configuration = 6,
        Graph = 7,
        Convention = 8,
        Text = 9
    }

    public enum AuditMode
    {
        DirectReverseDependency = 0,
        RecursiveReverseDependency = 1,
        ReverseDependencyHierarchy = 2,
        SpriteExactReference = 3,
        DirectDependency = 4,
        RecursiveDependency = 5,
        DependencyHierarchy = 6,
        PrefabNested = 7,
        PrefabVariant = 8,
        PrefabOverride = 9,
        SceneObjectReference = 10,
        ComponentUsage = 11,
        SceneObjectStatistics = 12,
        MissingScript = 13,
        MissingSprite = 14,
        MissingReference = 15,
        CurrentResultStatistics = 16,
        SessionStatistics = 17,
        AuditConfiguration = 18,
        PrefabReference = 19,
        PrefabDependencyHealth = 20,
        HierarchyConvention = 21,
        UITextLocalization = 22,
        PrefabColliderStatistics = 23,
        CleanupCandidates = 24,
        DependencyManifest = 25
    }

    public enum AuditResultStatus
    {
        Info,
        Warning,
        Error
    }

    public enum DependencyScanStrategy
    {
        GuidIndex = 0,
        Hybrid = 1,
        UnityAssetDatabase = 2
    }

    public enum AuditResultSort
    {
        Default,
        Name,
        Type,
        Path,
        Depth,
        Status
    }

    public enum AuditResultViewMode
    {
        Detail,
        PrefabSummary
    }

    public enum AuditTextExportMode
    {
        Brief,
        Detailed
    }

    [Serializable]
    public sealed class AuditCountEntry
    {
        public string Name;
        public int Count;
    }

    [Serializable]
    public sealed class AuditResultItem
    {
        public string Id;
        public AuditResultStatus Status;
        public string ResultType;
        public string Name;
        public string AssetPath;
        public string ScenePath;
        public string SceneName;
        public string HierarchyPath;
        public string ComponentType;
        public string PropertyPath;
        public string EditAssetPath;
        public string EditObjectId;
        public string EditHierarchyPath;
        public string InstanceHierarchyPath;
        public string Detail;
        public string DependencyPath;
        public string Guid;
        public long LocalFileId;
        public long FileSizeBytes;
        public string GlobalObjectId;
        public int Depth;
        public bool IsDirect;
        public bool IsMissing;
        public bool IsIgnored;
        public bool Active = true;
        public bool Enabled = true;
        public bool IsTrigger;
        public bool HasRigidbody;
        public int TriggerOnCount;
        public int TriggerOffCount;
        public int EnabledCount;
        public int DisabledCount;
        public int ActiveCount;
        public int InactiveCount;
        public int RigidbodyCount;
        public int NoRigidbodyCount;
        public List<AuditCountEntry> ComponentCounts = new List<AuditCountEntry>();
        public int ComponentIndex = -1;
        public bool IsNestedPrefab;
        public bool CanEdit;
        public bool HasIsTriggerOverride;
        public string EditWarning;
        public string Layer;
        public string Tag;
        public string MatchedRule;
        public int Count = 1;
        public UnityEngine.Object Object;

        public string Location
        {
            get
            {
                if (!string.IsNullOrEmpty(AssetPath)) return AssetPath;
                if (!string.IsNullOrEmpty(ScenePath)) return ScenePath;
                return SceneName ?? string.Empty;
            }
        }

        public string SearchText => string.Join("|", new[]
        {
            ResultType, Name, AssetPath, EditAssetPath, ScenePath, SceneName, HierarchyPath,
            EditHierarchyPath, InstanceHierarchyPath, ComponentType, PropertyPath, Detail,
            DependencyPath, Layer, Tag, MatchedRule, EditWarning
        });

        public AuditResultItem Clone()
        {
            AuditResultItem clone = (AuditResultItem)MemberwiseClone();
            clone.ComponentCounts = new List<AuditCountEntry>();
            if (ComponentCounts != null)
            {
                for (int i = 0; i < ComponentCounts.Count; i++)
                {
                    AuditCountEntry entry = ComponentCounts[i];
                    clone.ComponentCounts.Add(new AuditCountEntry
                    {
                        Name = entry.Name,
                        Count = entry.Count
                    });
                }
            }
            return clone;
        }
    }

    [Serializable]
    public sealed class AuditStatistics
    {
        public int Total;
        public int Infos;
        public int Warnings;
        public int Errors;
        public int DirectCount;
        public int IndirectCount;
        public int ActiveCount;
        public int InactiveCount;
        public int EnabledCount;
        public int DisabledCount;

        public static AuditStatistics FromItems(IReadOnlyList<AuditResultItem> items)
        {
            var statistics = new AuditStatistics();
            if (items == null) return statistics;

            statistics.Total = items.Count;
            for (int i = 0; i < items.Count; i++)
            {
                AuditResultItem item = items[i];
                switch (item.Status)
                {
                    case AuditResultStatus.Error:
                        statistics.Errors++;
                        break;
                    case AuditResultStatus.Warning:
                        statistics.Warnings++;
                        break;
                    default:
                        statistics.Infos++;
                        break;
                }

                if (item.IsDirect) statistics.DirectCount++;
                else statistics.IndirectCount++;

                if (item.Active) statistics.ActiveCount++;
                else statistics.InactiveCount++;

                if (item.Enabled) statistics.EnabledCount++;
                else statistics.DisabledCount++;
            }

            return statistics;
        }
    }

    [Serializable]
    public sealed class AuditResultSet
    {
        public string Id = System.Guid.NewGuid().ToString("N");
        public string Title;
        public AuditPageId PageId;
        public AuditMode Mode;
        public string TargetName;
        public string TargetId;
        public string ScopeDescription;
        public string CreatedTime = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        public double ElapsedSeconds;
        public string ConfigTemplateName;
        [SerializeReference] public AuditResultViewDefinition ResultViewDefinition;
        public AuditResultViewMode ViewMode;
        public bool ViewModeSpecified;
        public bool HasDependencyScanMetadata;
        public DependencyScanStrategy DependencyScanStrategy;
        public string DependencyIndexVersion;
        public int DependencyIndexAssetCount;
        public int DependencyIndexReferenceCount;
        public int ValidatedCandidateCount;
        public int FallbackCount;
        public int IgnoredCount;
        public List<AuditResultItem> Items = new List<AuditResultItem>();
        public AuditStatistics Statistics = new AuditStatistics();
        [NonSerialized] public List<AuditResultItem> TextDetailItems;
        public AuditColliderSummary ColliderSummary = new AuditColliderSummary();
        public List<string> CoverageGaps = new List<string>();

        [SerializeField] private AuditScanReport m_scanReport = new AuditScanReport();

        internal AuditScanReport ScanReport
        {
            get
            {
                if (m_scanReport == null) m_scanReport = new AuditScanReport();
                return m_scanReport;
            }
            set => m_scanReport = value ?? new AuditScanReport();
        }

        public void RefreshStatistics()
        {
            Statistics = AuditStatistics.FromItems(Items);
        }

        public AuditResultSet Clone()
        {
            var clone = new AuditResultSet
            {
                Id = System.Guid.NewGuid().ToString("N"),
                Title = Title,
                PageId = PageId,
                Mode = Mode,
                TargetName = TargetName,
                TargetId = TargetId,
                ScopeDescription = ScopeDescription,
                CreatedTime = CreatedTime,
                ElapsedSeconds = ElapsedSeconds,
                ConfigTemplateName = ConfigTemplateName,
                ResultViewDefinition = ResultViewDefinition?.Clone(),
                ViewMode = ViewMode,
                ViewModeSpecified = ViewModeSpecified,
                HasDependencyScanMetadata = HasDependencyScanMetadata,
                DependencyScanStrategy = DependencyScanStrategy,
                DependencyIndexVersion = DependencyIndexVersion,
                DependencyIndexAssetCount = DependencyIndexAssetCount,
                DependencyIndexReferenceCount = DependencyIndexReferenceCount,
                ValidatedCandidateCount = ValidatedCandidateCount,
                FallbackCount = FallbackCount,
                IgnoredCount = IgnoredCount,
                ScanReport = ScanReport.Clone(),
                ColliderSummary = ColliderSummary.Clone(),
                CoverageGaps = new List<string>(CoverageGaps),
                Statistics = Statistics == null
                    ? new AuditStatistics()
                    : new AuditStatistics
                    {
                        Total = Statistics.Total,
                        Infos = Statistics.Infos,
                        Warnings = Statistics.Warnings,
                        Errors = Statistics.Errors,
                        DirectCount = Statistics.DirectCount,
                        IndirectCount = Statistics.IndirectCount,
                        ActiveCount = Statistics.ActiveCount,
                        InactiveCount = Statistics.InactiveCount,
                        EnabledCount = Statistics.EnabledCount,
                        DisabledCount = Statistics.DisabledCount
                    }
            };

            for (int i = 0; i < Items.Count; i++)
            {
                clone.Items.Add(Items[i].Clone());
            }

            if (TextDetailItems != null)
            {
                clone.TextDetailItems = new List<AuditResultItem>(TextDetailItems.Count);
                for (int i = 0; i < TextDetailItems.Count; i++)
                {
                    AuditResultItem item = TextDetailItems[i];
                    if (item != null) clone.TextDetailItems.Add(item.Clone());
                }
            }

            return clone;
        }
    }

    [Serializable]
    public sealed class AuditSessionRecord
    {
        public string Time;
        public AuditPageId PageId;
        public AuditMode Mode;
        public string TargetName;
        public int ResultCount;
        public double ElapsedSeconds;
    }

    public static class AuditSessionStore
    {
        private static readonly List<AuditSessionRecord> Records = new List<AuditSessionRecord>();

        public static IReadOnlyList<AuditSessionRecord> All => Records;

        public static void Add(AuditResultSet resultSet)
        {
            if (resultSet == null) return;
            Records.Add(new AuditSessionRecord
            {
                Time = DateTime.Now.ToString("HH:mm:ss"),
                PageId = resultSet.PageId,
                Mode = resultSet.Mode,
                TargetName = resultSet.TargetName,
                ResultCount = resultSet.Items.Count,
                ElapsedSeconds = resultSet.ElapsedSeconds
            });
        }

        public static void Clear()
        {
            Records.Clear();
        }
    }

    public static class AuditResultRepository
    {
        private static readonly Dictionary<AuditMode, AuditResultSet> LatestResults =
            new Dictionary<AuditMode, AuditResultSet>();

        public static IReadOnlyDictionary<AuditMode, AuditResultSet> All => LatestResults;

        public static void Set(AuditResultSet resultSet)
        {
            if (resultSet == null) return;
            LatestResults[resultSet.Mode] = resultSet;
        }

        public static AuditResultSet Get(AuditMode mode)
        {
            LatestResults.TryGetValue(mode, out AuditResultSet resultSet);
            return resultSet;
        }

        public static void Clear()
        {
            LatestResults.Clear();
        }
    }

    public static class AuditNames
    {
        public static string GetTitle(AuditMode mode)
        {
            switch (mode)
            {
                case AuditMode.DirectReverseDependency: return "直接被依赖";
                case AuditMode.RecursiveReverseDependency: return "递归被依赖";
                case AuditMode.ReverseDependencyHierarchy: return "被依赖层级";
                case AuditMode.SpriteExactReference: return "Sprite精确被引用";
                case AuditMode.DirectDependency: return "直接依赖";
                case AuditMode.RecursiveDependency: return "递归依赖";
                case AuditMode.DependencyHierarchy: return "依赖层级";
                case AuditMode.PrefabNested: return "嵌套关系";
                case AuditMode.PrefabVariant: return "变体关系";
                case AuditMode.PrefabOverride: return "覆盖检查";
                case AuditMode.PrefabReference: return "Prefab字段引用";
                case AuditMode.PrefabDependencyHealth: return "Prefab依赖图健康";
                case AuditMode.CleanupCandidates: return "清理候选";
                case AuditMode.DependencyManifest: return "多入口依赖清单";
                case AuditMode.PrefabColliderStatistics: return "Collider统计";
                case AuditMode.SceneObjectReference: return "场景对象引用";
                case AuditMode.ComponentUsage: return "组件使用";
                case AuditMode.SceneObjectStatistics: return "对象统计";
                case AuditMode.HierarchyConvention: return "Layer/Tag/命名规范";
                case AuditMode.UITextLocalization: return "UI文本与本地化";
                case AuditMode.MissingScript: return "Missing Script";
                case AuditMode.MissingSprite: return "Missing Sprite";
                case AuditMode.MissingReference: return "Missing引用";
                case AuditMode.CurrentResultStatistics: return "当前结果统计";
                case AuditMode.SessionStatistics: return "当前会话汇总";
                case AuditMode.AuditConfiguration: return "审计配置";
                default: return mode.ToString();
            }
        }

        public static string GetDescription(AuditMode mode)
        {
            switch (mode)
            {
                case AuditMode.DirectReverseDependency: return "查找直接引用目标资源的资产和已加载场景对象。";
                case AuditMode.RecursiveReverseDependency: return "查找直接或间接依赖目标资源的全部资产。";
                case AuditMode.ReverseDependencyHierarchy: return "以层级方式查看目标资源的反向依赖链。";
                case AuditMode.SpriteExactReference: return "使用 GUID 和 localFileId 精确查找 Sprite 引用。";
                case AuditMode.DirectDependency: return "查看目标资源直接使用的资源。";
                case AuditMode.RecursiveDependency: return "查看目标资源的完整递归依赖。";
                case AuditMode.DependencyHierarchy: return "以层级方式查看目标资源的依赖链。";
                case AuditMode.PrefabNested: return "检查 Prefab 的嵌套关系和嵌套深度。";
                case AuditMode.PrefabVariant: return "检查 Prefab Variant 与 Base Prefab 继承链。";
                case AuditMode.PrefabOverride: return "只读检查嵌套 Prefab 的属性和组件覆盖。";
                case AuditMode.PrefabReference: return "检查 Prefab 组件序列化字段引用的其他 Prefab，并记录组件、属性和层级位置。";
                case AuditMode.PrefabDependencyHealth: return "检查 Prefab 依赖图中的循环、高扇入、高扇出、根节点、叶子节点和孤立节点。";
                case AuditMode.CleanupCandidates: return "检查候选目录内资产及引用链，预览可清理的资源。";
                case AuditMode.DependencyManifest: return "从显式入口读取全部 Unity 依赖，导出唯一资产清单。";
                case AuditMode.PrefabColliderStatistics: return "统计 Prefab 中的 Collider、Is Trigger、Rigidbody、组件启用状态和对象层级状态；可在确认后将选中项 Is Trigger 从 On 改为 Off，不检查脚本事件。";
                case AuditMode.SceneObjectReference: return "检查已加载场景中哪些组件引用了目标场景对象。";
                case AuditMode.ComponentUsage: return "统计组件在场景或 Prefab 中的使用位置。";
                case AuditMode.SceneObjectStatistics: return "统计场景对象、组件、Layer、Renderer 和材质数据。";
                case AuditMode.HierarchyConvention: return "只读检查场景或 Prefab 的 Layer、Tag、名称空白、默认名称和同级重名。";
                case AuditMode.UITextLocalization: return "检查 UGUI Text 和可选 TMP 文本的硬编码、空文本、长度、禁用状态和重复内容。";
                case AuditMode.MissingScript: return "检查场景或 Prefab 中的 Missing Script。";
                case AuditMode.MissingSprite: return "检查 Image 和 SpriteRenderer 的 Missing Sprite。";
                case AuditMode.MissingReference: return "检查序列化对象字段中的 Missing 引用。";
                case AuditMode.CurrentResultStatistics: return "按类型汇总已有审计结果，不重新扫描。";
                case AuditMode.SessionStatistics: return "汇总当前 Editor 会话执行过的审计任务。";
                case AuditMode.AuditConfiguration: return "维护审计配置模板、忽略规则和白名单规则。";
                default: return string.Empty;
            }
        }

        public static string GetProgressContext(AuditMode mode)
        {
            switch (mode)
            {
                case AuditMode.PrefabNested: return "Prefab嵌套扫描";
                case AuditMode.PrefabVariant: return "Prefab变体扫描";
                case AuditMode.PrefabOverride: return "Prefab覆盖扫描";
                case AuditMode.PrefabReference: return "Prefab引用扫描";
                case AuditMode.PrefabDependencyHealth: return "Prefab依赖图扫描";
                case AuditMode.CleanupCandidates: return "清理候选扫描";
                case AuditMode.DependencyManifest: return "原生递归依赖";
                case AuditMode.PrefabColliderStatistics: return "Prefab直接扫描";
                case AuditMode.SceneObjectReference: return "Scene引用扫描";
                case AuditMode.ComponentUsage: return "组件使用扫描";
                case AuditMode.SceneObjectStatistics: return "Scene统计扫描";
                case AuditMode.HierarchyConvention: return "层级规范扫描";
                case AuditMode.UITextLocalization: return "UI文本扫描";
                case AuditMode.MissingScript:
                case AuditMode.MissingSprite:
                case AuditMode.MissingReference:
                    return "Missing内容扫描";
                case AuditMode.CurrentResultStatistics: return "已有结果统计";
                case AuditMode.SessionStatistics: return "会话结果统计";
                default: return string.Empty;
            }
        }
    }
}
