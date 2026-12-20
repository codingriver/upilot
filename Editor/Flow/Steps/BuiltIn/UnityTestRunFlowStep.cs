using System;
using CodingRiver.UPilot.Flow;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    [FlowStep("upilot.unity_test_run", Subtitle = "运行 Unity 原生测试", Description = "执行一次官方 Unity Test Framework 的 EditMode 测试选择，并观察测试结果与经过验证的清理结果。",
        ArgumentsExample = "{\"testMode\":\"EditMode\",\"testNames\":[\"Project.Tests.Example\"]}", TimeoutSeconds = 600)]
    public sealed class UnityTestRunFlowStep : FlowPhasedStepBase, IFlowPhaseContinuationStep, IFlowStepMetadataProvider
    {
        [Serializable] private sealed class State { public string resourceId; }
        [Serializable] private sealed class ResultIntent { public string resourceId, factsJson; }
        private string _resourceId;
        private bool _resultRequested;
        public FlowStepMetadata DescribeMetadata() => new() {
            allowedModes = new[] { "edit" }, requirements = new[] { "authoritativeEditor", "writeAccess" },
            resourceClaims = new[] { "unityTestRunner" }, recoverySupport = "unsupported", completionKind = "observedResult",
            argumentSchema = "{\"type\":\"object\",\"properties\":{\"testMode\":{\"type\":\"string\",\"enum\":[\"EditMode\"]},\"testNames\":{\"type\":\"array\",\"items\":{\"type\":\"string\"}},\"fixtures\":{\"type\":\"array\",\"items\":{\"type\":\"string\"}},\"assemblies\":{\"type\":\"array\",\"items\":{\"type\":\"string\"}},\"categories\":{\"type\":\"array\",\"items\":{\"type\":\"string\"}},\"matchMode\":{\"type\":\"string\",\"enum\":[\"union\",\"intersection\"]},\"requireAllSelectorsMatch\":{\"type\":\"boolean\"},\"expectedSelectionDomain\":{\"type\":\"string\"},\"expectedSelectionSnapshotId\":{\"type\":\"string\"},\"dirtyScenePolicy\":{\"type\":\"string\",\"enum\":[\"block\"]}},\"additionalProperties\":false}",
            outputSchema = "{\"type\":\"object\",\"properties\":{\"result\":{\"type\":\"object\"}},\"additionalProperties\":false}",
        };
        public override string Validate(string runId, string instanceId, string contextJson, string arguments)
        {
            try { FlowStepServices.Current.ValidateUnityTestRequest(arguments); return ValidationOk(); }
            catch (NotSupportedException error)
            { return ValidationError("FLOW_UTF_PLAYMODE_RELOAD_UNSUPPORTED", error.Message); }
            catch (Exception error) when (error is FormatException || error is ArgumentException)
            { return ValidationError("FLOW_UTF_ARGUMENTS_INVALID", error.Message); }
        }
        public override void Execute(string runId, string instanceId, string contextJson, string arguments)
        {
            if (!AcceptedExecution) throw new InvalidOperationException("FLOW_UTF_ACCEPTED_EXECUTOR_REQUIRED");
            FlowStepServices.Current.ValidateUnityTestRequest(arguments);
            _resourceId = ProposeResource(runId, instanceId, FlowNativeResourceKind.UnityTestRun, "official", arguments).ResourceId;
            var state = new State { resourceId = _resourceId };
            SaveCheckpoint(runId, instanceId, JsonUtility.ToJson(state));
            ProposePhase(runId, instanceId, "await", "unityTest.await", JsonUtility.ToJson(state));
        }
        public override void ExecuteCommittedPhase(FlowCommittedPhase phase)
        {
            if (phase.Operation == "unityTest.await")
            {
                RequirePhase(phase, "unityTest.await");
                var state = JsonUtility.FromJson<State>(phase.PayloadJson);
                if (state?.resourceId != _resourceId) throw new InvalidOperationException("FLOW_UTF_ORIGINAL_RESOURCE_MISMATCH");
                return;
            }
            RequirePhase(phase, "unityTest.result");
            var intent = JsonUtility.FromJson<ResultIntent>(phase.PayloadJson);
            var observed = ObserveResource(phase.RunId, phase.InstanceId, _resourceId);
            if (intent?.resourceId != _resourceId || observed == null || !observed.Terminal || !observed.Verified
                || !string.IsNullOrEmpty(observed.ErrorCode) || observed.FactsJson != intent.factsJson)
                throw new InvalidOperationException("FLOW_UTF_ACCEPTED_RESULT_CHANGED");
            var facts = FlowStepJsonCodec.ParseObject(observed.FactsJson);
            var sourceJson = FlowCapabilityJson.String(facts, "testSourceJson", required: true);
            var result = JsonUtility.FromJson<TestRunResultPayload>(sourceJson);
            string officialGuid = FlowCapabilityJson.String(facts, "testOfficialGuid");
            if (result == null || !result.resultAuthoritative || !result.terminal || !result.cleanupResourcesReleased
                || result.flowOwner?.resourceId != _resourceId || result.runGuid != (officialGuid.Length == 0 ? result.runAdmissionId : officialGuid))
                throw new InvalidOperationException("FLOW_UTF_AUTHORITATIVE_RESULT_REQUIRED");
            PublishOutput(phase.RunId, phase.InstanceId, "result", sourceJson);
            if (result.noTests || result.outcomeStatus == "no_tests") Fail("FLOW_UTF_NO_TESTS", "The official selection ran no tests.", sourceJson);
            else if (result.outcomeStatus == "completed" && result.total > 0 && result.failed == 0) Succeed(result.skipped > 0);
            else Fail(result.outcomeStatus == "aborted" ? "FLOW_UTF_ABORTED" : "FLOW_UTF_TESTS_FAILED",
                "The official Unity test run did not complete successfully.", sourceJson);
        }
        public void PlanNextPhase(FlowPhaseContinuation continuation)
        {
            if (_resultRequested || !IsRunning || string.IsNullOrEmpty(_resourceId)) return;
            var previous = continuation.PreviousPhase;
            if (previous?.Operation != "unityTest.await") throw new InvalidOperationException("FLOW_UTF_PREDECESSOR_MISMATCH");
            var observed = ObserveResource(previous.RunId, previous.InstanceId, _resourceId);
            if (!observed.Terminal || !observed.Verified || !string.IsNullOrEmpty(observed.ErrorCode)) return;
            _resultRequested = true;
            ProposePhase(previous.RunId, previous.InstanceId, "result", "unityTest.result",
                JsonUtility.ToJson(new ResultIntent { resourceId = _resourceId, factsJson = observed.FactsJson }), predecessorTicketId: previous.TicketId);
        }
        public override void Cancel(string runId, string instanceId, string contextJson, string arguments)
        {
            if (string.IsNullOrEmpty(_resourceId)) return;
            var observed = ObserveResource(runId, instanceId, _resourceId);
            if (!observed.Terminal || !observed.Verified)
                ProposeResourceOperation(runId, instanceId, _resourceId, FlowNativeResourceOperation.TestCancel);
        }
        public override string Cleanup(string runId, string instanceId, string contextJson, string arguments)
        {
            if (string.IsNullOrEmpty(_resourceId)) return ResultJson("Succeeded");
            var observed = ObserveResource(runId, instanceId, _resourceId);
            if (!string.IsNullOrEmpty(observed.ErrorCode)) return ResultJson("Failed", observed.ErrorCode);
            return ResultJson(observed.Terminal && observed.Verified ? "Succeeded" : "Running");
        }
        // Lost native ownership is observable history. It never permits a new Execute or callback reattachment.
        public override string Restore(string runId, string instanceId, string contextJson, string arguments) =>
            RestoreResultJson("Unsupported", "FLOW_UTF_DOMAIN_RELOAD_OWNERSHIP_UNKNOWN");
    }
}
