// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace CodingRiver.UPilot.Rendering
{
    [Serializable] public sealed class RenderingObjectIdentity
    {
        public string key, guid, localFileId, globalObjectId, wireId, domainId, name, path, scenePath;
        // Prefab occurrences are captured positions within the scanned document, not source-component identities.
        public string prefabAssetGuid, prefabAssetPath, prefabOccurrencePath;
        // Upstream prefab definition only; empty when Unity reports no source (for example a base prefab's own renderer).
        public string sourceObjectKey;
        public int sceneHandle;
    }
    [Serializable] public sealed class RenderingSubMeshFact { public int index; public string topology, indexCount, triangleCount; }
    [Serializable] public sealed class RenderingMeshFact
    {
        public RenderingObjectIdentity identity;
        public int vertexCount;
        public string indexFormat;
        public bool isReadable;
        public Bounds localBounds;
        public string[] vertexAttributes = Array.Empty<string>();
        public List<RenderingSubMeshFact> subMeshes = new();
    }
    [Serializable] public sealed class RenderingMaterialFact
    {
        public RenderingObjectIdentity identity;
        public string shader, shaderKey, disableBatching;
        public bool enableInstancing, missing;
        public int renderQueue;
        public string[] keywords;
    }
    [Serializable] public sealed class RenderingCameraFact
    {
        public RenderingObjectIdentity identity;
        public bool orthographic, stereoEnabled;
        public float near, far;
        public int cullingMask, frame;
        public double observedAt;
        public Matrix4x4 projection, worldToCamera, culling;
        public Rect pixelRect;
        public string targetTexture;
    }
    [Serializable] public sealed class RenderingRendererFact
    {
        public RenderingObjectIdentity identity;
        public string rendererType, meshKey, shadowCasting, lightProbeUsage, reflectionProbeUsage;
        public string lodGroupKey, sortingGroupKey, candidateGroup, staticCandidateGroup, dynamicCandidateGroup;
        public int meshVertexCount, vertexAttributeCount, subMeshCount;
        public bool meshReadable;
        public bool enabled, active, hasPropertyBlock, receiveShadows, isPartOfStaticBatch, negativeScale;
        public int layer, sortingLayerId, sortingOrder, lightmapIndex, realtimeLightmapIndex, staticFlags, frame;
        public Vector4 lightmapScaleOffset, realtimeLightmapScaleOffset;
        public Bounds worldBounds;
        public double observedAt;
        public List<RenderingMaterialFact> materials = new();
        public List<string> visibilityReasons = new();
        public RenderingCameraFact camera;
        public string providerFacts;
    }
    [Serializable] public sealed class RenderingFinding
    {
        public string id, ruleId, objectKey, severity, evidenceKind = "inference", reason, observed, expected;
        public string confidence = "bounded", coverage = "partial";
    }
    public interface IRenderingPipelineFactsProvider
    {
        string Id { get; }
        string Version { get; }
        bool Supports(RenderPipelineAsset pipeline);
        string Read(Camera camera, Renderer renderer);
        string[] Limitations { get; }
    }

    /// <summary>Collection only. No settings, scan owner, AssetProbe dependency, or object mutation.</summary>
    public static class RenderingFacts
    {
        public static readonly string DomainId = Guid.NewGuid().ToString("N");
        public static IRenderingPipelineFactsProvider PipelineProvider { get; set; }
        public static Func<Object, ulong> WireIdentityProvider;
        public static Func<ulong, Object> WireObjectResolver;
        public static string Pipeline => GraphicsSettings.currentRenderPipeline == null ? "Built-in" : GraphicsSettings.currentRenderPipeline.GetType().FullName;
        public static string WireId(Object target)
        {
            if (WireIdentityProvider != null) return WireIdentityProvider(target).ToString(CultureInfo.InvariantCulture);
#if UNITY_6000_4_OR_NEWER
            return target == null ? "0" : EntityId.ToULong(target.GetEntityId()).ToString(CultureInfo.InvariantCulture);
#else
            return target == null ? "0" : ((ulong)(uint)target.GetInstanceID()).ToString(CultureInfo.InvariantCulture);
#endif
        }
        public static RenderingObjectIdentity Identity(Object target)
        {
            if (target == null) return null;
            var value = new RenderingObjectIdentity { name = target.name, domainId = DomainId, wireId = WireId(target), path = AssetDatabase.GetAssetPath(target) };
            if (EditorUtility.IsPersistent(target) && AssetDatabase.TryGetGUIDAndLocalFileIdentifier(target, out string guid, out long localId))
            { value.guid = guid; value.localFileId = localId.ToString(CultureInfo.InvariantCulture); value.key = "asset:" + guid + ":" + value.localFileId; }
            else
            {
                GameObject go = target as GameObject ?? (target as Component)?.gameObject;
                if (go != null)
                {
                    value.sceneHandle = go.scene.handle; value.scenePath = go.scene.path;
                    value.path = HierarchyPath(go.transform);
                    if (!Application.isPlaying && !string.IsNullOrEmpty(go.scene.path))
                        value.globalObjectId = GlobalObjectId.GetGlobalObjectIdSlow(target).ToString();
                }
                value.key = "live:" + DomainId + ":" + value.sceneHandle + ":" + value.wireId;
                if (!string.IsNullOrEmpty(value.globalObjectId)) value.key = "global:" + value.globalObjectId;
            }
            return value;
        }
        public static string HierarchyPath(Transform target)
        {
            string path = target.name;
            for (var parent = target.parent; parent != null; parent = parent.parent) path = parent.name + "/" + path;
            return path;
        }
        public static Object Resolve(string globalId, string wireId, string domainId = null)
        {
            if (!string.IsNullOrEmpty(globalId))
            {
                if (!GlobalObjectId.TryParse(globalId, out var parsed)) throw new ArgumentException("Invalid GlobalObjectId.");
                return GlobalObjectId.GlobalObjectIdentifierToObjectSlow(parsed);
            }
            if (domainId != DomainId) return null;
            if (!ulong.TryParse(wireId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id == 0) return null;
            if (WireObjectResolver != null) return WireObjectResolver(id);
#if UNITY_6000_4_OR_NEWER
            // Bounded callers resolve identities once at acceptance, never once per result row.
            foreach (var candidate in Resources.FindObjectsOfTypeAll<Object>()) if (candidate != null && WireId(candidate) == wireId) return candidate;
            return null;
#elif UNITY_6000_3_OR_NEWER
            return EditorUtility.EntityIdToObject((EntityId)unchecked((int)(uint)id));
#else
            return EditorUtility.InstanceIDToObject(unchecked((int)(uint)id));
#endif
        }
        public static Object ResolveIdentity(RenderingObjectIdentity identity)
        {
            if (identity == null) return null;
            // Reordering a prefab can reuse an occurrence path. Never resolve its historical child by position or source.
            if (!string.IsNullOrEmpty(identity.prefabAssetGuid)) return null;
            Object resolved = null;
            if (!string.IsNullOrEmpty(identity.guid))
            {
                string path = AssetDatabase.GUIDToAssetPath(identity.guid);
                if (string.IsNullOrEmpty(path)) return null;
                foreach (var candidate in AssetDatabase.LoadAllAssetsAtPath(path))
                    if (candidate != null && AssetDatabase.TryGetGUIDAndLocalFileIdentifier(candidate, out string guid, out long localId) && guid == identity.guid && localId.ToString(CultureInfo.InvariantCulture) == identity.localFileId) { resolved = candidate; break; }
                if (resolved == null && AssetDatabase.LoadMainAssetAtPath(path) is GameObject prefab)
                {
                    var stack = new Stack<Transform>(); stack.Push(prefab.transform); int visited = 0;
                    while (stack.Count > 0 && visited++ < 10000 && resolved == null)
                    {
                        var current = stack.Pop();
                        foreach (Object candidate in new Object[] { current.gameObject }.Concat(current.GetComponents<Component>().Cast<Object>()))
                            if (candidate != null && AssetDatabase.TryGetGUIDAndLocalFileIdentifier(candidate, out string guid, out long localId) && guid == identity.guid && localId.ToString(CultureInfo.InvariantCulture) == identity.localFileId) { resolved = candidate; break; }
                        for (int child = current.childCount - 1; child >= 0; child--) stack.Push(current.GetChild(child));
                    }
                }
            }
            else resolved = Resolve(identity.globalObjectId, identity.wireId, identity.domainId);
            return resolved != null && Identity(resolved).key == identity.key ? resolved : null;
        }
        public static RenderingMeshFact ReadMesh(Mesh mesh)
        {
            if (mesh == null) return null;
            var result = new RenderingMeshFact { identity = Identity(mesh), vertexCount = mesh.vertexCount, indexFormat = mesh.indexFormat.ToString(), isReadable = mesh.isReadable, localBounds = mesh.bounds };
            var attributes = mesh.GetVertexAttributes();
            result.vertexAttributes = new string[attributes.Length];
            for (int i = 0; i < attributes.Length; i++) result.vertexAttributes[i] = attributes[i].ToString();
            for (int i = 0; i < mesh.subMeshCount; i++) result.subMeshes.Add(new RenderingSubMeshFact { index = i, topology = mesh.GetTopology(i).ToString(), indexCount = mesh.GetIndexCount(i).ToString(CultureInfo.InvariantCulture), triangleCount = mesh.GetTopology(i) == MeshTopology.Triangles ? (mesh.GetIndexCount(i) / 3).ToString(CultureInfo.InvariantCulture) : "notApplicable" });
            return result;
        }
        public static RenderingCameraFact ReadCamera(Camera camera)
        {
            if (camera == null) return null;
            return new RenderingCameraFact { identity = Identity(camera), orthographic = camera.orthographic, stereoEnabled = camera.stereoEnabled,
                near = camera.nearClipPlane, far = camera.farClipPlane, cullingMask = camera.cullingMask, projection = camera.projectionMatrix,
                worldToCamera = camera.worldToCameraMatrix, culling = camera.cullingMatrix, pixelRect = camera.pixelRect,
                targetTexture = camera.targetTexture == null ? "" : Identity(camera.targetTexture).key, frame = Time.frameCount, observedAt = EditorApplication.timeSinceStartup };
        }
        public static RenderingRendererFact ReadRenderer(Renderer renderer, RenderingCameraFact camera)
        {
            if (renderer == null) throw new ArgumentNullException(nameof(renderer));
            var go = renderer.gameObject;
            var mesh = SharedMesh(renderer);
            var group = renderer.GetComponentInParent<SortingGroup>();
            var lod = renderer.GetComponentInParent<LODGroup>();
            var scale = renderer.transform.lossyScale;
            var result = new RenderingRendererFact { identity = Identity(renderer), rendererType = renderer.GetType().FullName,
                meshKey = mesh == null ? "" : Identity(mesh).key, enabled = renderer.enabled, active = go.activeInHierarchy,
                meshVertexCount = mesh == null ? 0 : mesh.vertexCount, vertexAttributeCount = mesh == null ? 0 : mesh.vertexAttributeCount, subMeshCount = mesh == null ? 0 : mesh.subMeshCount, meshReadable = mesh != null && mesh.isReadable,
                hasPropertyBlock = renderer.HasPropertyBlock(), worldBounds = renderer.bounds, layer = go.layer,
                sortingLayerId = renderer.sortingLayerID, sortingOrder = renderer.sortingOrder, lightmapIndex = renderer.lightmapIndex,
                realtimeLightmapIndex = renderer.realtimeLightmapIndex, lightmapScaleOffset = renderer.lightmapScaleOffset,
                realtimeLightmapScaleOffset = renderer.realtimeLightmapScaleOffset, staticFlags = (int)GameObjectUtility.GetStaticEditorFlags(go),
                isPartOfStaticBatch = renderer.isPartOfStaticBatch, negativeScale = scale.x * scale.y * scale.z < 0,
                shadowCasting = renderer.shadowCastingMode.ToString(), receiveShadows = renderer.receiveShadows,
                lightProbeUsage = renderer.lightProbeUsage.ToString(), reflectionProbeUsage = renderer.reflectionProbeUsage.ToString(),
                sortingGroupKey = group == null ? "" : Identity(group).key, lodGroupKey = lod == null ? "" : Identity(lod).key,
                frame = Time.frameCount, observedAt = EditorApplication.timeSinceStartup, camera = camera };
            foreach (var material in renderer.sharedMaterials)
                result.materials.Add(material == null ? new RenderingMaterialFact { missing = true } : new RenderingMaterialFact {
                    identity = Identity(material), shader = material.shader == null ? "" : material.shader.name,
                    shaderKey = material.shader == null ? "" : Identity(material.shader).key, renderQueue = material.renderQueue,
                    enableInstancing = material.enableInstancing, keywords = material.shaderKeywords,
                    disableBatching = material.GetTag("DisableBatching", false, "unknown") });
            if (!result.active) result.visibilityReasons.Add("inactive");
            if (!result.enabled) result.visibilityReasons.Add("disabled");
            if (camera == null) result.visibilityReasons.Add("cameraNotSelected");
            else
            {
                if ((camera.cullingMask & (1 << result.layer)) == 0) result.visibilityReasons.Add("layerExcluded");
                if (camera.stereoEnabled) result.visibilityReasons.Add("stereoViewUnknown");
                result.visibilityReasons.Add(ClassifyFrustum(camera.culling, result.worldBounds));
            }
            return result;
        }
        public static string ClassifyFrustum(Matrix4x4 culling, Bounds bounds)
        {
            for (int index = 0; index < 16; index++) if (!Finite(culling[index])) return "unknown";
            float determinant = culling.determinant;
            if (!Finite(determinant) || Mathf.Abs(determinant) < 1e-12f || !Finite(bounds.center) || !Finite(bounds.extents)
                || !Finite(bounds.min) || !Finite(bounds.max) || bounds.extents.x < 0 || bounds.extents.y < 0 || bounds.extents.z < 0) return "unknown";
            var planes = GeometryUtility.CalculateFrustumPlanes(culling);
            foreach (var plane in planes)
                if (!Finite(plane.normal) || !Finite(plane.distance) || !Finite(plane.normal.sqrMagnitude) || plane.normal.sqrMagnitude < 1e-12f) return "unknown";
            return GeometryUtility.TestPlanesAABB(planes, bounds) ? "intersectsFrustum" : "outsideFrustum";
        }
        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
        private static bool Finite(Vector3 value) => Finite(value.x) && Finite(value.y) && Finite(value.z);
        public static Mesh SharedMesh(Renderer renderer) => renderer is SkinnedMeshRenderer skinned ? skinned.sharedMesh : renderer.GetComponent<MeshFilter>()?.sharedMesh;
    }
}
