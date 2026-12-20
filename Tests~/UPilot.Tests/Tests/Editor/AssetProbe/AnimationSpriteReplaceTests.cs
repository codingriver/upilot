using System;
using System.Collections;
using System.Linq;
using Codingriver.AssetProbe.Editor;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests.AssetProbe
{
    public sealed class AnimationSpriteReplaceTests
    {
        private string folder, clipPath, lastTask;
        private Sprite a, b, c;
        private Func<string> admission;
        private Action<string, Exception> logger;
        private bool enabled;
        private double deadline;
        private static EditorCurveBinding Binding(string path) => EditorCurveBinding.PPtrCurve(path, typeof(SpriteRenderer), "m_Sprite");

        [SetUp] public void SetUp()
        {
            Assert.That(AuditPluginRuntime.Observe().hasActiveWork, Is.False);
            deadline = EditorApplication.timeSinceStartup + 30;
            enabled = AuditPluginRuntime.Observe().enabled; admission = AuditPluginRuntime.AdmissionFailure;
            logger = SpriteReplaceService.FailureLogger; SpriteReplaceService.FailureLogger = null;
            AuditPluginRuntime.AdmissionFailure = null; AuditPluginRuntime.SetEnabled(true);
            folder = "Assets/__AnimationSpriteTests_" + Guid.NewGuid().ToString("N"); AssetDatabase.CreateFolder("Assets", folder.Substring(7));
            a = SpriteAsset("a"); b = SpriteAsset("b"); c = SpriteAsset("c");
            var clip = new AnimationClip(); clipPath = folder + "/sample.anim"; AssetDatabase.CreateAsset(clip, clipPath);
            AnimationUtility.SetObjectReferenceCurve(clip, Binding("Selected"), new[] {
                new ObjectReferenceKeyframe { time = 0.25f, value = a }, new ObjectReferenceKeyframe { time = 1.5f, value = b } });
            AnimationUtility.SetObjectReferenceCurve(clip, Binding("Untouched"), new[] { new ObjectReferenceKeyframe { time = 0.75f, value = a } });
            AssetDatabase.SaveAssetIfDirty(clip);
        }

        [UnityTearDown] public IEnumerator TearDown()
        {
            if (!string.IsNullOrEmpty(lastTask)) AssetOperationService.Interrupt(lastTask, "test_cleanup");
            while (AssetOperationService.Observe().hasActiveWork && EditorApplication.timeSinceStartup < deadline) yield return null;
            bool released = !AssetOperationService.Observe().hasActiveWork;
            AuditPluginRuntime.AdmissionFailure = admission; AuditPluginRuntime.SetEnabled(enabled);
            SpriteReplaceService.FailureLogger = logger;
            if (released && !string.IsNullOrEmpty(folder)) Assert.That(AssetDatabase.DeleteAsset(folder), Is.True);
            Assert.That(released, Is.True, "Operation resources remain owned; fixture assets retained.");
        }

        [UnityTest] public IEnumerator MultipleMappingsUseOriginalValuesAndPreserveTimeAndOtherCurves()
        {
            var request = Request();
            var preview = AssetOperationService.Preview(request); lastTask = preview.operationTaskId; yield return Wait(lastTask);
            preview = AssetOperationService.Status(lastTask); Assert.That(preview.status, Is.EqualTo("completed"), preview.error);
            var unchanged = AnimationUtility.GetObjectReferenceCurve(AssetDatabase.LoadAssetAtPath<AnimationClip>(clipPath), Binding("Selected"));
            Assert.That(unchanged.Select(key => key.value), Is.EqualTo(new UnityEngine.Object[] { a, b }));
            var applied = AssetOperationService.Apply(new AssetOperationApplyRequest { requestId = Guid.NewGuid().ToString("N"), planId = preview.planId, token = preview.token });
            lastTask = applied.operationTaskId; yield return Wait(lastTask);
            var result = AssetOperationService.Status(lastTask); Assert.That(result.status, Is.EqualTo("completed"), result.error);
            Assert.That(result.savedCount, Is.EqualTo(1)); Assert.That(result.verifiedCount, Is.EqualTo(1));
            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(clipPath);
            var changed = AnimationUtility.GetObjectReferenceCurve(clip, Binding("Selected"));
            Assert.That(changed.Select(key => key.time), Is.EqualTo(new[] { 0.25f, 1.5f }));
            Assert.That(changed.Select(key => AssetOperationAssets.ReferenceKey(key.value)), Is.EqualTo(new[] { AssetOperationAssets.ReferenceKey(b), AssetOperationAssets.ReferenceKey(c) }));
            Assert.That(AnimationUtility.GetObjectReferenceCurve(clip, Binding("Untouched"))[0].value, Is.EqualTo(a));
        }

        [UnityTest] public IEnumerator DirtyClipIsRefusedWithoutSaving()
        {
            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(clipPath); clip.frameRate = 48; EditorUtility.SetDirty(clip);
            LogAssert.Expect(LogType.Exception, new System.Text.RegularExpressions.Regex("dirty_document"));
            var preview = AssetOperationService.Preview(Request()); lastTask = preview.operationTaskId; yield return Wait(lastTask);
            var result = AssetOperationService.Status(lastTask);
            Assert.That(result.status, Is.EqualTo("failed")); Assert.That(result.savedCount, Is.Zero); Assert.That(result.token, Is.Null.Or.Empty);
            Assert.That(EditorUtility.IsDirty(clip), Is.True);
        }

        private AssetOperationRequest Request() => new AssetOperationRequest { requestId = Guid.NewGuid().ToString("N"), operationId = "animation_sprite_replace",
            parametersJson = JsonUtility.ToJson(new AnimationSpriteReplaceParameters {
                curves = new[] { new AnimationSpriteCurveTarget { assetPath = clipPath, path = "Selected", typeName = typeof(SpriteRenderer).FullName, propertyName = "m_Sprite" } },
                mappings = new[] { new AssetReferenceMapping { source = AssetOperationAssets.Reference(a), target = AssetOperationAssets.Reference(b) },
                    new AssetReferenceMapping { source = AssetOperationAssets.Reference(b), target = AssetOperationAssets.Reference(c) } } }) };

        private Sprite SpriteAsset(string name)
        {
            var texture = new Texture2D(4, 4) { name = name };
            string path = folder + "/" + name + ".asset"; AssetDatabase.CreateAsset(texture, path);
            var sprite = Sprite.Create(texture, new Rect(0, 0, 4, 4), new Vector2(.5f, .5f)); sprite.name = name;
            AssetDatabase.AddObjectToAsset(sprite, path); AssetDatabase.SaveAssetIfDirty(texture); return sprite;
        }
        private IEnumerator Wait(string id)
        {
            while (!AssetOperationService.Status(id).terminal && EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(AssetOperationService.Status(id).terminal, Is.True, "Original test deadline exceeded.");
        }
    }
}
