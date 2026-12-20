using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Exact main-stage targets. No query opens scenes, changes selection, or creates objects.</summary>
    public static class FlowTargetService
    {
        // Object-handle identity only; never a service lifecycle/admission authority.
        private static readonly string Domain = Guid.NewGuid().ToString("N");

        public static void ValidateSelector(FlowObjectSelector selector)
        {
            if (selector == null) throw new FormatException("target is required.");
            ValidateScene(selector.scenePath, selector.sceneGuid, selector.sceneHandle, false);
            bool global = !string.IsNullOrEmpty(selector.globalObjectId), id = !string.IsNullOrEmpty(selector.instanceId);
            bool array = selector.hierarchy != null, path = !string.IsNullOrEmpty(selector.hierarchyPath);
            if ((global ? 1 : 0) + (id ? 1 : 0) + (array || path ? 1 : 0) != 1 || array && path)
                throw new FormatException("Use exactly one globalObjectId, instanceId, or hierarchy locator.");
            if (global && !GlobalObjectId.TryParse(selector.globalObjectId, out _))
                throw new FormatException("globalObjectId is invalid.");
            if (id && (!ulong.TryParse(selector.instanceId, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number == 0))
                throw new FormatException("instanceId must be a nonzero unsigned decimal string.");
            if (array || path)
            {
                ValidateScene(selector.scenePath, selector.sceneGuid, selector.sceneHandle, true);
                var segments = array ? selector.hierarchy : selector.hierarchyPath.Split('/');
                if (segments.Length == 0 || segments.Any(string.IsNullOrEmpty))
                    throw new FormatException("hierarchy must contain nonempty exact name segments.");
            }
        }

        public static void ValidateScene(string path, string guid, string handle = null, bool required = true)
        {
            if (!string.IsNullOrEmpty(path) && (!(path.StartsWith("Assets/", StringComparison.Ordinal)
                || path.StartsWith("Packages/", StringComparison.Ordinal) && path.Split('/').Length >= 3)
                || !path.EndsWith(".unity", StringComparison.Ordinal) || path.Contains("\\")
                || path.Split('/').Any(x => x == ".." || x == "." || x == "")))
                throw new FormatException("scenePath must be an exact Assets/.../*.unity or Packages/<name>/.../*.unity path.");
            ValidateGuid(guid);
            if (!string.IsNullOrEmpty(handle) && !ulong.TryParse(handle, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                throw new FormatException("sceneHandle must be an unsigned decimal string.");
            if (required && string.IsNullOrEmpty(path) && string.IsNullOrEmpty(guid) && string.IsNullOrEmpty(handle))
                throw new FormatException("An explicit scenePath, sceneGuid or sceneHandle is required.");
        }

        internal static void ValidateGuid(string guid)
        {
            if (!string.IsNullOrEmpty(guid) && (guid.Length != 32 || guid.Any(c => !Uri.IsHexDigit(c))))
                throw new FormatException("GUID must contain exactly 32 hexadecimal characters.");
        }

        public static Scene ResolveScene(string path, string guid = null, string handle = null, bool allowMissing = false)
        {
            ValidateScene(path, guid, handle);
            if (!string.IsNullOrEmpty(guid))
            {
                string found = AssetDatabase.GUIDToAssetPath(guid);
                if (!string.IsNullOrEmpty(path) && !string.Equals(found, path, StringComparison.Ordinal))
                    throw Error("STEP_TARGET_IDENTITY_MISMATCH", "scenePath and sceneGuid do not identify the same asset.");
                path = found;
                if (string.IsNullOrEmpty(path)) return MissingScene(allowMissing);
            }
            var matches = new List<Scene>();
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (!scene.IsValid() || EditorSceneManager.IsPreviewScene(scene)) continue;
                if (!string.IsNullOrEmpty(handle) && SceneId(scene) != handle || !string.IsNullOrEmpty(path) && scene.path != path) continue;
                matches.Add(scene);
            }
            if (matches.Count > 1) throw Error("STEP_TARGET_AMBIGUOUS", "More than one scene matches the exact selector.");
            return matches.Count == 1 ? matches[0] : MissingScene(allowMissing);
        }

        private static Scene MissingScene(bool allowed)
        {
            if (!allowed) throw Error("STEP_SCENE_NOT_FOUND", "The selected scene is not available in the main stage.");
            return default;
        }

        public static FlowObjectBinding BindObject(GameObject target)
        {
            RequireOrdinaryScene(target);
            return new FlowObjectBinding { instanceId = UPilotEntityIds.ToWireId(target).ToString(CultureInfo.InvariantCulture),
                sceneHandle = SceneId(target.scene), domain = Domain };
        }

        public static GameObject ResolveObject(FlowObjectSelector selector, FlowObjectBinding binding = null, bool allowMissing = false)
        {
            ValidateSelector(selector);
            GameObject result;
            if (binding != null)
            {
                if (binding.domain != Domain || !ulong.TryParse(binding.instanceId, out var id))
                    throw Error("STEP_TARGET_STALE", "The bound object belongs to another managed domain.");
                result = UPilotGameObjectService.FindByInstanceId(id);
                if (result == null) return MissingObject(allowMissing);
                RequireOrdinaryScene(result);
                if (SceneId(result.scene) != binding.sceneHandle)
                    throw Error("STEP_TARGET_STALE", "The bound object moved to another scene.");
                return result;
            }
            if (!string.IsNullOrEmpty(selector.instanceId))
                result = UPilotGameObjectService.FindByInstanceId(ulong.Parse(selector.instanceId, CultureInfo.InvariantCulture));
            else if (!string.IsNullOrEmpty(selector.globalObjectId))
            {
                GlobalObjectId.TryParse(selector.globalObjectId, out var global);
                result = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(global) as GameObject;
            }
            else
            {
                var scene = ResolveScene(selector.scenePath, selector.sceneGuid, selector.sceneHandle, allowMissing);
                if (!scene.IsValid() || !scene.isLoaded) return MissingObject(allowMissing);
                var segments = selector.hierarchy ?? selector.hierarchyPath.Split('/');
                IEnumerable<GameObject> candidates = scene.GetRootGameObjects();
                result = null;
                foreach (var segment in segments)
                {
                    var matches = candidates.Where(go => go != null && go.name == segment).Take(2).ToArray();
                    if (matches.Length > 1) throw Error("STEP_TARGET_AMBIGUOUS", "A hierarchy name has multiple exact matches: " + segment);
                    if (matches.Length == 0) return MissingObject(allowMissing);
                    result = matches[0];
                    candidates = result.transform.Cast<Transform>().Select(t => t.gameObject);
                }
            }
            if (result == null) return MissingObject(allowMissing);
            RequireOrdinaryScene(result);
            if (!string.IsNullOrEmpty(selector.scenePath) || !string.IsNullOrEmpty(selector.sceneGuid) || !string.IsNullOrEmpty(selector.sceneHandle))
            {
                var scene = ResolveScene(selector.scenePath, selector.sceneGuid, selector.sceneHandle);
                if (result.scene != scene) throw Error("STEP_TARGET_IDENTITY_MISMATCH", "The object is outside the selected scene.");
            }
            return result;
        }

        private static GameObject MissingObject(bool allowed)
        {
            if (!allowed) throw Error("STEP_OBJECT_NOT_FOUND", "The exact object does not exist.");
            return null;
        }

        internal static void RequireOrdinaryScene(GameObject target)
        {
            if (target == null) throw Error("STEP_OBJECT_NOT_FOUND", "The object no longer exists.");
            bool listed = false;
            for (int i = 0; i < SceneManager.sceneCount; i++) if (SceneManager.GetSceneAt(i) == target.scene) listed = true;
            if (!listed || !target.scene.isLoaded || EditorUtility.IsPersistent(target)
                || EditorSceneManager.IsPreviewScene(target.scene)
                || StageUtility.GetStageHandle(target) != StageUtility.GetMainStageHandle())
                throw Error("STEP_TARGET_SCOPE_UNSUPPORTED", "Only objects in ordinary loaded main-stage scenes are supported.");
        }

        public static string SceneId(Scene scene)
        {
#if UNITY_6000_4_OR_NEWER
            return scene.handle.GetRawData().ToString(CultureInfo.InvariantCulture);
#else
            return unchecked((ulong)(uint)scene.handle).ToString(CultureInfo.InvariantCulture);
#endif
        }

        public static Component ResolveComponent(GameObject target, string fullTypeName, int index)
        {
            if (string.IsNullOrWhiteSpace(fullTypeName) || !fullTypeName.Contains("."))
                throw new FormatException("componentType requires a fully qualified type name.");
            var matches = target.GetComponents<Component>().Where(c => c != null && c.GetType().FullName == fullTypeName).ToArray();
            if (index < 0 && matches.Length > 1) throw Error("STEP_TARGET_AMBIGUOUS", "Specify componentIndex for multiple components of the same type.");
            if (matches.Length == 0 || index >= matches.Length) return null;
            return matches[index < 0 ? 0 : index];
        }

        internal static FlowStepException Error(string code, string message) => new(code, message);
    }
}
