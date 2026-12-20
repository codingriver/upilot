using System;
using System.Collections.Generic;

namespace Codingriver.AssetProbe.Editor
{
    /// <summary>显式审计输入。接受时复制；不读取窗口状态或本机偏好。</summary>
    [Serializable]
    public sealed class AuditRequest
    {
        public string scanId;
        public string mode;
        public string scope = "PrefabFolder";
        public string folder = "Assets";
        public string[] rootAssets = Array.Empty<string>();
        public string[] keepPaths = Array.Empty<string>();
        public string[] reviewPaths = Array.Empty<string>();
        public string targetAssetPath;
        public string targetGuid;
        public long targetLocalFileId;
        public string targetGlobalObjectId;
        public string rootGlobalObjectId;
        // Acceptance overwrites this snapshot; callers cannot choose or enlarge it after admission.
        public List<AuditSceneIdentity> acceptedScenes = new List<AuditSceneIdentity>();
        public bool uguiAvailable;
        public int timeoutSeconds = 600;
        public string strategy = "Hybrid";
        public bool includePackages;
        public bool includeLoadedScenes = true;
        public bool includeInactive = true;
        public bool includeDisabled = true;
        public bool filterScripts = true;
        public bool filterCode = true;
        public int maxDepth;
        public string componentType;
        public bool includePropertyOverrides = true;
        public bool includeAddedComponents = true;
        public bool includeRemovedComponents = true;
        public bool includeAddedObjects = true;
        public bool includeAnimator = true;
        public bool checkImage = true;
        public bool checkSpriteRenderer = true;
        public bool checkCustomSprite = true;
        public int highFanIn = 10;
        public int highFanOut = 10;
        public bool reportRoots;
        public bool reportLeaves;
        public bool reportIsolated = true;
        public string allowedLayers = "";
        public string allowedTags = "";
        public bool checkUnnamedLayer = true;
        public bool checkWhitespace = true;
        public bool checkDefaultNames = true;
        public bool checkDuplicateSiblings = true;
        public string defaultNames = "GameObject,Image,Text,Button,Panel";
        public string nameRegex = "";
        public bool includeTmp = true;
        public bool checkHardcoded = true;
        public bool checkEmpty = true;
        public bool checkDuplicate = true;
        public bool checkDisabled = true;
        public bool ignoreNumericOnly = true;
        public int maxLength = 80;
        public string localizationComponents = "LocalizeStringEvent,LocalizedText,LocalizationText";
        public string localizationKeyRegex = "";
        public AuditConfigTemplate rules = new AuditConfigTemplate();
        public DependencyIndexLocalSettings indexSettings = new DependencyIndexLocalSettings();
    }

    [Serializable]
    public sealed class AuditSceneIdentity
    {
        public int handle;
        public string path;
    }

    [Serializable]
    public sealed class AuditPluginObservation
    {
        public bool enabled;
        public bool available = true;
        public bool uguiAvailable;
        public bool hasActiveWork;
        public bool cleanupPending;
        public bool holdsUnityResources;
        public string scanId;
        public string status;
    }

    [Serializable]
    public sealed class AuditRunStatus
    {
        public int schemaVersion = 1;
        public string scanId;
        public string mode;
        public string status;
        public bool terminal;
        public string reason;
        public string coverage;
        public string cleanupState;
        public bool uguiAvailable;
        public List<string> coverageGaps = new List<string>();
        public float progress;
        public string progressText;
        public double elapsedSeconds;
        public int timeoutSeconds;
        public int resultCount;
        public int ignoredCount;
        public int candidateCount;
        public int successCount;
        public int pendingCount;
        public int loadVerifiedCount;
        public int failedCount;
        public int incompleteCount;
        public int skippedCount;
        public string strategy;
        public string indexVersion;
        public int indexAssetCount;
        public int indexReferenceCount;
        public int validationCount;
        public int fallbackCount;
        public string rulesJson;
        public string requestJson;
        public string projectPath;
        public long sourceGeneration;
        public List<AuditFailureDto> failures = new List<AuditFailureDto>();
    }

    [Serializable]
    public sealed class AuditFailureDto
    {
        public string assetPath;
        public string objectPath;
        public string kind;
        public string reason;
        public string detail;
    }

    [Serializable]
    public sealed class AuditResultPage
    {
        public string scanId;
        public string status;
        public string coverage;
        public int offset;
        public int total;
        public bool hasMore;
        public List<AuditFinding> items = new List<AuditFinding>();
    }
}
