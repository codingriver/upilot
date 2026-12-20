using System;
using System.Collections.Generic;

namespace Codingriver.AssetProbe.Editor
{
    [Serializable]
    public sealed class SpriteAssetReference
    {
        public string guid;
        // Unity local IDs are 64-bit. Never send these as JSON numbers.
        public string localFileId;
    }

    [Serializable]
    public sealed class SpriteReplaceRequest
    {
        public string requestId;
        public SpriteAssetReference source;
        public SpriteAssetReference target;
        public string[] paths;
        public bool recursive = true;
        public bool includeInactive = true;
        public bool includeSpriteRenderer = true;
        public bool includeImage = true;
        // Null selects all direct writes. Changing selection requires another preview.
        public string[] selectedItemIds;
    }

    [Serializable]
    public sealed class SpriteReplaceApplyRequest
    {
        public string requestId;
        public string planId;
        public string token;
    }

    [Serializable]
    public sealed class AssetOperationDescriptor
    {
        public string id;
        public string version = "1";
        public string schema;
        public string parameterType;
        public string previewKind = "full";
        public int previewTimeoutSeconds = AssetOperationCatalog.DefaultPreviewTimeoutSeconds;
        public string[] modes = { "EditMode" };
        public string[] dependencies = Array.Empty<string>();
        public string unavailableReason;
        public string label;
        public string kind;
        public bool available;
        public bool previewRequired;
        public string targets;
        public string effects;
        public string limitation;
    }

    [Serializable]
    public sealed class AssetOperationCatalog
    {
        internal const int DefaultPreviewTimeoutSeconds = 120;
        public string pluginId = "assetprobe";
        public bool enabled;
        public bool uguiAvailable;
        public int previewTimeoutSeconds = DefaultPreviewTimeoutSeconds;
        public int planLifetimeSeconds = 300;
        public int applyTimeoutSeconds = 600;
        public int maxItems = 20000;
        public int defaultPageSize = 100;
        public int maxPageSize = 500;
        public string failurePolicy = "stop_and_log_no_retry";
        public List<AssetOperationDescriptor> operations = new List<AssetOperationDescriptor>();
        public AssetCreationTemplateInfo[] creationTemplates = Array.Empty<AssetCreationTemplateInfo>();
        public AssetProjectActionInfo[] projectActions = Array.Empty<AssetProjectActionInfo>();
    }

    [Serializable]
    public sealed class AssetOperationStatus
    {
        public string operationTaskId;
        public string requestId;
        public string kind;
        public string operationId;
        public string operationVersion;
        public string status;
        public bool terminal;
        public string planId;
        public string token;
        public string coverage;
        public string impactCoverage = "selected_scope_only_external_inheritance_unknown";
        public int candidateCount;
        public int inspectedCount;
        public int resultCount;
        public int directCount;
        public int inheritedCount;
        public int blockedCount;
        public int excludedBlockedCount;
        public int selectedCount;
        public int savedCount;
        public int verifiedCount;
        public string error;
        public string currentPath;
        public bool cleanupPending;
        public bool fileMayHaveChanged;
        public double elapsedSeconds;
        public double timeoutSeconds;
        public double maxSliceMilliseconds;
    }

    [Serializable]
    public sealed class SpriteReplaceResultItem
    {
        public string itemId;
        public string assetPath;
        public string objectPath;
        public string componentType;
        public string componentId;
        public string propertyPath = "m_Sprite";
        public string kind; // direct, inherited, blocked
        public string sourceAssetPath;
        public string sourceItemId;
        public bool existingOverride;
        public bool selected;
        public string status;
        public string reason;
    }

    [Serializable]
    public sealed class SpriteReplaceResultPage
    {
        public string operationTaskId;
        public string requestId;
        public string status;
        public string coverage;
        public int offset;
        public int total;
        public bool hasMore;
        public List<SpriteReplaceResultItem> items = new List<SpriteReplaceResultItem>();
    }

    [Serializable]
    public sealed class AssetOperationObservation
    {
        public bool hasActiveWork;
        public bool cleanupPending;
        public bool holdsUnityResources;
        public string operationTaskId;
        public string status;
    }
}
