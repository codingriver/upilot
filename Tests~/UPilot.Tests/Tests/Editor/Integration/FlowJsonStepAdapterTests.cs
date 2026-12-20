using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using NUnit.Framework;

namespace CodingRiver.UPilot.Tests
{
    /// <summary>Isolated adapter callbacks with a recording port. No scheduler, business Step or real run is started.</summary>
    public sealed partial class FlowJsonStepAdapterTests
    {
        private sealed class Step : FlowJsonStepBase
        {
            internal int Begins, Observations, Releases;
            internal long Argument;
            internal bool Owned = true, FailBegin, ThrowOnRelease;
            internal bool BreakReceipt, UseCustomExceptionSink, FailExceptionSink, UseDefaultReporter;
            internal Exception Logged;
            protected override FlowArgumentSchema Arguments => new FlowArgumentSchema().Integer("value", 1);
            protected override FlowArgumentSchema Outputs => new FlowArgumentSchema().Integer("value");
            protected override bool OwnsTransientResource => Owned;
            protected override void Begin(FlowCommittedPhase phase, FlowArgumentReader arguments)
            {
                Begins++; Argument = arguments.Integer("value");
                if (BreakReceipt)
                {
                    try { throw new FlowStepException("FIXTURE_ACTION", "original action failure"); }
                    catch
                    {
                        TrySaveFailureReceipt(phase.InstanceId, "saving the failed action receipt",
                            () => SaveCheckpoint(phase.RunId, phase.InstanceId, "{}"));
                        throw;
                    }
                }
                if (FailBegin) throw new FlowStepException("FIXTURE_BUSINESS", "original failure");
            }
            protected override void Observe(FlowCommittedPhase phase, FlowArgumentReader arguments)
            { Observations++; Output(phase, "value", arguments.Integer("value")); Succeed(); }
            protected override void Release(FlowCommittedPhase phase)
            { Releases++; Owned = false; if (ThrowOnRelease) throw new FlowStepException("FIXTURE_RELEASE", "release failure"); }
            protected override void ReportException(FlowCommittedPhase phase, Exception error)
            {
                Logged = error;
                if (FailExceptionSink) throw new InvalidOperationException("custom reporter unavailable");
                if (BreakReceipt || UseDefaultReporter) base.ReportException(phase, error);
                if (UseCustomExceptionSink)
                {
                    UnityEngine.Debug.LogException(error);
                    MarkExceptionReported(error);
                }
            }
        }
        private static FlowCommittedPhase Phase(FlowPhaseRequest request) => new FlowCommittedPhase("r", "op", "i", "occ", "ticket", request.PhaseKey,
            request.Purpose, request.Operation, request.PayloadJson, "{}", "{}", 100);

        [Test] public void ExecuteOnlyProposesAndCommittedCallbacksReuseFrozenInputs()
        {
            var port = new Port(); var step = new Step();
            using (FlowExecutionService.EnterCoreCallback(port, true))
            {
                step.Execute("r", "i", "{\"inputs\":{\"value\":9007199254740993}}", "{\"value\":1}");
                Assert.That(step.Begins, Is.Zero); Assert.That(port.Requests.Count, Is.EqualTo(1));
                var begin = Phase(port.Requests[0]); step.ExecuteCommittedPhase(begin);
                Assert.That(step.Begins, Is.EqualTo(1)); Assert.That(step.Argument, Is.EqualTo(9007199254740993L));
                step.Poll("r", "i", "{}", "{}"); Assert.That(port.Requests.Count, Is.EqualTo(1));
                step.PlanNextPhase(new FlowPhaseContinuation(begin, "{}", "{}", 1));
                Assert.That(port.Requests[1].PredecessorTicketId, Is.EqualTo("ticket"));
                step.ExecuteCommittedPhase(Phase(port.Requests[1]));
                Assert.That(step.Observations, Is.EqualTo(1)); Assert.That(port.Outputs["value"], Is.EqualTo("9007199254740993"));
                StringAssert.Contains("Succeeded", step.Poll("r", "i", "{}", "{}"));
                step.PlanNextPhase(new FlowPhaseContinuation(begin, "{}", "{}", 2));
                Assert.That(port.Requests.Count, Is.EqualTo(2));
            }
        }
        [TestCase(false)] [TestCase(true)]
        public void CleanupRequestsReleaseOnceAndRetainsItsTerminalResult(bool fails)
        {
            var port = new Port(); var step = new Step { ThrowOnRelease = fails };
            using (FlowExecutionService.EnterCoreCallback(port, true))
            {
                StringAssert.Contains("Running", step.Cleanup("r", "i", "{}", "{}"));
                step.Cleanup("r", "i", "{}", "{}"); Assert.That(port.Requests.Count, Is.EqualTo(1));
                Assert.That(port.Requests[0].Purpose, Is.EqualTo(FlowPhasePurpose.Cleanup));
                step.ExecuteCommittedPhase(Phase(port.Requests[0]));
                string result = step.Cleanup("r", "i", "{}", "{}");
                StringAssert.Contains(fails ? "FIXTURE_RELEASE" : "Succeeded", result);
                Assert.That(step.Cleanup("r", "i", "{}", "{}"), Is.EqualTo(result));
                Assert.That(step.Releases, Is.EqualTo(1)); Assert.That(port.Requests.Count, Is.EqualTo(1));
            }
        }
        [Test] public void BusinessFailurePreservesOfficialCodeAndOriginalException()
        {
            var port = new Port(); var step = new Step { FailBegin = true };
            using (FlowExecutionService.EnterCoreCallback(port, true))
            {
                step.Execute("r", "i", "{}", "{}"); step.ExecuteCommittedPhase(Phase(port.Requests[0]));
                StringAssert.Contains("FIXTURE_BUSINESS", step.Poll("r", "i", "{}", "{}"));
                StringAssert.Contains("original failure", step.GetError("r", "i", "{}", "FIXTURE_BUSINESS", "{}"));
                Assert.That(step.Logged, Is.TypeOf<FlowStepException>());
                var details = (IFlowStepFailureDetails)step;
                Assert.That(details.OriginalException("FIXTURE_BUSINESS"), Is.SameAs(step.Logged));
                Assert.That(details.ReadFailure("FIXTURE_BUSINESS").diagnostic, Does.Contain("original failure"));
                Assert.That(details.WasFailureReported("FIXTURE_BUSINESS"), Is.False, "This override only records the exception.");
                step.PlanNextPhase(new FlowPhaseContinuation(Phase(port.Requests[0]), "{}", "{}", 1));
                Assert.That(port.Requests.Count, Is.EqualTo(1));
            }
        }

        [TestCase(Logger.LogLevel.Debug)]
        [TestCase(Logger.LogLevel.Info)]
        [TestCase(Logger.LogLevel.Warning)]
        [TestCase(Logger.LogLevel.Error)]
        [TestCase(Logger.LogLevel.Exception)]
        public void BusinessMessagesHaveOnlyTheirExplicitSubscribers(Logger.LogLevel threshold)
        {
            string marker = "step-business-" + Guid.NewGuid().ToString("N");
            int calls = 0, consoleEntries = 0;
            Action<string, string, string> count = (run, instance, text) => {
                Assert.That(run, Is.EqualTo("r")); Assert.That(instance, Is.EqualTo("i"));
                Assert.That(text, Is.EqualTo(marker)); ++calls;
            };
            Action<string, string, string> print = (_, __, text) => UnityEngine.Debug.Log(text);
            void OnConsole(string message, string stack, UnityEngine.LogType type) { if (message == marker) ++consoleEntries; }
            var previous = Logger.MinLevel;
            try
            {
                Logger.MinLevel = threshold;
                UnityEngine.Application.logMessageReceived += OnConsole;
                FlowStepMessages.Publish("r", "i", marker);
                Assert.That(consoleEntries, Is.Zero);
                FlowStepMessages.Published += count;
                FlowStepMessages.Publish("r", "i", marker);
                Assert.That(calls, Is.EqualTo(1));
                Assert.That(consoleEntries, Is.Zero);
                FlowStepMessages.Published += print;
                FlowStepMessages.Publish("r", "i", marker);
                Assert.That(calls, Is.EqualTo(2));
                Assert.That(consoleEntries, Is.EqualTo(1));
            }
            finally
            {
                FlowStepMessages.Published -= print;
                FlowStepMessages.Published -= count;
                UnityEngine.Application.logMessageReceived -= OnConsole;
                Logger.MinLevel = previous;
            }
        }
        [TestCase(FlowDiagnosticLevel.Info, true, 1)]
        [TestCase(FlowDiagnosticLevel.Warning, true, 0)]
        [TestCase(FlowDiagnosticLevel.Debug, false, 0)]
        public void ExpectedJsonRejectionUsesOriginalLevelOnceBeforePoll(FlowDiagnosticLevel level, bool mirror, int count)
        {
            var step = new Step { FailBegin = true, UseDefaultReporter = true };
            var port = new Port { Minimum = level };
            var previous = Logger.LogToUnityConsole;
            var messages = new List<UnityEngine.LogType>();
            void Receive(string message, string stack, UnityEngine.LogType type)
            {
                if (message.Contains("FIXTURE_BUSINESS") || message.Contains("original failure")) messages.Add(type);
            }
            UnityEngine.Application.logMessageReceived += Receive;
            try
            {
                Logger.LogToUnityConsole = mirror;
                using (FlowExecutionService.EnterCoreCallback(port, true))
                {
                    step.Execute("r", "i", "{}", "{}");
                    var phase = Phase(port.Requests.Single());
                    phase.ExpectedBusinessErrorCodes = new[] { "FIXTURE_BUSINESS" };
                    step.ExecuteCommittedPhase(phase);
                    Assert.That(messages.Count, Is.EqualTo(count));
                    Assert.That(messages.All(type => type == UnityEngine.LogType.Log), Is.True);
                    var details = (IFlowStepFailureDetails)step;
                    Assert.That(details.WasFailureReported("FIXTURE_BUSINESS"), Is.True);
                    Assert.That(details.OriginalException("FIXTURE_BUSINESS"), Is.SameAs(step.Logged));
                    Assert.That(step.Poll("r", "i", "{}", "{}"), Does.Contain("FIXTURE_BUSINESS"));
                    Assert.That(messages.Count, Is.EqualTo(count));
                }
            }
            finally
            {
                UnityEngine.Application.logMessageReceived -= Receive;
                Logger.LogToUnityConsole = previous;
            }
        }

        [Test] public void CustomExceptionSinkAcknowledgesItsOriginalException()
        {
            var step = new Step { FailBegin = true, UseCustomExceptionSink = true };
            var port = new Port();
            using (FlowExecutionService.EnterCoreCallback(port, true))
            {
                UnityEngine.TestTools.LogAssert.Expect(UnityEngine.LogType.Exception, new System.Text.RegularExpressions.Regex("original failure"));
                step.Execute("r", "i", "{}", "{}");
                step.ExecuteCommittedPhase(Phase(port.Requests[0]));
                var details = (IFlowStepFailureDetails)step;
                Assert.That(details.OriginalException("FIXTURE_BUSINESS"), Is.SameAs(step.Logged));
                Assert.That(details.WasFailureReported("FIXTURE_BUSINESS"), Is.True);
            }
        }

        [Test] public void BrokenCustomExceptionSinkPreservesTheUnreportedActionFailure()
        {
            var step = new Step { FailBegin = true, FailExceptionSink = true };
            var port = new Port();
            using (FlowExecutionService.EnterCoreCallback(port, true))
            {
                UnityEngine.TestTools.LogAssert.Expect(UnityEngine.LogType.Exception,
                    new System.Text.RegularExpressions.Regex("custom reporter unavailable"));
                step.Execute("r", "i", "{}", "{}");
                step.ExecuteCommittedPhase(Phase(port.Requests[0]));
                var details = (IFlowStepFailureDetails)step;
                Assert.That(details.OriginalException("FIXTURE_BUSINESS"), Is.SameAs(step.Logged));
                Assert.That(details.WasFailureReported("FIXTURE_BUSINESS"), Is.False);
            }
        }

        [Test] public void ThrowingMessageSubscriberDoesNotInterruptDelivery()
        {
            bool received = false;
            Action<string, string, string> broken = (_, __, ___) => throw new InvalidOperationException("subscriber fault");
            Action<string, string, string> next = (_, __, ___) => received = true;
            try
            {
                FlowStepMessages.Published += broken;
                FlowStepMessages.Published += next;
                UnityEngine.TestTools.LogAssert.Expect(UnityEngine.LogType.Exception, new System.Text.RegularExpressions.Regex("subscriber fault"));
                FlowStepMessages.Publish("r", "i", "sample");
                Assert.That(received, Is.True);
            }
            finally
            {
                FlowStepMessages.Published -= next;
                FlowStepMessages.Published -= broken;
            }
        }

        [Test] public async Task DetachedDiagnosticUsesOriginalThresholdAndOwner()
        {
            var original = new Port();
            var result = new TaskCompletionSource<FastCaptureResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var observe = typeof(FlowUiStepBase).Assembly.GetType("CodingRiver.UPilot.Flow.FlowOptionalScreenshot", true)
                .GetMethod("Observe", BindingFlags.Static | BindingFlags.NonPublic);
            string marker = "late-screenshot-" + Guid.NewGuid().ToString("N");
            Task pending;
            using (FlowExecutionService.EnterCoreCallback(original, true))
                pending = (Task)observe.Invoke(null, new object[] { result.Task, FlowStepDiagnostics.Capture() });
            try
            {
                Assert.That(pending.IsCompleted, Is.False);
                var next = new Port { Minimum = FlowDiagnosticLevel.Error, Instance = "other", OperationId = "next" };
                using (FlowExecutionService.EnterCoreCallback(next, true))
                {
                    var current = FlowStepDiagnostics.Capture();
                    Assert.That(current.Minimum, Is.EqualTo(FlowDiagnosticLevel.Error));
                    Assert.That(current.OperationId, Is.EqualTo("next"));
                    current.Warning(marker);
                }
                UnityEngine.TestTools.LogAssert.Expect(UnityEngine.LogType.Warning,
                    new System.Text.RegularExpressions.Regex(@"\[op/i\].*" + marker));
                result.SetResult(new FastCaptureResult { Code = FastCaptureResultCode.Failed, Message = marker });
                await pending;
            }
            finally { result.TrySetResult(new FastCaptureResult { Code = FastCaptureResultCode.Cancelled }); }
        }

        [Test] public void StandaloneDiagnosticPreservesTheOriginalException()
        {
            var original = new FormatException("standalone Step failure");
            UnityEngine.TestTools.LogAssert.Expect(UnityEngine.LogType.Exception, new System.Text.RegularExpressions.Regex("standalone Step failure"));
            default(FlowStepDiagnostics).Exception(original);
        }

        [Test] public void BuiltInAssertTextMismatchReturnsOriginalDetailsWithoutPrintingBeforeTheExecutor()
        {
            var step = new FlowUiAssertTextStep();
            var observed = new List<string>();
            void Capture(string text, string stack, UnityEngine.LogType type)
            {
                if (type == UnityEngine.LogType.Error || type == UnityEngine.LogType.Exception) observed.Add(text);
            }
            UnityEngine.Application.logMessageReceived += Capture;
            try
            {
                // The official UI fixture is optional. Exercise the actual assertion on a real Label.
                typeof(FlowUiStepBase).GetMethod("AssertTargetText", BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(step, new object[] { new UnityEngine.UIElements.Label("actual"), "expected" });
                const string code = "FLOW_UI_ASSERTION_FAILED";
                Assert.That(step.Poll("r", "i", "{}", "{}"), Does.Contain("Failed").And.Contain(code));
                var failure = ((IFlowStepFailureDetails)step).ReadFailure(code);
                Assert.That(failure.message, Does.Contain("typed text does not match"));
                Assert.That(failure.diagnostic, Does.Contain("assert_text"));
                Assert.That(((IFlowStepFailureDetails)step).WasFailureReported(code), Is.False);
                Assert.That(observed, Is.Empty);
            }
            finally { UnityEngine.Application.logMessageReceived -= Capture; }
        }

        [Test] public void FailedReceiptAndOriginalActionEachEmitOneException()
        {
            var step = new Step { BreakReceipt = true };
            var port = new Port { ReceiptError = new System.IO.IOException("controlled receipt write failure") };
            var logs = new List<string>();
            void Capture(string text, string stack, UnityEngine.LogType type)
            {
                if (type == UnityEngine.LogType.Exception) logs.Add(text);
            }
            using (FlowExecutionService.EnterCoreCallback(port, true))
            {
                UnityEngine.Application.logMessageReceived += Capture;
                try
                {
                    step.Execute("r", "i", "{}", "{}");
                    UnityEngine.TestTools.LogAssert.Expect(UnityEngine.LogType.Exception, new System.Text.RegularExpressions.Regex("controlled receipt write failure"));
                    UnityEngine.TestTools.LogAssert.Expect(UnityEngine.LogType.Exception, new System.Text.RegularExpressions.Regex("original action failure"));
                    step.ExecuteCommittedPhase(Phase(port.Requests.Single()));
                    var failure = (IFlowStepFailureDetails)step;
                    Assert.That(logs.Count(text => text.Contains("controlled receipt write failure") && text.Contains("SaveCheckpoint")), Is.EqualTo(1));
                    Assert.That(logs.Count(text => text.Contains("original action failure") && text.Contains("Begin")), Is.EqualTo(1));
                    Assert.That(failure.OriginalException("FIXTURE_ACTION"), Is.SameAs(step.Logged));
                    Assert.That(failure.WasFailureReported("FIXTURE_ACTION"), Is.True);
                }
                finally { UnityEngine.Application.logMessageReceived -= Capture; }
            }
        }

        [Test] public void InvalidBuiltInPrevalidationReportsOnceWithoutThePreviousOccurrence()
        {
            var previous = new Port { Instance = "previous-" + Guid.NewGuid().ToString("N") };
            using (FlowExecutionService.EnterCoreCallback(previous, true))
                Assert.That(FlowStepDiagnostics.Capture().InstanceId, Is.EqualTo(previous.Instance));
            string instance = "prevalidation-" + Guid.NewGuid().ToString("N");
            var plan = new FlowStepPlan { steps = new[] { new FlowStepItem {
                stepId = "upilot.flow.ui.assert_text", instanceId = instance, arguments = "{}"
            } } };
            var logs = new List<string>();
            void Capture(string text, string stack, UnityEngine.LogType type)
            {
                if (type == UnityEngine.LogType.Exception) logs.Add(text);
            }
            UnityEngine.Application.logMessageReceived += Capture;
            try
            {
                UnityEngine.TestTools.LogAssert.Expect(UnityEngine.LogType.Exception, new System.Text.RegularExpressions.Regex(instance));
                var errors = new FlowUnityPlanValidationHost(plan).ValidateArguments(plan, 0, new FlowStepDescriptor(),
                    () => new FlowUiAssertTextStep()).ToArray();
                Assert.That(errors.Single().code, Is.EqualTo("FLOW_UI_ARGUMENT_UNSUPPORTED"));
                Assert.That(logs.Count, Is.EqualTo(1));
                Assert.That(logs[0], Does.Contain(instance).And.Not.Contain(previous.Instance));
            }
            finally { UnityEngine.Application.logMessageReceived -= Capture; }
        }

        private sealed class Port : IFlowExecutor, IFlowV2Executor, IFlowCallbackDiagnosticContext
        {
            internal FlowDiagnosticLevel Minimum = FlowDiagnosticLevel.Debug;
            internal string Instance = "i";
            internal Exception ReceiptError;
            internal bool AcceptCheckpoints;
            public FlowDiagnosticLevel DiagnosticMinimum => Minimum;
            public string DiagnosticInstanceId => Instance;
            internal readonly List<FlowPhaseRequest> Requests = new();
            internal readonly Dictionary<string, string> Outputs = new();
            public bool IsV2Execution => true;
            public FlowPhaseRequestReceipt RequestPhase(string runId, string instanceId, FlowPhaseRequest request)
            { Requests.Add(request); return new FlowPhaseRequestReceipt("proposal", true); }
            public void PublishOutput(string runId, string instanceId, string key, string valueJson) => Outputs.Add(key, valueJson);
            public string OperationId { get; set; } = "op";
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
            public void SaveCheckpoint(string runId, string instanceId, string checkpointJson)
            {
                if (!AcceptCheckpoints || ReceiptError != null) throw ReceiptError ?? new NotSupportedException();
            }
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
