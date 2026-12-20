using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Codingriver.AssetProbe.Editor
{
    /// <summary>受理时冻结场景身份；切换活动场景或之后打开场景不改变原扫描范围。</summary>
    internal static class AuditSceneScopes
    {
        internal static void Freeze(AuditRequest request)
        {
            var scenes = new List<Scene>();
            AuditMode mode = (AuditMode)Enum.Parse(typeof(AuditMode), request.mode);
            bool loadedReferences = (int)mode <= 3 && request.includeLoadedScenes;
            if (request.scope == "LoadedScenes" || loadedReferences)
            {
                for (int i = 0; i < SceneManager.sceneCount; i++)
                {
                    Scene scene = SceneManager.GetSceneAt(i);
                    if (scene.IsValid() && scene.isLoaded) scenes.Add(scene);
                }
            }
            else if (request.scope == "CurrentScene") scenes.Add(SceneManager.GetActiveScene());
            else if (request.scope == "SelectedRoot")
            {
                UnityEngine.Object root = AuditRequestIdentity.Resolve(request.rootGlobalObjectId);
                scenes.Add(root is GameObject go ? go.scene : ((Component)root).gameObject.scene);
            }
            if (scenes.Any(scene => !scene.IsValid() || !scene.isLoaded))
                throw new ArgumentException("受理时场景不可用。");
            request.acceptedScenes = scenes.Select(scene => new AuditSceneIdentity { handle = scene.handle, path = scene.path }).ToList();
        }

        internal static bool IsCurrent(AuditRequest request)
        {
            foreach (var identity in request.acceptedScenes)
            {
                Scene scene = FindLoadedScene(identity.handle);
                if (!scene.IsValid() || !scene.isLoaded || scene.path != identity.path) return false;
            }
            if (request.scope == "SelectedRoot")
            {
                UnityEngine.Object root;
                try { root = AuditRequestIdentity.Resolve(request.rootGlobalObjectId); }
                catch (ArgumentException) { return false; }
                Scene scene = root is GameObject go ? go.scene : ((Component)root).gameObject.scene;
                if (!request.acceptedScenes.Any(identity => identity.handle == scene.handle)) return false;
            }
            return true;
        }

        private static Scene FindLoadedScene(int handle)
        {
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                Scene scene = SceneManager.GetSceneAt(i);
                if (scene.handle == handle) return scene;
            }
            return default;
        }

        internal static IReadOnlyList<Scene> Resolve(AuditRequest request)
        {
            if (!IsCurrent(request)) throw new DependencyGuidIndexInvalidatedException();
            return request.acceptedScenes.Select(identity => FindLoadedScene(identity.handle)).ToArray();
        }
    }
}
