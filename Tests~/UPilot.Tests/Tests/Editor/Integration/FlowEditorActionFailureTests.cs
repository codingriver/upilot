using System;
using System.Collections.Generic;
using System.Reflection;
using CodingRiver.UPilot.Flow;
using NUnit.Framework;

namespace CodingRiver.UPilot.Tests
{
    // Isolated adapter failure paths; no Flow run or native action is dispatched.
    public sealed class FlowEditorActionFailureTests
    {
        private static readonly Type StepType = typeof(EditorActionStepBase);
        private static void Set(EditorInputStep step, string field, object value) =>
            StepType.GetField(field, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(step, value);

        [Test]
        public void InputFailurePreservesOriginalExceptionWithoutExpiredCheckpointWrite()
        {
            var step = new EditorInputStep(); var port = new Port();
            var intentType = StepType.GetNestedType("PhaseIntent", BindingFlags.NonPublic);
            var intent = Activator.CreateInstance(intentType, true);
            intentType.GetField("serviceLifetime").SetValue(intent, UPilotMcpServerManager.Instance.LifecycleSnapshot.ServiceLifetime);
            Set(step, "_phaseIntent", intent);
            Set(step, "_checkpoint", new EditorStepCheckpoint { commandId = "original-input" });
            var phase = new FlowCommittedPhase("r", "op", "i", "occ", "ticket", "input", FlowPhasePurpose.Business,
                "editor.input.advance", "{}", "{}", "{}", 1);
            using (FlowExecutionService.EnterCoreCallback(port, true))
            {
                var invocation = Assert.Throws<TargetInvocationException>(() =>
                    StepType.GetMethod("AdvanceInput", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(step, new object[] { phase }));
                Assert.That(invocation.InnerException, Is.TypeOf<InvalidOperationException>());
                Assert.That(invocation.InnerException.Message, Is.EqualTo("FLOW_ORIGINAL_PHASE_DEADLINE_EXPIRED"));
                StringAssert.Contains("AdvanceInput", invocation.InnerException.StackTrace);
                Assert.That(port.Writes, Is.Zero);
                string evidence = step.GetError("r", "i", "{}", "STEP_COMMITTED_PHASE_EXCEPTION", "{}");
                StringAssert.Contains("FLOW_ORIGINAL_PHASE_DEADLINE_EXPIRED", evidence);
                StringAssert.Contains("original-input", evidence);
            }
        }

        [Test]
        public void ObservedFailurePreservesOutcomeUnknownWithoutExpiredCheckpointWrite()
        {
            var step = new EditorInputStep(); var port = new Port();
            using var watch = new UPilotModalObserver.Watch("original-observation", IntPtr.Zero, "", "", null, false, 5000, 1000,
                scan: () => new List<UPilotModalObserver.ModalWindow>());
            watch.Dispose();
            Set(step, "_watch", watch); Set(step, "_checkpoint", new EditorStepCheckpoint { commandId = "original-observation" });
            using (FlowExecutionService.EnterCoreCallback(port, true))
            {
                var invocation = Assert.Throws<TargetInvocationException>(() =>
                    StepType.GetMethod("CompleteObservedAction", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(step, new object[] { "r", "i" }));
                Assert.That(invocation.InnerException, Is.TypeOf<FlowStepException>());
                Assert.That(((FlowStepException)invocation.InnerException).Code, Is.EqualTo("STEP_EDITOR_OUTCOME_UNKNOWN"));
                StringAssert.Contains("original-observation", invocation.InnerException.Message);
                Assert.That(port.Writes, Is.Zero);
            }
        }
        private sealed class Port : IFlowExecutor, IFlowV2Executor
        {
            internal int Writes;
            internal readonly List<FlowPhaseRequest> Requests = new();
            internal readonly Dictionary<string, string> Outputs = new();
            public bool IsV2Execution => true;
            public FlowPhaseRequestReceipt RequestPhase(string runId, string instanceId, FlowPhaseRequest request)
            { Requests.Add(request); return new FlowPhaseRequestReceipt("proposal", true); }
            public void PublishOutput(string runId, string instanceId, string key, string valueJson) => Outputs.Add(key, valueJson);
            public string OperationId => "op";
            public FlowStepRun State => null;
            public FlowStepSuiteRun SuiteState => null;
            public bool Busy => false;
            public bool InitialRecoveryPending => false;
            public string InitialRecoveryError => "";
            public bool ReleasingTerminalResources => false;
            public bool ReleasingImmediateStopResources => false;
            public long ExecutionDeadlineUtcMs => 100;
            public FlowStartReceipt StartReceipt => null;
            public FlowStepValidation Validate(FlowStepPlan plan) => throw new NotSupportedException();
            public FlowStepRun Historical(string runId, string operationId = null) => throw new NotSupportedException();
            public FlowStepSuiteRun HistoricalSuite(string suiteRunId, string operationId) => throw new NotSupportedException();
            public void RequestCancel() => throw new NotSupportedException();
            public void RequestSuiteCancel() => throw new NotSupportedException();
            public void SaveCheckpoint(string runId, string instanceId, string checkpointJson) { Writes++; throw new TimeoutException("FLOW_V2_CALLBACK_DEADLINE_EXPIRED"); }
            public void SaveSharedValue(string runId, string instanceId, string key, string valueJson) => throw new NotSupportedException();
            public void StartRunCapture(string runId, string instanceId) => throw new NotSupportedException();
            public void ObserveRunCapture(string runId, string instanceId) => throw new NotSupportedException();
            public string Snapshot(string runId, string instanceId, string evidenceKey, string arguments, bool cancel) => throw new NotSupportedException();
            public string SnapshotError(string runId, string instanceId, string evidenceKey) => throw new NotSupportedException();
            public void RegisterArtifact(string runId, string instanceId, string kind, string path) => throw new NotSupportedException();
            public string WriteTextArtifact(string runId, string instanceId, string kind, string fileName, string content) => throw new NotSupportedException();
            public string WriteJsonArtifact(string runId, string instanceId, string kind, string fileName, string rawJson) => throw new NotSupportedException();
            public FlowStartReceipt StartAccepted(FlowAcceptedPlanCheckpoint acceptedPlan, string operationId) => throw new NotSupportedException();
            public FlowControlReceipt RequestControl(string commandId, FlowControlCommandKind command) => throw new NotSupportedException();
            public FlowResourceRequestReceipt RequestResource(string runId, string instanceId, FlowNativeResourceKind kind, string key, string payloadJson) => throw new NotSupportedException();
            public FlowResourceRequestReceipt RequestResourceOperation(string runId, string instanceId, string resourceId, FlowNativeResourceOperation operation) => throw new NotSupportedException();
            public FlowNativeResourceObservation ObserveResource(string runId, string instanceId, string resourceId) => throw new NotSupportedException();
            public void SaveFixtureSharedValue(string runId, string instanceId, string activationId, long expectedRevision, string key, string valueJson) => throw new NotSupportedException();
        }
    }
}
