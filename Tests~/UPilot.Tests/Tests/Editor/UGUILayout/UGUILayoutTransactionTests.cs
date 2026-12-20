// SPDX-License-Identifier: MIT
using System;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using CodingRiver.UPilot.UGUILayout;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace CodingRiver.UPilot.Tests.UGUILayout
{
    public sealed class UGUILayoutTransactionTests
    {
        private RectTransform root, target;
        private Func<string> admission;
        private Func<Action> owner;
        private bool wasEnabled;
        [SetUp] public void SetUp()
        {
            admission = UGUILayoutRuntime.AdmissionFailure; owner = UGUILayoutRuntime.CaptureOwnerGuard; wasEnabled = UGUILayoutRuntime.Enabled;
            UGUILayoutRuntime.AdmissionFailure = () => ""; UGUILayoutRuntime.CaptureOwnerGuard = null; UGUILayoutRuntime.SetEnabled(true);
            root = new GameObject("UGUI transaction fixture", typeof(RectTransform), typeof(Canvas)).GetComponent<RectTransform>(); root.GetComponent<Canvas>().renderMode = RenderMode.WorldSpace; root.sizeDelta = new Vector2(800, 600);
            target = new GameObject("Target", typeof(RectTransform)).GetComponent<RectTransform>(); target.SetParent(root, false); target.sizeDelta = new Vector2(100, 40);
        }
        [TearDown] public void TearDown()
        {
            UGUILayoutRuntime.InvalidatePlans(); UGUILayoutRuntime.SetEnabled(wasEnabled); UGUILayoutRuntime.AdmissionFailure = admission; UGUILayoutRuntime.CaptureOwnerGuard = owner;
            if (root) Object.DestroyImmediate(root.gameObject);
        }
        private LayoutRequest Request(string operation, LayoutParameters parameters) => new LayoutRequest { operation = operation, targets = new[] { UGUILayoutIdentity.Id(target) }, parameters = parameters };
        private static LayoutApplyRequest Apply(LayoutPlanView plan) => new LayoutApplyRequest { requestId = Guid.NewGuid().ToString("D"), planId = plan.planId, token = plan.token };
        [Test] public async Task PreviewIsReadOnlyAndDuplicateApplyReturnsOriginalReceipt()
        {
            var before = target.localPosition; var plan = await UGUILayoutRuntime.PreviewAsync(Request("move", new LayoutParameters { x = 25 }));
            Assert.That(target.localPosition, Is.EqualTo(before)); var request = Apply(plan);
            var first = await UGUILayoutRuntime.ApplyAsync(request); var second = await UGUILayoutRuntime.ApplyAsync(request);
            Assert.That(first.status, Is.EqualTo("completed")); Assert.That(second.requestId, Is.EqualTo(first.requestId)); Assert.That(target.localPosition.x, Is.EqualTo(before.x + 25).Within(.01));
        }
        [Test] public async Task ParentGeometryChangeInvalidatesFrozenPlan()
        {
            var plan = await UGUILayoutRuntime.PreviewAsync(Request("move", new LayoutParameters { x = 25 })); root.sizeDelta += Vector2.one;
            LogAssert.Expect(LogType.Exception, new Regex("UGUI_PLAN_STALE"));
            try { await UGUILayoutRuntime.ApplyAsync(Apply(plan)); Assert.Fail("Stale plan unexpectedly applied"); } catch (InvalidOperationException error) { StringAssert.Contains("UGUI_PLAN_STALE", error.Message); }
            Assert.That(target.localPosition.x, Is.EqualTo(0));
        }
        [Test] public async Task FlowApplyReturnsTheOriginalStalePlanFaultWithoutPluginConsoleOutput()
        {
            var plan = await UGUILayoutRuntime.PreviewAsync(Request("move", new LayoutParameters { x = 25 }));
            root.sizeDelta += Vector2.one;
            var previousOwner = UGUILayoutRuntime.FlowOwnerGuard;
            var previousRelease = UGUILayoutRuntime.FlowResourceReleaseGuard;
            var delivered = new System.Collections.Generic.List<Exception>();
            var failures = new PackageOperationFailures((error, operation) => delivered.Add(error));
            try
            {
                UGUILayoutRuntime.FlowOwnerGuard = (_, __) => () => { };
                UGUILayoutRuntime.FlowResourceReleaseGuard = (_, __) => () => { };
                Task<LayoutResult> task;
                using (UGUILayoutRuntime.AuthorizeOwnedWork("original-run", "original-step", failures))
                    task = UGUILayoutRuntime.ApplyAsync(Apply(plan));
                try { await task; Assert.Fail("Stale plan unexpectedly applied."); }
                catch (InvalidOperationException error)
                {
                    Assert.That(delivered, Is.EqualTo(new[] { error }));
                    Assert.That(failures.Original, Is.SameAs(error));
                    Assert.That(error.StackTrace, Does.Contain(nameof(UGUILayoutRuntime.ApplyAsync)));
                    Assert.That(error.Message, Does.Contain("UGUI_PLAN_STALE"));
                }
                Assert.That(target.localPosition.x, Is.EqualTo(0));
                LogAssert.NoUnexpectedReceived();
            }
            finally
            {
                UGUILayoutRuntime.FlowOwnerGuard = previousOwner;
                UGUILayoutRuntime.FlowResourceReleaseGuard = previousRelease;
            }
        }
        [Test] public async Task FlowApplyRetainsExecuteUndoFailureAndRollbackReceipt()
        {
            string widget = "fault-" + Guid.NewGuid().ToString("N");
            var marker = new InvalidOperationException("widget factory " + widget);
            var delivered = new System.Collections.Generic.List<Exception>();
            var failures = new PackageOperationFailures((error, operation) => delivered.Add(error));
            var originalOwner = UGUILayoutRuntime.FlowOwnerGuard;
            var originalRelease = UGUILayoutRuntime.FlowResourceReleaseGuard;
            using (UGUILayoutAdapters.Register(widget, (parent, args) => throw marker, typeof(UGUILayoutTransactionProbe)))
            try
            {
                var plan = await UGUILayoutRuntime.PreviewAsync(Request("create", new LayoutParameters { widget = widget }));
                var request = Apply(plan);
                UGUILayoutRuntime.FlowOwnerGuard = (_, __) => () => { };
                UGUILayoutRuntime.FlowResourceReleaseGuard = (_, __) => () => { };
                Task<LayoutResult> work;
                using (UGUILayoutRuntime.AuthorizeOwnedWork("test-run", "undo", failures))
                    work = UGUILayoutRuntime.ApplyAsync(request);
                var result = await work;
                Assert.That(result.status, Is.EqualTo("failed"));
                Assert.That(result.rollback, Is.EqualTo("verified"));
                Assert.That(result.message, Is.EqualTo(marker.Message));
                Assert.That(failures.Failure, Is.SameAs(marker));
                Assert.That(marker.StackTrace, Does.Contain("ExecuteUndo"));
                Assert.That(delivered, Is.EqualTo(new[] { marker }));
                Assert.That(UGUILayoutRuntime.Status(request.requestId).rollback, Is.EqualTo(result.rollback));
                Assert.That(target.childCount, Is.Zero);
                LogAssert.NoUnexpectedReceived();
            }
            finally
            {
                UGUILayoutRuntime.FlowOwnerGuard = originalOwner;
                UGUILayoutRuntime.FlowResourceReleaseGuard = originalRelease;
            }
        }
        private sealed class UGUILayoutTransactionProbe : MonoBehaviour { }

        [Test] public async Task ExplicitResizeCanPreserveVisualMinimum()
        {
            target.pivot = new Vector2(.2f, .8f); var before = UGUILayoutGeometry.Bounds(target, root);
            var plan = await UGUILayoutRuntime.PreviewAsync(Request("resize", new LayoutParameters { mode = "explicit", axis = "both", width = 210, height = 90, resizeAnchor = "min" }));
            Assert.That((await UGUILayoutRuntime.ApplyAsync(Apply(plan))).status, Is.EqualTo("completed"));
            var after = UGUILayoutGeometry.Bounds(target, root); Assert.That(after.xMin, Is.EqualTo(before.xMin).Within(.01)); Assert.That(after.yMin, Is.EqualTo(before.yMin).Within(.01));
        }
        [Test] public async Task UndoRevertsOnlyTheAppliedLayoutChange()
        {
            var plan = await UGUILayoutRuntime.PreviewAsync(Request("move", new LayoutParameters { x = 17 })); await UGUILayoutRuntime.ApplyAsync(Apply(plan));
            Undo.PerformUndo(); Assert.That(target.localPosition.x, Is.EqualTo(0).Within(.01)); Assert.That(target, Is.Not.Null); Assert.That(root, Is.Not.Null);
        }
        [Test] public async Task SevenWidgetFactoryCreatesConnectedUndoObjects()
        {
            foreach (string widget in new[] { "empty", "image", "rawImage", "button", "text", "hScroll", "vScroll" })
            {
                var plan = await UGUILayoutRuntime.PreviewAsync(Request("create", new LayoutParameters { widget = widget, includeScrollbars = true }));
                var result = await UGUILayoutRuntime.ApplyAsync(Apply(plan)); Assert.That(result.status, Is.EqualTo("completed"), widget); Assert.That(result.objects.Length, Is.EqualTo(1));
                Assert.That(UGUILayoutIdentity.Rect(result.objects[0]).parent, Is.EqualTo(target));
            }
        }
        [Test] public async Task ComponentEditCreatesOrReusesImageAndUndoRestoresOwnershipAndValues()
        {
            var parameters = new LayoutParameters { component = "image", color = Color.red, raycastTarget = false };
            var create = await UGUILayoutRuntime.PreviewAsync(Request("component", parameters));
            Assert.That((await UGUILayoutRuntime.ApplyAsync(Apply(create))).status, Is.EqualTo("completed"));
            var created = target.GetComponent<Image>();
            Assert.That(created, Is.Not.Null); Assert.That(created.color, Is.EqualTo(Color.red)); Assert.That(created.raycastTarget, Is.False);
            Undo.PerformUndo(); Assert.That(!target.GetComponent<Image>(), Is.True, "Undo must remove the component created by this operation.");

            var existing = target.gameObject.AddComponent<Image>(); existing.color = Color.blue; existing.raycastTarget = true;
            var reuse = await UGUILayoutRuntime.PreviewAsync(Request("component", parameters));
            Assert.That((await UGUILayoutRuntime.ApplyAsync(Apply(reuse))).status, Is.EqualTo("completed"));
            Assert.That(target.GetComponents<Image>().Length, Is.EqualTo(1)); Assert.That(target.GetComponent<Image>(), Is.SameAs(existing));
            Assert.That(existing.color, Is.EqualTo(Color.red)); Assert.That(existing.raycastTarget, Is.False);
            Undo.PerformUndo();
            Assert.That(target.GetComponent<Image>(), Is.SameAs(existing)); Assert.That(existing.color, Is.EqualTo(Color.blue)); Assert.That(existing.raycastTarget, Is.True);
        }
        [Test] public void DefaultPersistencePolicyRespectsNativeStage()
        { Assert.That(new LayoutParameters().persistencePolicy, Is.EqualTo("respectStage")); }
        [Test] public async Task NonFiniteLayoutAndCaptureParametersAreRejectedBeforeEffects()
        {
            foreach (var p in new[] { new LayoutParameters { spacing = float.NaN }, new LayoutParameters { color = new Color(1, float.PositiveInfinity, 1) }, new LayoutParameters { rotation = float.NegativeInfinity } })
            {
                try { await UGUILayoutRuntime.PreviewAsync(Request("active", p)); Assert.Fail("Non-finite parameter was accepted."); }
                catch (ArgumentException error) { StringAssert.Contains("NONFINITE", error.Message); }
                Assert.Throws<ArgumentException>(() => UGUILayoutRuntime.StartCapture(new LayoutRequest { requestId = Guid.NewGuid().ToString("D"), targets = new[] { UGUILayoutIdentity.Id(root) }, parameters = p }));
            }
            Assert.That(UGUILayoutRuntime.Busy, Is.False);
        }
    }
}
