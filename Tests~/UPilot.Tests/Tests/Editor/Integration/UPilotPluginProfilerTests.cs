// SPDX-License-Identifier: MIT
using System;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Tests
{
    public sealed class UPilotPluginProfilerTests
    {
        [Test] public void ForgedFlowIdentityCannotExcludeHostWork()
        {
            Assert.Throws<InvalidOperationException>(() => UPilotEditorWorkAdmission.ObserveHostWorkForFlow("forged-run", "forged-occurrence"));
            Assert.Throws<InvalidOperationException>(() => UPilotEditorWorkAdmission.CaptureFlowOwner("forged-run", "forged-occurrence"));
            Assert.Throws<InvalidOperationException>(() => UPilotEditorWorkAdmission.CaptureFlowResourceRelease("forged-run", "forged-occurrence"));
            Assert.Throws<InvalidOperationException>(() => UPilotRuntimeDiagnosticsService.PreparePluginProfiler("forged-run", "forged-occurrence"));
        }

        [TestCase(false)] [TestCase(true)]
        public async Task OriginalWriterRemainsOwnedAcrossSuspensionAndReset(bool reset)
        {
            Assert.That(UPilotRuntimeDiagnosticsService.ObserveActiveWork(), Is.Empty);
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var total = Task.Delay(TimeSpan.FromSeconds(12));
            string directory = Path.GetFullPath(Path.Combine(Application.dataPath, "..", UPilotOutputPaths.Profiler, "PluginFixture-" + Guid.NewGuid().ToString("N")));
            string captureId = null;
            UPilotRuntimeDiagnosticsService.PluginReportBarrierForTests = async () => { started.TrySetResult(true); await release.Task; };
            try
            {
                var result = Invoke("StartProfiler", new ProfilerCaptureStartPayload { durationSec = 20, maxSamples = 32,
                    includeDefaultAiMarkers = false, outputDirectory = directory, title = "owned-report" });
                captureId = result.captureId;
                var state = typeof(UPilotRuntimeDiagnosticsService).GetField("_profiler", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
                state.GetType().GetField("pluginOwned").SetValue(state, true);
                result = Invoke("StopProfiler", captureId, "Stopped");
                await Task.WhenAny(started.Task, total);
                Assert.That(started.Task.IsCompleted, Is.True, "Real production writer must reach the gate.");
                Assert.That(release.Task.IsCompleted, Is.False);
                Assert.That(result.reportWorkerPending, Is.True); Assert.That(result.status, Is.EqualTo("Reporting"));
                Assert.That(UPilotRuntimeDiagnosticsService.ObserveActiveWork(), Does.Contain(captureId));
                if (reset) UPilotRuntimeDiagnosticsService.ResetActive();
                Assert.That(UPilotRuntimeDiagnosticsService.ObserveActiveWork(), Does.Contain(captureId), "Reset cannot establish termination of pending IO.");
                var error = Assert.Throws<TargetInvocationException>(() => Invoke("StartProfiler", new ProfilerCaptureStartPayload()));
                Assert.That(error.InnerException, Is.TypeOf<InvalidOperationException>());
                release.TrySetResult(true);
                while (UPilotRuntimeDiagnosticsService.ObserveActiveWork().Length > 0 && !total.IsCompleted) await Task.Delay(1);
                Assert.That(UPilotRuntimeDiagnosticsService.ObserveActiveWork(), Is.Empty, "Original writer must actually terminate under one fixture deadline.");
                result = Invoke("GetProfilerStatus", captureId);
                Assert.That(result.reportWorkerPending, Is.False);
                Assert.That(result.status, Is.EqualTo(reset ? "aborted" : "Stopped"));
                Assert.That(result.reportStatus, Is.EqualTo(reset ? "completedAfterAbort" : "verified"));
                Assert.That(Directory.GetFiles(directory, "*.tmp"), Is.Empty);
                Assert.That(File.Exists(result.jsonPath), Is.True);
            }
            catch (OperationCanceledException error) { Assert.Fail("Unexpected fixture cancellation: " + error.GetType().Name); }
            finally
            {
                release.TrySetResult(true);
                UPilotRuntimeDiagnosticsService.PluginReportBarrierForTests = null;
                while (captureId != null && UPilotRuntimeDiagnosticsService.ObserveActiveWork().Length > 0 && !total.IsCompleted) await Task.Delay(1);
                bool released = UPilotRuntimeDiagnosticsService.ObserveActiveWork().Length == 0;
                if (released) { UPilotRuntimeDiagnosticsService.ResetActive(); if (Directory.Exists(directory)) Directory.Delete(directory, true); }
            }
        }
        private static ProfilerCaptureResultPayload Invoke(string method, params object[] arguments) =>
            (ProfilerCaptureResultPayload)typeof(UPilotRuntimeDiagnosticsService).GetMethod(method, BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, arguments);
    }
}
