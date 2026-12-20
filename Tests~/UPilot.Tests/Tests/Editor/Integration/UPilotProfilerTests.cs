// SPDX-License-Identifier: MIT
using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;
using CodingRiver.UPilot.Flow;
using NUnit.Framework;
using Unity.Profiling;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests
{
    public sealed class UPilotProfilerTests
    {
        [TestCase("Execute")]
        [TestCase("Poll")]
        [TestCase("Cleanup")]
        [TestCase("Restore")]
        [TestCase("Cancel")]
        [TestCase("CommittedPhase")]
        [TestCase("ObservedPhaseEffect")]
        [TestCase("PlanNextPhase")]
        [TestCase("Validate")]
        [TestCase("GetError")]
        [TestCase("unregistered-purpose")]
        public void ProfiledCallbackPreservesGuardAndReleasesAfterException(string purpose)
        {
            var original = new InvalidOperationException("profile-fixture-business-failure");
            Exception observed = null;
            int interruptions = 0;
            FlowExecutionService.CallbackScope scope = null;
            try
            {
                using (scope = FlowExecutionService.EnterCoreCallback(null, false, () => interruptions++, purpose))
                {
                    Assert.That(scope.TryInterruptForCompilation(), Is.True);
                    Assert.That(interruptions, Is.EqualTo(1));
                    Exception guard = null;
                    try { using (FlowExecutionService.EnterCoreCallback(null, false)) { } }
                    catch (InvalidOperationException error) { guard = error; }
                    Assert.That(guard?.Message, Is.EqualTo("STEP_CALLBACK_REENTRANT"));
                    throw original;
                }
            }
            catch (InvalidOperationException error) { observed = error; }
            Assert.That(observed, Is.SameAs(original));
            // Repeated disposal cannot close a subsequently admitted scope.
            using (var next = FlowExecutionService.EnterCoreCallback(null, false, () => interruptions++))
            {
                scope.Dispose();
                Assert.That(next.TryInterruptForCompilation(), Is.True);
                Assert.That(interruptions, Is.EqualTo(2));
            }
        }

        [UnityTest]
        public IEnumerator CallbackMarkerProducesNativeProfilerSamples()
        {
            using (FlowExecutionService.EnterCoreCallback(null, false, profilePurpose: "Execute")) { }
            using var recorder = ProfilerRecorder.StartNew(ProfilerCategory.Scripts, "UPilot.Flow.Step.Execute", 64,
                ProfilerRecorderOptions.StartImmediately | ProfilerRecorderOptions.WrapAroundWhenCapacityReached
                | ProfilerRecorderOptions.SumAllSamplesInFrame | ProfilerRecorderOptions.CollectOnlyOnCurrentThread);
            Assert.That(recorder.Valid, Is.True);
            for (int i = 0; i < 4; i++)
                using (FlowExecutionService.EnterCoreCallback(null, false, profilePurpose: "Execute")) { }
            // Native profiler samples are committed at a frame boundary.
            yield return null;
            Assert.That(recorder.ToArray().Any(sample => sample.Count >= 4 && sample.Value > 0), Is.True,
                "The production callback scope must emit completed native CPU samples.");
        }

        [UnityTest]
        public IEnumerator CaptureRecordsCallbacksAfterInitialEmptyFrames()
        {
            Assert.That(UPilotRuntimeDiagnosticsService.ObserveActiveWork(), Is.Empty,
                "The fixture must never replace another owner's active capture.");
            const string markerName = "UPilot.Flow.Step.Execute";
            using (FlowExecutionService.EnterCoreCallback(null, false, profilePurpose: "Execute")) { }
            string relativeDirectory = UPilotOutputPaths.TestWorkspaces + "/ProfilerTests/" + Guid.NewGuid().ToString("N");
            string directory = Path.GetFullPath(Path.Combine(Application.dataPath, "..", relativeDirectory));
            string captureId = null;
            double deadline = EditorApplication.timeSinceStartup + 10;
            try
            {
                var capture = InvokeProfiler("StartProfiler", new ProfilerCaptureStartPayload {
                    durationSec = 20, maxSamples = 128, maxMarkers = 1,
                    markerNames = new[] { markerName }, includeDefaultAiMarkers = false,
                    outputDirectory = relativeDirectory, title = "late-callback",
                });
                captureId = capture.captureId;
                Assert.That(capture.selectedMarkers, Is.EquivalentTo(new[] { markerName }));
                // Fill the recorder with empty frames before any measured business callback.
                while (capture.sampleCount < 3 && EditorApplication.timeSinceStartup < deadline)
                {
                    yield return null;
                    capture = InvokeProfiler("GetProfilerStatus", captureId);
                }
                Assert.That(capture.sampleCount, Is.GreaterThanOrEqualTo(3));
                int emptySamples = capture.sampleCount;
                while (capture.sampleCount < emptySamples + 3 && EditorApplication.timeSinceStartup < deadline)
                {
                    for (int i = 0; i < 4; i++)
                        using (FlowExecutionService.EnterCoreCallback(null, false, profilePurpose: "Execute")) { }
                    yield return null;
                    capture = InvokeProfiler("GetProfilerStatus", captureId);
                }
                Assert.That(capture.sampleCount, Is.GreaterThanOrEqualTo(emptySamples + 3));
                var stopped = InvokeProfiler("StopProfiler", captureId, "Stopped");
                var summary = stopped.topMarkers.Single(marker => marker.name == markerName);
                Assert.That(summary.unit, Is.EqualTo("ms"), "The unit must describe the converted public time value.");
                Assert.That(summary.max,
                    Is.GreaterThan(0), "Capture must observe callbacks after its initial empty native frames.");
            }
            finally
            {
                if (captureId != null) InvokeProfiler("StopProfiler", captureId, "Stopped");
                if (Directory.Exists(directory)) Directory.Delete(directory, true);
            }
        }

        private static ProfilerCaptureResultPayload InvokeProfiler(string method, params object[] arguments) =>
            (ProfilerCaptureResultPayload)typeof(UPilotRuntimeDiagnosticsService)
                .GetMethod(method, BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, arguments);
    }
}
