using System;

namespace Codingriver.AssetProbe.Editor
{
    [Serializable] public sealed class AssetObjectReference { public string guid, localFileId; }
    [Serializable] public sealed class AssetReferenceMapping { public AssetObjectReference source, target; }
    [Serializable] public class AssetEditingScope
    {
        public string[] paths;
        public bool recursive = true;
        public bool includeInactive = true;
        public string[] selectedItemIds;
    }
    [Serializable] public sealed class ObjectFieldChanges
    {
        public bool setName; public string name;
        public bool setTag; public string tag;
        public bool setLayer; public int layer;
        public bool setActive; public bool active = true;
        public bool setBehaviourEnabled; public bool behaviourEnabled = true;
    }
    [Serializable] public sealed class PrefabFieldsParameters : AssetEditingScope
    {
        public ObjectFieldChanges changes = new ObjectFieldChanges();
        public string componentType;
    }
    [Serializable] public sealed class ColliderTriggerOffParameters : AssetEditingScope { public AssetFieldTarget[] fields; }
    [Serializable] public sealed class ReferenceReplaceParameters : AssetEditingScope
    {
        public string fieldAdapter = "sprite";
        public AssetReferenceMapping[] mappings;
        public AssetFieldTarget[] fields;
    }
    [Serializable] public sealed class AssetFieldTarget
    {
        public string assetPath, objectId, propertyPath;
    }
    [Serializable] public sealed class PrefabOverrideParameters : AssetEditingScope
    {
        public string action;
        public AssetFieldTarget[] fields;
    }
    [Serializable] public sealed class MissingReferenceAssignment
    {
        public string assetPath, objectId, propertyPath;
        public AssetObjectReference target;
    }
    [Serializable] public sealed class MissingReferenceParameters : AssetEditingScope
    {
        public MissingReferenceAssignment[] assignments;
    }
    [Serializable] public sealed class AssetObjectTarget { public string assetPath, objectId; }
    [Serializable] public sealed class MissingScriptParameters : AssetEditingScope
    {
        public AssetObjectTarget[] targets;
    }
    [Serializable] public sealed class SceneFieldsParameters
    {
        public string[] objectIds;
        public ObjectFieldChanges changes = new ObjectFieldChanges();
        public string componentType;
    }
    [Serializable] public sealed class SceneSaveParameters { public string[] scenePaths; }
    [Serializable] public sealed class SceneReferenceReplaceParameters
    {
        public string[] objectIds;
        public string fieldAdapter = "sprite";
        public AssetReferenceMapping[] mappings;
        public string[] propertyPaths;
    }
    [Serializable] public sealed class ComponentEditParameters
    {
        public string scope = "prefab";
        public string action;
        public string componentType;
        public AssetObjectTarget[] targets;
    }
    [Serializable] public sealed class TextureImporterChanges
    {
        public bool setMaxSize; public int maxSize = 2048;
        public bool setCompression; public string compression = "Compressed";
        public bool setMipMap; public bool mipMap = true;
        public bool setReadWrite; public bool readWrite;
    }
    [Serializable] public sealed class TexturePlatformChanges
    {
        public string platform;
        public bool setMaxSize; public int maxSize = 2048;
        public bool setFormat; public string format = "Automatic";
        public bool setCompression; public string compression = "Compressed";
        public bool setCompressionQuality; public int compressionQuality = 50;
    }
    [Serializable] public sealed class TextureImporterParameters
    {
        public string[] paths;
        public bool recursive = true;
        public TextureImporterChanges changes = new TextureImporterChanges();
        public TexturePlatformChanges[] platforms;
    }
    [Serializable] public sealed class TexturePlatformClearParameters
    {
        public string[] paths;
        public bool recursive = true;
        public string[] platforms;
    }
    [Serializable] public sealed class ModelImporterParameters
    {
        public string[] paths;
        public bool recursive = true;
        public bool setReadWrite; public bool readWrite;
        public bool setMaterialImportMode; public string materialImportMode = "ImportStandard";
        public bool setImportAnimation; public bool importAnimation = true;
    }
}
