// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>An owned EditMode preview scene. Roots are created here, never adopted from the active scene.</summary>
    public sealed class FlowPreviewScene
    {
        private readonly FlowFixtureScope _scope;
        private readonly List<GameObject> _owned = new List<GameObject>();
        private Scene _scene;
        private GameObject _marker;
        private FlowPreviewScene(FlowFixtureScope scope) { _scope = scope; }
        internal static void RequireEdit()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isCompiling || EditorApplication.isUpdating)
                throw new InvalidOperationException("This fixture requires stable EditMode.");
        }
        /// <summary>Register ownership before acquisition; no active scene switch, save or global Undo.</summary>
        public static FlowPreviewScene Open(FlowFixtureScope scope)
        {
            if (scope == null) throw new ArgumentNullException(nameof(scope)); RequireEdit();
            var result = new FlowPreviewScene(scope);
            scope.Defer("preview scene", result.Close, () => !result._scene.IsValid() && result._marker == null);
            result._scene = EditorSceneManager.NewPreviewScene();
            // The private marker distinguishes the original scene from a subsequently reused scene handle.
            try { result._marker = result.AddObject("UPilot fixture owner", null, false, HideFlags.HideAndDontSave); }
            catch (Exception acquire)
            {
                // Still in the creation call, before the partially initialized scene was returned to anyone.
                try
                {
                    if (result._scene.IsValid() && (!EditorSceneManager.IsPreviewScene(result._scene) || !EditorSceneManager.ClosePreviewScene(result._scene)))
                        throw new InvalidOperationException("Partial preview scene could not be closed.");
                }
                catch (Exception cleanup) { throw new AggregateException("Preview acquisition and cleanup failed.", acquire, cleanup); }
                throw;
            }
            return result;
        }
        private GameObject AddObject(string name, Transform parent, bool active, HideFlags flags)
        {
            if (_owned.Count >= 256) throw new InvalidOperationException("Preview object limit reached.");
            var go = new GameObject(name);
            try
            {
                go.SetActive(false); SceneManager.MoveGameObjectToScene(go, _scene);
                if (parent != null) go.transform.SetParent(parent, false);
                go.hideFlags = flags; go.SetActive(active); _owned.Add(go); return go;
            }
            catch (Exception acquire)
            {
                try { if (go != null) Object.DestroyImmediate(go); }
                catch (Exception cleanup) { throw new AggregateException("Preview object creation and cleanup failed.", acquire, cleanup); }
                throw;
            }
        }
        /// <summary>Set active state before the caller adds any component. Children of this root belong to this fixture.</summary>
        public GameObject CreateRoot(string name, bool active = true, HideFlags flags = HideFlags.None)
        {
            _scope.BeforeAcquire(); RequireEdit();
            if (_marker == null || !_scene.IsValid() || _marker.scene != _scene) throw new InvalidOperationException("Original preview scene lost.");
            return AddObject(name, null, active, flags);
        }
        /// <summary>Create a child in this owned hierarchy. Borrowed scene roots and objects from other previews are rejected.</summary>
        public GameObject CreateChild(GameObject parent, string name, bool active = true, HideFlags flags = HideFlags.None)
        {
            _scope.BeforeAcquire(); RequireEdit();
            if (!_scene.IsValid() || _marker == null || _marker.scene != _scene || parent == null || parent.scene != _scene || parent == _marker || !_owned.Contains(parent.transform.root.gameObject))
                throw new InvalidOperationException("The parent is not in the original owned hierarchy.");
            return AddObject(name, parent.transform, active, flags);
        }
        private void Close()
        {
            if (!_scene.IsValid() && _marker == null && _owned.TrueForAll(go => go == null)) return;
            RequireEdit();
            if (!_scene.IsValid() || !EditorSceneManager.IsPreviewScene(_scene) || _marker == null || _marker.scene != _scene)
                throw new InvalidOperationException("Cannot prove original preview scene identity.");
            foreach (var root in _owned)
                if (root != null && root.scene != _scene) throw new InvalidOperationException("An owned root was moved outside the preview scene.");
            foreach (var root in _scene.GetRootGameObjects())
                if (!_owned.Contains(root)) throw new InvalidOperationException("Foreign root in preview scene; refusing to close it.");
            if (!EditorSceneManager.ClosePreviewScene(_scene) || _scene.IsValid() || !_owned.TrueForAll(go => go == null))
                throw new InvalidOperationException("Preview scene or its owned roots still exist.");
        }
        /// <summary>Create and own a non-persistent ScriptableObject. Imported assets cannot be registered for destruction.</summary>
        public static T CreateTransientAsset<T>(FlowFixtureScope scope) where T : ScriptableObject => CreateTransient(scope, typeof(T).Name, ScriptableObject.CreateInstance<T>);
        /// <summary>Create a new material; the supplied shader is borrowed, never destroyed.</summary>
        public static Material CreateMaterial(FlowFixtureScope scope, Shader shader)
        {
            if (shader == null) throw new ArgumentNullException(nameof(shader));
            return CreateTransient(scope, "material", () => new Material(shader));
        }
        private static T CreateTransient<T>(FlowFixtureScope scope, string name, Func<T> create) where T : Object
        {
            if (scope == null) throw new ArgumentNullException(nameof(scope)); RequireEdit(); T owned = null;
            scope.Defer(name, () => {
                if (owned == null) return; RequireEdit();
                if (EditorUtility.IsPersistent(owned)) throw new InvalidOperationException("Object is now a persistent asset; refusing destruction.");
                Object.DestroyImmediate(owned);
            }, () => owned == null);
            owned = create(); owned.hideFlags = HideFlags.DontSave; return owned;
        }
    }

    /// <summary>Own only the loaded contents of one prefab. Never saves, deletes or edits the source file.</summary>
    public static class FlowPrefabContents
    {
        /// <summary>Load the exact prefab into an isolated contents scene; verified unload is registered before loading.</summary>
        public static GameObject Load(FlowFixtureScope scope, string path)
        {
            if (scope == null) throw new ArgumentNullException(nameof(scope)); FlowPreviewScene.RequireEdit();
            if (string.IsNullOrEmpty(path) || !(path.StartsWith("Assets/", StringComparison.Ordinal) || path.StartsWith("Packages/", StringComparison.Ordinal))
                || !path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase) || path.IndexOfAny(new[] {'\\', ':', '\0'}) >= 0
                || Array.Exists(path.Split('/'), s => s.Length == 0 || s == "." || s == "..") || AssetDatabase.LoadAssetAtPath<GameObject>(path) == null)
                throw new ArgumentException("An existing project prefab asset path is required.", nameof(path));
            GameObject original = null; Scene scene = default;
            scope.Defer("prefab contents: " + System.IO.Path.GetFileName(path), () => {
                if (original == null && !scene.IsValid()) return;
                FlowPreviewScene.RequireEdit();
                if (original == null || !scene.IsValid() || original.scene != scene || EditorUtility.IsPersistent(original) || !EditorSceneManager.IsPreviewScene(scene))
                    throw new InvalidOperationException("Original prefab contents identity was lost.");
                PrefabUtility.UnloadPrefabContents(original);
            }, () => original == null && !scene.IsValid());
            original = PrefabUtility.LoadPrefabContents(path); scene = original.scene; return original;
        }
    }
}
