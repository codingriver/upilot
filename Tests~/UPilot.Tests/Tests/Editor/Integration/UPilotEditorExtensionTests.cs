// SPDX-License-Identifier: MIT
using System;
using System.Text.RegularExpressions;
using CodingRiver.UPilot.Flow;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests
{
    public sealed class UPilotEditorExtensionTests
    {
        private sealed class Extension : IUPilotEditorExtension
        {
            public string Id { get; } = "extension-fixture-" + Guid.NewGuid().ToString("N");
            internal bool Active, Resources, Cleanup, ThrowObservation, ThrowApply;
            internal int Applied, Shutdowns;
            internal bool Enabled;
            public void SetEnabled(bool enabled)
            {
                Applied++;
                if (ThrowApply) throw new InvalidOperationException("fixture apply failure " + Id);
                Enabled = enabled;
            }
            public EditorExtensionSnapshot Observe()
            {
                if (ThrowObservation) throw new InvalidOperationException("fixture observation failure " + Id);
                return new EditorExtensionSnapshot(Id, true, true, Enabled, Active, Resources, Cleanup, "fixture-owner", "fixture");
            }
            public void Open() { }
            public void Shutdown() { Shutdowns++; Enabled = false; }
        }

        [Test]
        public void DuplicateRegistrationCannotReplaceTheOriginalOwner()
        {
            var extension = new Extension();
            using var lease = UPilotEditorExtensions.Register(extension);
            Assert.That(extension.Applied, Is.EqualTo(1));
            Assert.That(extension.Enabled, Is.False, "Unconfigured extensions default off without starting work.");
            Assert.Throws<InvalidOperationException>(() => UPilotEditorExtensions.Register(extension));
            Assert.That(extension.Applied, Is.EqualTo(1));
            Assert.That(UPilotEditorExtensions.Observe(extension.Id).OwnerId, Is.EqualTo("fixture-owner"));
        }

        [TestCase(true, false, false)]
        [TestCase(false, true, false)]
        [TestCase(false, false, true)]
        public void DisabledExtensionRetainsItsOriginalResourceObserverUntilRelease(bool active, bool resources, bool cleanup)
        {
            var extension = new Extension { Active = active, Resources = resources, Cleanup = cleanup };
            var lease = UPilotEditorExtensions.Register(extension);
            try
            {
                lease.Dispose();
                var retained = UPilotEditorExtensions.Observe(extension.Id);
                Assert.That(retained.Enabled, Is.False);
                Assert.That(retained.Available && retained.BlocksNewWork, Is.True);
                Assert.That(retained.OwnerId, Is.EqualTo("fixture-owner"));
                Assert.That(UPilotEditorExtensions.TryGetBlockingWork(out _), Is.True);
                // Test preflight must refuse before any TestRunnerApi reflection or native effects.
                Assert.That(Assert.Throws<InvalidOperationException>(() =>
                    UPilotTestService.RequireNativeRunnerAdmission(typeof(Extension))).Message,
                    Does.Contain("EDITOR_EXTENSION_BUSY"));
            }
            finally
            {
                extension.Active = extension.Resources = extension.Cleanup = false;
                lease.Dispose();
            }
            Assert.That(UPilotEditorExtensions.Observe(extension.Id).Available, Is.False);
        }

        [Test]
        public void ObservationFailureIsUnknownWithoutChangingTheFeatureOrHidingOtherFeatures()
        {
            var broken = new Extension();
            var healthy = new Extension();
            using var first = UPilotEditorExtensions.Register(broken);
            using var second = UPilotEditorExtensions.Register(healthy);
            broken.ThrowObservation = true;
            try
            {
                LogAssert.Expect(LogType.Error, new Regex("观察内置插件失败：" + Regex.Escape(broken.Id)));
                var observed = UPilotEditorExtensions.Observe(broken.Id);
                Assert.That(observed.Known, Is.False);
                Assert.That(observed.BlocksNewWork, Is.True);
                Assert.That(broken.Applied, Is.EqualTo(1), "Observation cannot reapply settings or retry work.");
                Assert.That(UPilotEditorExtensions.Observe(healthy.Id).Known, Is.True);
            }
            finally { broken.ThrowObservation = false; }
        }

        [Test]
        public void FailedSettingApplicationCannotBeReportedAsIdleAndDoesNotStopOtherRegistrations()
        {
            var broken = new Extension { ThrowApply = true };
            LogAssert.Expect(LogType.Error, new Regex("应用内置插件已保存设置失败：" + Regex.Escape(broken.Id)));
            var lease = UPilotEditorExtensions.Register(broken);
            try
            {
                Assert.That(UPilotEditorExtensions.Observe(broken.Id).Known, Is.False);
                var healthy = new Extension();
                using var other = UPilotEditorExtensions.Register(healthy);
                Assert.That(healthy.Applied, Is.EqualTo(1));
            }
            finally
            {
                broken.ThrowApply = false;
                UPilotEditorExtensions.ApplySavedPreferences(UPilotUserPreferences.Current);
                lease.Dispose();
            }
        }

        [TestCase("flow")]
        [TestCase("test")]
        [TestCase("build")]
        [TestCase("native-test")]
        [TestCase("unity-build")]
        [TestCase("update")]
        [TestCase("upm")]
        [TestCase("unknown")]
        [TestCase("test-unknown")]
        [TestCase("build-unknown")]
        [TestCase("native-unknown")]
        public void HostAdmissionReadsEachExistingOwnerAndTreatsUnknownAsOccupied(string occupied)
        {
            var flow = new FlowActivitySnapshot(occupied != "unknown", occupied == "flow", null);
            var result = UPilotBridgeBusinessHost.AssessExtensionHostWork(flow,
                occupied == "test-unknown" ? null : occupied == "test" ? new[] { "original-test" } : Array.Empty<string>(),
                occupied == "build-unknown" ? null : occupied == "build" ? new[] { "original-build" } : Array.Empty<string>(),
                occupied == "native-unknown" ? "unknown" : occupied == "native-test" ? "active" : "inactive",
                occupied == "unity-build", occupied == "update", occupied == "upm");
            Assert.That(result.Busy, Is.True);
            Assert.That(result.Known, Is.EqualTo(!occupied.EndsWith("unknown", StringComparison.Ordinal)));
            var idle = UPilotBridgeBusinessHost.AssessExtensionHostWork(new FlowActivitySnapshot(true, false, null),
                Array.Empty<string>(), Array.Empty<string>(), "inactive", false, false, false);
            Assert.That(idle.Known && !idle.Busy, Is.True);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void FlowCannotAdmitNewWorkWhenAnExtensionOwnsResourcesEvenUsingTheExistingExecutor(bool ownsExecutor)
        {
            var observation = new FlowExecutionService.AdmissionObservation {
                currentMode = "edit", extensionBlockReason = "editor-extension:fixture:original-owner",
                context = new EditorContextPayload { connected = true, authoritative = true, playModeState = "edit",
                    uStatusSnapshot = new UStatusSnapshot { status = UStatus.EditModeIdle } },
                executor = new FlowExecutionService.CurrentSnapshot { initialized = true, busy = false }
            };
            var result = FlowExecutionService.CheckAdmission(new FlowStepPlan { steps = Array.Empty<FlowStepItem>() }, observation, ownsExecutor);
            Assert.That(result.ok, Is.False);
            Assert.That(result.code, Is.EqualTo("STEP_EDITOR_EXTENSION_BUSY"));
            Assert.That(result.message, Is.EqualTo(observation.extensionBlockReason));
            Assert.That(observation.executor.busy, Is.False);
        }
    }
}
