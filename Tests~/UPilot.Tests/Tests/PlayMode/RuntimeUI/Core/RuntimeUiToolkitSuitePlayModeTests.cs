#if UNITY_EDITOR
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using CodingRiver.UPilot.Flow;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Tests
{
    public sealed partial class RuntimeUiToolkitPlayModeTests
    {
        private FlowExecutorHostBinding _suiteProbe;
        private FlowStepRun _suiteProbeLastChild;
        private readonly Dictionary<string, string> _suiteProbeOccurrences = new();
        private FlowStepRun SuiteProbeChild => _suiteProbe.State ?? _suiteProbeLastChild;
        private FlowStepRecord SuiteProbeRecord(string nodeId) =>
            _suiteProbeOccurrences.TryGetValue(nodeId, out var occurrence)
                ? SuiteProbeChild?.steps.SingleOrDefault(record => record.instanceId == occurrence) : null;
        private void StartSuiteProbe(string json, FlowStepDiscovery registry, string operationId)
        {
            _suiteProbeLastChild = null; _suiteProbeOccurrences.Clear();
            var preview = FlowExecutionService.ValidateFlowPlan(json, registry.CoreRegistry, out var plan);
            Assert.That(preview.ok, Is.True, JsonUtility.ToJson(preview));
            Assert.That(preview.executionSupported, Is.True, preview.executionRejectionCode);
            ((IFlowV2Executor)_suiteProbe.CoreExecutor).StartAccepted(new FlowAcceptedPlanCheckpoint {
                canonicalJson = plan.CanonicalJson, hashFormat = plan.HashFormat, sha256 = plan.PlanHash,
                sourceJson = plan.SourceJson, sourceMapJson = plan.SourceMapJson }, operationId);
        }
        private string _suiteProbeDirectory;
        private double _suiteProbeDeadline;
        private readonly HashSet<string> _suiteProbeReports = new HashSet<string>();

        [UnityTest]
        public IEnumerator CanceledSuspendedNativeInputCannotBecomeAnExpectedSuitePass()
            => ObserveSuspendedInputSuiteFailure(false);

        [UnityTest]
        public IEnumerator ExpiredSuspendedNativeInputPreservesItsExceptionAndCannotBecomeAnExpectedSuitePass()
            => ObserveSuspendedInputSuiteFailure(true);

        private IEnumerator ObserveSuspendedInputSuiteFailure(bool expire)
        {
            _suiteProbeDeadline = Time.realtimeSinceStartupAsDouble + 15;
            bool focusStarted = false;
            EventCallback<FocusInEvent> holdFocus = _ => { focusStarted = true; _other.Focus(); };
            _field.RegisterCallback(holdFocus);
            string code = expire ? "RUNTIME_UI_DEADLINE_EXPIRED" : "RUNTIME_UI_INPUT_CANCELED";
            var registry = new FlowStepDiscovery(new[] { new KeyValuePair<Type, FlowStepAttribute>(
                typeof(RuntimeUiInputStep), new FlowStepAttribute("upilot.runtime_ui_input")) });
            string arguments = "{\"backend\":\"uitoolkit\",\"target\":{\"instanceId\":\""
                + UPilotEntityIds.ToWireId(_owner) + "\"},\"elementName\":\"input\",\"text\":\"must-never-type\"}";
            string planJson = "{\"format\":\"upilot.flow\",\"schemaVersion\":2,\"name\":\"native input failure\",\"budget\":{\"totalMs\":600000},"
                + "\"caseDefinitions\":[{\"caseId\":\"native-input\",\"expectedErrorCodes\":[\"" + code + "\"],\"normal\":{\"kind\":\"Action\","
                + "\"nodeId\":\"input\",\"stepId\":\"upilot.runtime_ui_input\",\"arguments\":" + arguments + ",\"timeoutMs\":2000,\"pollIntervalMs\":1}}],"
                + "\"selection\":[{\"selectionId\":\"native-input/default\",\"caseId\":\"native-input\",\"inputs\":{}}]}";
            _suiteProbeDirectory = Path.Combine(Application.dataPath, "..", UPilotOutputPaths.TestWorkspaces, "RuntimeUiSuiteTests/" + Guid.NewGuid().ToString("N"));
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _suiteProbe = new FlowExecutorHostBinding(registry, Path.Combine(_suiteProbeDirectory, "active.json"), () => now,
                failureDiagnostic: message => TestContext.WriteLine(message));
            StartSuiteProbe(planJson, registry, "native-input-suite-" + Guid.NewGuid().ToString("N"));
            RuntimeUiInputJob job = null;
            try
            {
                // Observe the real accepted job and the native callback gate, including asynchronous Suite persistence.
                while ((job == null || !focusStarted) && Time.realtimeSinceStartupAsDouble < _suiteProbeDeadline)
                {
                    now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    _suiteProbe.Tick(); RememberSuiteProbeReports();
                    var run = _suiteProbe.State;
                    if (run != null)
                    {
                        var jobs = (IDictionary<string, RuntimeUiInputJob>)typeof(RuntimeUiAutomationService)
                            .GetField("InputJobs", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
                        jobs.TryGetValue(run.runId + ":" + run.steps.Single().instanceId, out job);
                    }
                    if (job == null || !focusStarted) yield return null;
                }
                Assert.That(focusStarted, Is.True, "The actual native input preparation must enter the controlled focus gate.");
                Assert.That(job, Is.Not.Null, "The production RuntimeUiInputStep must own a real pending job.");
                _jobs.Add(job);
                Assert.That(job.Terminal, Is.False);
                Assert.That(job.dispatchStarted, Is.False);
                Assert.That(_suiteProbe.SuiteState.terminal, Is.False);
                Assert.That(_field.value, Is.EqualTo("original"));
                long originalDeadline = job.deadlineUtcMs;
                // Freeze only the isolated executor clock. Native input retains its original real deadline.
                if (expire) ExpectInputFailure("The original runtime UI input deadline expired before further input.");
                else RuntimeUiAutomationService.CancelInput(job);
                while (_suiteProbe.Busy && Time.realtimeSinceStartupAsDouble < _suiteProbeDeadline)
                {
                    RuntimeUiAutomationService.TickOwnedJobs();
                    _suiteProbe.Tick(); RememberSuiteProbeReports();
                    Assert.That(job.deadlineUtcMs, Is.EqualTo(originalDeadline));
                    yield return null;
                }
                Assert.That(_suiteProbe.Busy, Is.False, "The original Suite and all owned storage/report work must finish.");
                var result = _suiteProbe.SuiteState.caseRuns.Single();
                Assert.That(result.expectedFailureMatched, Is.False);
                Assert.That(result.status, Is.EqualTo("Failed"));
                Assert.That(result.errorCode, Is.EqualTo(code));
                Assert.That(_suiteProbe.SuiteState.status, Is.EqualTo("Failed"));
                var record = SuiteProbeRecord("input");
                Assert.That(record, Is.Not.Null);
                Assert.That(record.reportedBusinessFailure, Is.False);
                Assert.That(record.error.code, Is.EqualTo(code));
                if (expire)
                {
                    Assert.That(job.failure, Is.TypeOf<RuntimeUiAutomationException>());
                    Assert.That(record.error.diagnostic, Does.Contain("RuntimeUiAutomationException"));
                }
                Assert.That(job.receipt, Is.Null);
                Assert.That(job.dispatchStarted, Is.False);
                Assert.That(_field.value, Is.EqualTo("original"));
                Assert.That(_other.value, Is.EqualTo("other-original"));
            }
            finally
            {
                _field.UnregisterCallback(holdFocus);
                if (job != null) RuntimeUiAutomationService.ReleaseInput(job);
                if (_suiteProbe.Busy) _suiteProbe.RequestSuiteCancel();
            }
        }

        private void RememberSuiteProbeReports()
        {
            if (_suiteProbe == null) return;
            var parent = (FlowSuiteCheckpointV2)_suiteProbe.CoreExecutor.GetType()
                .GetField("_acceptedV2", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(_suiteProbe.CoreExecutor);
            if (parent?.activeChild != null) {
                _suiteProbeLastChild = FlowJson.Copy(parent.activeChild.header);
                foreach (var occurrence in parent.activeChild.occurrences)
                    _suiteProbeOccurrences[occurrence.nodeId] = occurrence.occurrenceId;
            }
            var state = _suiteProbe?.SuiteState;
            if (state == null) return;
            if (!string.IsNullOrEmpty(state.reportDirectory)) _suiteProbeReports.Add(state.reportDirectory);
            foreach (var item in state.caseRuns)
                if (!string.IsNullOrEmpty(item.reportDirectory)) _suiteProbeReports.Add(item.reportDirectory);
        }

        private IEnumerator ReleaseSuiteProbe()
        {
            if (_suiteProbe == null) yield break;
            if (_suiteProbe.Busy) _suiteProbe.RequestSuiteCancel();
            while (_suiteProbe.Busy && Time.realtimeSinceStartupAsDouble < _suiteProbeDeadline)
            { RuntimeUiAutomationService.TickOwnedJobs(); _suiteProbe.Tick(); RememberSuiteProbeReports(); yield return null; }
            _suiteProbe.Dispose();
            while (_suiteProbe.StorageWorkPending && Time.realtimeSinceStartupAsDouble < _suiteProbeDeadline)
            { _suiteProbe.Tick(); yield return null; }
            bool unfinished = _suiteProbe.Busy || _suiteProbe.StorageWorkPending;
            _suiteProbe = null;
            // Never remove a directory while an owned worker can still write it.
            if (!unfinished)
            {
                foreach (string path in _suiteProbeReports) if (Directory.Exists(path)) Directory.Delete(path, true);
                if (Directory.Exists(_suiteProbeDirectory)) Directory.Delete(_suiteProbeDirectory, true);
            }
            _suiteProbeReports.Clear();
            if (unfinished) TestContext.WriteLine("Runtime UI Suite probe cleanup was unfinished at the original deadline; owned artifacts retained.");
        }
    }
}
#endif
