using System;
using System.Linq;
using Codingriver.AssetProbe.Editor;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace CodingRiver.UPilot.Tests.AssetProbe
{
    public sealed class AssetOperationNavigationTests
    {
        [Test] public void NavigationPrefersStableLoadedObjectAndNeverOpensAnUnloadedScene()
        {
            string folder = "Assets/__AssetOperationNavigation_" + Guid.NewGuid().ToString("N"), path = folder + "/fixture.unity";
            var original = SceneManager.GetActiveScene(); bool dirty = original.isDirty;
            var roots = original.GetRootGameObjects().Select(root => root.GetInstanceID()).OrderBy(id => id).ToArray();
            var stage = PrefabStageUtility.GetCurrentPrefabStage(); Scene owned = default;
            Assert.That(stage, Is.Null, "Do not change a user's open Prefab Stage for a navigation fixture.");
            try
            {
                AssetDatabase.CreateFolder("Assets", System.IO.Path.GetFileName(folder));
                Assert.That(AssetDatabase.CopyAsset("Packages/io.github.codingriver.upilot.tests/Tests/Fixtures/Assets/Scenes/AssetProbeEmpty.unity", path), Is.True);
                owned = EditorSceneManager.OpenScene(path, OpenSceneMode.Additive); SceneManager.SetActiveScene(owned);
                var go = new GameObject("Navigation identity"); Assert.That(EditorSceneManager.SaveScene(owned), Is.True);
                string id = GlobalObjectId.GetGlobalObjectIdSlow(go.transform).ToString();
                Assert.That(AssetOperationNavigation.ResolveTarget(id, path), Is.SameAs(go.transform));
                Assert.That(owned.isDirty, Is.False);
                Assert.That(EditorSceneManager.CloseScene(owned, true), Is.True); owned = default;
                SceneManager.SetActiveScene(original); int count = SceneManager.sceneCount;
                var asset = AssetOperationNavigation.ResolveTarget(id, path);
                Assert.That(asset, Is.TypeOf<SceneAsset>()); Assert.That(AssetDatabase.GetAssetPath(asset), Is.EqualTo(path));
                Assert.That(SceneManager.sceneCount, Is.EqualTo(count));
                Assert.That(AssetOperationNavigation.ResolveTarget("invalid-id", "Assets/missing.asset", path), Is.SameAs(asset));
                Assert.That(AssetOperationNavigation.ResolveTarget("invalid-id", "../outside", "C:/outside"), Is.Null);
                Assert.That(PrefabStageUtility.GetCurrentPrefabStage(), Is.SameAs(stage));
                Assert.That(original.isDirty, Is.EqualTo(dirty));
                CollectionAssert.AreEqual(roots, original.GetRootGameObjects().Select(root => root.GetInstanceID()).OrderBy(value => value).ToArray());
            }
            finally
            {
                if (owned.IsValid() && owned.isLoaded) EditorSceneManager.CloseScene(owned, true);
                if (original.IsValid() && original.isLoaded) SceneManager.SetActiveScene(original);
                if (AssetDatabase.IsValidFolder(folder)) AssetDatabase.DeleteAsset(folder);
            }
        }

        [Test] public void LogNavigationUsesOnlyHostCallbackAndDoesNotStartResourceWork()
        {
            var saved = AssetOperationNavigation.RevealLogFile;
            string before = JsonUtility.ToJson(AssetOperationService.Observe()); int invoked = 0;
            try
            {
                AssetOperationNavigation.RevealLogFile = () => invoked++;
                AssetOperationNavigation.OpenLogLocation(); Assert.That(invoked, Is.EqualTo(1));
                AssetOperationNavigation.RevealLogFile = null;
                Assert.Throws<InvalidOperationException>(AssetOperationNavigation.OpenLogLocation);
                Assert.That(invoked, Is.EqualTo(1));
                Assert.That(JsonUtility.ToJson(AssetOperationService.Observe()), Is.EqualTo(before));
            }
            finally { AssetOperationNavigation.RevealLogFile = saved; }
        }
    }
}
