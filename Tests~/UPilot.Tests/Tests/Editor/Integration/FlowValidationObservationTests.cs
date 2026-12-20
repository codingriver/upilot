using System;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using CodingRiver.UPilot.Flow;
using NUnit.Framework;
using UnityEngine;

namespace CodingRiver.UPilot.Tests
{
    // Synchronous Editor tests restore the service field before returning to the main-thread pump.
    public sealed class FlowValidationObservationTests
    {
        private const string Source = "{\"format\":\"upilot.flow\",\"schemaVersion\":2,\"name\":\"static observation\","
            + "\"budget\":{\"totalMs\":600000},\"caseDefinitions\":[{\"caseId\":\"case\","
            + "\"normal\":{\"kind\":\"Action\",\"nodeId\":\"probe\",\"stepId\":\"upilot.test.suspension_probe\",\"arguments\":{}},"
            + "\"finally\":{\"kind\":\"Sequence\",\"nodeId\":\"finally\",\"children\":[]}}],"
            + "\"selection\":[{\"selectionId\":\"row\",\"caseId\":\"case\",\"inputs\":{}}]}";
        private static readonly FieldInfo Executor = typeof(FlowExecutionService).GetField("s_executor", BindingFlags.Static | BindingFlags.NonPublic);

        private static string ValidateWith(ObservationPort port)
        {
            var original = Executor.GetValue(null);
            FlowExecutorHostBinding binding = null;
            if (port != null)
            {
                binding = (FlowExecutorHostBinding)FormatterServices.GetUninitializedObject(typeof(FlowExecutorHostBinding));
                typeof(FlowExecutorHostBinding).GetField("_core", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(binding, port);
            }
            try
            {
                Executor.SetValue(null, binding);
                string result = FlowExecutionService.ValidateFlowJson(Source);
                Assert.That(Executor.GetValue(null), Is.SameAs(binding), "Validation cannot initialize or replace the executor.");
                return result;
            }
            finally { Executor.SetValue(null, original); }
        }

        [Test]
        public void StaticValidationWithoutExecutorDoesNotInitializeOne()
        {
            var result = JsonUtility.FromJson<FlowExecutionService.FlowValidationResult>(ValidateWith(null));
            Assert.That(result.ok && result.executionSupported, Is.True);
            Assert.That(result.started, Is.False);
            Assert.That(result.executionObservedAtUtcMs, Is.Zero);
            // JsonUtility materializes null inline classes; zero observation time and empty facts
            // express the wire contract without inventing a live executor or verified readiness.
            Assert.That(result.currentHandoff.blocksSuccessor, Is.False);
            Assert.That(result.currentHandoff.terminalChecksSatisfied, Is.False);
            Assert.That(result.currentHandoff.executionSafetySatisfied, Is.False);
            Assert.That(result.currentHandoff.code, Is.Null.Or.Empty);
            Assert.That(result.currentHandoff.predecessorOperationId, Is.Null.Or.Empty);
            Assert.That(result.currentResponsibility.executionBlocked, Is.False);
            Assert.That(result.currentResponsibility.isolatedWorkPending, Is.Zero);
            Assert.That(result.currentResponsibility.ownerId, Is.Null.Or.Empty);
            Assert.That(result.currentResponsibility.operationId, Is.Null.Or.Empty);
            Assert.That(result.currentResponsibility.status, Is.Null.Or.Empty);
            Assert.That(result.currentResponsibility.blockingFaultId, Is.Null.Or.Empty);
            Assert.That(result.currentResponsibility.blockingReason, Is.Null.Or.Empty);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void StaticValidationProjectsBlockingOwnerWithoutChangingValidityOrStarting(bool blocked)
        {
            var baseline = JsonUtility.FromJson<FlowExecutionService.FlowValidationResult>(ValidateWith(null));
            var port = new ObservationPort(blocked);
            long before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            string json = ValidateWith(port);
            var result = JsonUtility.FromJson<FlowExecutionService.FlowValidationResult>(json);
            Assert.That(result.ok && result.executionSupported, Is.True);
            Assert.That(result.started, Is.False);
            Assert.That(result.planHash, Is.EqualTo(baseline.planHash));
            Assert.That(result.executionObservedAtUtcMs, Is.InRange(before, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
            Assert.That(result.currentHandoff.blocksSuccessor, Is.EqualTo(blocked));
            Assert.That(result.currentResponsibility.executionBlocked, Is.EqualTo(blocked));
            Assert.That(result.currentResponsibility.ownerId, Is.EqualTo("fixture-owner"));
            Assert.That(result.currentResponsibility.operationId, Is.EqualTo("fixture-operation"));
            Assert.That(result.currentResponsibility.blockingFaultId, Is.EqualTo(blocked ? "fixture-blocker" : ""));
            Assert.That(port.HandoffReads, Is.EqualTo(1));
            Assert.That(port.ResponsibilityReads, Is.EqualTo(1));
            Assert.That(json, Does.Not.Contain("history-must-not-be-returned"));
        }

        private sealed class ObservationPort : IFlowExecutor, IFlowHandoffDiagnostics, IFlowResponsibilityDiagnostics
        {
            private readonly bool _blocked;
            internal int HandoffReads, ResponsibilityReads;
            internal ObservationPort(bool blocked) { _blocked = blocked; }
            public FlowHandoffDiagnostic GetHandoffDiagnostic()
            {
                HandoffReads++;
                return new FlowHandoffDiagnostic { blocksSuccessor = _blocked, code = _blocked ? "fixture-blocker" : "" };
            }
            public FlowResponsibilitySnapshot GetResponsibilitySnapshot()
            {
                ResponsibilityReads++;
                return new FlowResponsibilitySnapshot {
                    executionBlocked = _blocked, blockingFaultId = _blocked ? "fixture-blocker" : "",
                    blockingReason = _blocked ? "fixture reason" : "",
                    executor = new FlowTaskResponsibility { ownerId = "fixture-owner", operationId = "fixture-operation", status = _blocked ? "Faulted" : "Idle" },
                    cases = Enumerable.Range(0, 32).Select(_ => new FlowTaskResponsibility { ownerId = "history-must-not-be-returned" }).ToArray(),
                };
            }
            public string OperationId => throw new InvalidOperationException("Unexpected executor action.");
            public FlowStepRun State => throw new InvalidOperationException("Unexpected executor action.");
            public FlowStepSuiteRun SuiteState => throw new InvalidOperationException("Unexpected executor action.");
            public bool Busy => throw new InvalidOperationException("Unexpected executor action.");
            public bool InitialRecoveryPending => throw new InvalidOperationException("Unexpected executor action.");
            public string InitialRecoveryError => throw new InvalidOperationException("Unexpected executor action.");
            public bool ReleasingTerminalResources => throw new InvalidOperationException("Unexpected executor action.");
            public bool ReleasingImmediateStopResources => throw new InvalidOperationException("Unexpected executor action.");
            public long ExecutionDeadlineUtcMs => throw new InvalidOperationException("Unexpected executor action.");
            public FlowStepValidation Validate(FlowStepPlan plan) => throw new InvalidOperationException("Unexpected executor action.");
            public FlowStepRun Historical(string runId, string operationId = null) => throw new InvalidOperationException("Unexpected executor action.");
            public FlowStepSuiteRun HistoricalSuite(string suiteRunId, string operationId) => throw new InvalidOperationException("Unexpected executor action.");
            public void RequestCancel() => throw new InvalidOperationException("Unexpected executor action.");
            public void RequestSuiteCancel() => throw new InvalidOperationException("Unexpected executor action.");
            public void SaveCheckpoint(string runId, string instanceId, string checkpointJson) => throw new InvalidOperationException("Unexpected executor action.");
            public void SaveSharedValue(string runId, string instanceId, string key, string valueJson) => throw new InvalidOperationException("Unexpected executor action.");
            public void PublishOutput(string runId, string instanceId, string key, string valueJson) => throw new InvalidOperationException("Unexpected executor action.");
            public void StartRunCapture(string runId, string instanceId) => throw new InvalidOperationException("Unexpected executor action.");
            public void ObserveRunCapture(string runId, string instanceId) => throw new InvalidOperationException("Unexpected executor action.");
            public string Snapshot(string runId, string instanceId, string evidenceKey, string arguments, bool cancel) => throw new InvalidOperationException("Unexpected executor action.");
            public string SnapshotError(string runId, string instanceId, string evidenceKey) => throw new InvalidOperationException("Unexpected executor action.");
            public void RegisterArtifact(string runId, string instanceId, string kind, string path) => throw new InvalidOperationException("Unexpected executor action.");
            public string WriteTextArtifact(string runId, string instanceId, string kind, string fileName, string content) => throw new InvalidOperationException("Unexpected executor action.");
            public string WriteJsonArtifact(string runId, string instanceId, string kind, string fileName, string rawJson) => throw new InvalidOperationException("Unexpected executor action.");
        }
    }
}
