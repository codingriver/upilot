using System;
using System.Collections.Generic;
namespace Codingriver.AssetProbe.Editor
{
    [Serializable]
    public sealed class AuditFinding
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
    }
}
