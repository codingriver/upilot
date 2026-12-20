using System;
using System.Collections;
using Codingriver.AssetProbe.Editor;
using CodingRiver.UPilot.AssetProbe;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using UnityEngine.UI;

namespace CodingRiver.UPilot.Tests.AssetProbe
{
    public sealed class SelectableSpriteReplaceTests
    {
        private string folder, prefabPath, componentId, lastTask;
        private Sprite source, target;
        private Scene original, fixture;
        private bool dirty, enabled, stateCaptured;
        private Func<string> admission;
        private double deadline;

        [SetUp] public void SetUp()
        {
            Assert.That(AuditPluginRuntime.Observe().hasActiveWork, Is.False);
            deadline = EditorApplication.timeSinceStartup + 30;
            original = SceneManager.GetActiveScene(); dirty = original.isDirty;
            enabled = AuditPluginRuntime.Observe().enabled; admission = AuditPluginRuntime.AdmissionFailure;
            stateCaptured = true;
            AuditPluginRuntime.AdmissionFailure = null; AuditPluginRuntime.SetEnabled(true);
            folder = "Assets/__SelectableSpriteTests_" + Guid.NewGuid().ToString("N"); AssetDatabase.CreateFolder("Assets", folder.Substring(7));
            string scenePath = folder + "/fixture.unity";
            Assert.That(AssetDatabase.CopyAsset("Packages/io.github.codingriver.upilot.tests/Tests/Fixtures/Assets/Scenes/AssetProbeEmpty.unity", scenePath), Is.True);
            fixture = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Additive); SceneManager.SetActiveScene(fixture);
            source = SpriteAsset("source"); target = SpriteAsset("target");
            var root = new GameObject("button", typeof(RectTransform), typeof(Image), typeof(Button));
            root.GetComponent<Image>().sprite = source;
            var button = root.GetComponent<Button>(); button.transition = Selectable.Transition.SpriteSwap;
            button.spriteState = new SpriteState { highlightedSprite = source, pressedSprite = source, selectedSprite = target, disabledSprite = source };
            prefabPath = folder + "/button.prefab"; var saved = PrefabUtility.SaveAsPrefabAsset(root, prefabPath);
            componentId = AssetOperationAssets.PrefabObjectId(saved.GetComponent<Button>(), prefabPath);
            UnityEngine.Object.DestroyImmediate(root);
        }

        [UnityTearDown] public IEnumerator TearDown()
        {
            if (!stateCaptured) yield break;
            if (!string.IsNullOrEmpty(lastTask)) AssetOperationService.Interrupt(lastTask, "test_cleanup");
            while (AssetOperationService.Observe().hasActiveWork && EditorApplication.timeSinceStartup < deadline) yield return null;
            bool released = !AssetOperationService.Observe().hasActiveWork;
            AuditPluginRuntime.AdmissionFailure = admission; AuditPluginRuntime.SetEnabled(enabled);
            stateCaptured = false;
            if (original.IsValid() && original.isLoaded) SceneManager.SetActiveScene(original);
            if (released && fixture.IsValid()) EditorSceneManager.CloseScene(fixture, true);
            if (released && !string.IsNullOrEmpty(folder)) Assert.That(AssetDatabase.DeleteAsset(folder), Is.True);
            Assert.That(released, Is.True, "Owned resources not released; fixture retained.");
            if (original.IsValid()) Assert.That(original.isDirty, Is.EqualTo(dirty));
        }

        [UnityTest] public IEnumerator ReplacesOnlyRequestedSpriteStateAndPreservesImageAndTransition()
        {
            var preview = AssetOperationService.Preview(new AssetOperationRequest { requestId = Guid.NewGuid().ToString("N"), operationId = "selectable_sprite_replace",
                parametersJson = JsonUtility.ToJson(new SelectableSpriteReplaceParameters {
                    targets = new[] { new SelectableSpriteReplaceTarget { assetPath = prefabPath, objectId = componentId, states = new[] { "highlightedSprite" } } },
                    mappings = new[] { new AssetReferenceMapping { source = AssetOperationAssets.Reference(source), target = AssetOperationAssets.Reference(target) } } }) });
            lastTask = preview.operationTaskId; yield return Wait(); preview = AssetOperationService.Status(lastTask);
            Assert.That(preview.status, Is.EqualTo("completed"), preview.error);
            Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath).GetComponent<Button>().spriteState.highlightedSprite, Is.EqualTo(source));
            var apply = AssetOperationService.Apply(new AssetOperationApplyRequest { requestId = Guid.NewGuid().ToString("N"), planId = preview.planId, token = preview.token });
            lastTask = apply.operationTaskId; yield return Wait(); var result = AssetOperationService.Status(lastTask);
            Assert.That(result.status, Is.EqualTo("completed"), result.error);
            var root = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath); var button = root.GetComponent<Button>();
            Assert.That(button.spriteState.highlightedSprite, Is.EqualTo(target)); Assert.That(button.spriteState.pressedSprite, Is.EqualTo(source));
            Assert.That(button.spriteState.disabledSprite, Is.EqualTo(source)); Assert.That(button.spriteState.selectedSprite, Is.EqualTo(target));
            Assert.That(button.transition, Is.EqualTo(Selectable.Transition.SpriteSwap)); Assert.That(root.GetComponent<Image>().sprite, Is.EqualTo(source));
        }

        private Sprite SpriteAsset(string name)
        {
            var texture = new Texture2D(4, 4) { name = name }; string path = folder + "/" + name + ".asset"; AssetDatabase.CreateAsset(texture, path);
            var sprite = Sprite.Create(texture, new Rect(0, 0, 4, 4), new Vector2(.5f, .5f)); sprite.name = name;
            AssetDatabase.AddObjectToAsset(sprite, path); AssetDatabase.SaveAssetIfDirty(texture); return sprite;
        }
        private IEnumerator Wait()
        {
            while (!AssetOperationService.Status(lastTask).terminal && EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(AssetOperationService.Status(lastTask).terminal, Is.True, "Original test deadline exceeded.");
        }
    }
}
