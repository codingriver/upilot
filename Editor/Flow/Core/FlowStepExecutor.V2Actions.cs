using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    public sealed partial class FlowStepExecutor
    {
        private sealed class V2CallbackDraft
        {
            internal FlowSuiteCheckpointV2 Parent;
            internal int RecordIndex;
            internal string Purpose, ActiveTicket;
            internal bool Writable, Changed;
            internal System.Collections.Generic.Dictionary<string, FlowJsonValue> SharedValues, OutputValues;
            internal Action AfterObservation;
            internal int FixtureSharedIndex = -1;
            internal FlowStepRecord Record => Parent.activeChild.header.steps[RecordIndex];
        }
        private sealed class V2CallbackResult
        {
            internal FlowSuiteCheckpointV2 Candidate;
            internal string Json;
            internal Exception Error;
            internal bool Changed;
            internal Action AfterObservation;
        }
        // Only the owner's pre-dispatch deadline check uses this signal. A TimeoutException
        // thrown by business code remains an ordinary callback failure.
        private sealed class V2CallbackDeadlineException : TimeoutException
        {
            internal V2CallbackDeadlineException() : base("FLOW_V2_CALLBACK_DEADLINE_EXPIRED") { }
        }
        private V2CallbackDraft _v2Callback;

        private void V2RequireCallbackDeadline()
        {
            if (_clock() >= V2CurrentDeadline) throw new V2CallbackDeadlineException();
        }

        private V2CallbackDraft V2RequireWritable(string runId, string instanceId)
        {
            RequireOwnerThread();
            var scope = _v2Callback;
            if (!_callbackActive || !_callbackWritable || scope == null || !scope.Writable
                || _v2SafetyStop || _v2FinallyRevoked || _v2Failure != null || _suiteStorageDisposed)
                throw new InvalidOperationException("STEP_CHECKPOINT_WRITE_FORBIDDEN");
            if (scope.Parent.activeChild.header.runId != runId || scope.Record.instanceId != instanceId
                || V2Record?.instanceId != instanceId || scope.Parent.commitId != _acceptedV2.commitId)
                throw new InvalidOperationException("STEP_CHECKPOINT_IDENTITY_MISMATCH");
            if (_clock() >= V2CurrentDeadline) throw new TimeoutException("FLOW_V2_CALLBACK_DEADLINE_EXPIRED");
            return scope;
        }

        public FlowPhaseRequestReceipt RequestPhase(string runId, string instanceId, FlowPhaseRequest request)
        {
            var scope = V2RequireWritable(runId, instanceId);
            if (request == null || string.IsNullOrWhiteSpace(request.PhaseKey) || request.PhaseKey.Length > 128
                || string.IsNullOrWhiteSpace(request.Operation) || request.Operation.Length > 256
                || !Enum.IsDefined(typeof(FlowPhasePurpose), request.Purpose)) throw new ArgumentException("FLOW_V2_PHASE_REQUEST_INVALID");
            if (scope.Purpose != "Execute" && scope.Purpose != "PlanNextPhase" && scope.Purpose != "CommittedPhase"
                && scope.Purpose != "Cancel" && scope.Purpose != "Cleanup")
                throw new InvalidOperationException("FLOW_V2_PHASE_REQUEST_SCOPE");
            if (scope.Purpose == "Cancel" && request.Purpose != FlowPhasePurpose.Cancellation
                || scope.Purpose == "Cleanup" && request.Purpose != FlowPhasePurpose.Cleanup
                || (scope.Purpose == "Execute" || scope.Purpose == "PlanNextPhase") && request.Purpose != FlowPhasePurpose.Business)
                throw new InvalidOperationException("FLOW_V2_PHASE_PURPOSE_MISMATCH");
            var child = scope.Parent.activeChild;
            var receipts = child.phaseReceipts;
            if (request.Purpose == FlowPhasePurpose.Business && scope.Record.stage != "Executing"
                || request.Purpose != FlowPhasePurpose.Business && scope.Record.stage != "Cleaning"
                || scope.Purpose == "CommittedPhase" && receipts.Single(item => item.ticketId == scope.ActiveTicket).purpose != request.Purpose.ToString())
                throw new InvalidOperationException("FLOW_V2_PHASE_PURPOSE_MISMATCH");
            FlowJsonCodec.ParseObject(request.PayloadJson);
            var prior = receipts.SingleOrDefault(item => item.occurrenceId == instanceId && item.phaseKey == request.PhaseKey);
            if (prior != null)
            {
                if (prior.operation != request.Operation || prior.payloadJson != request.PayloadJson || prior.purpose != request.Purpose.ToString()
                    || prior.predecessorTicketId != request.PredecessorTicketId) throw new InvalidOperationException("FLOW_V2_PHASE_KEY_CONFLICT");
                return new FlowPhaseRequestReceipt(prior.ticketId, !_acceptedV2.activeChild.phaseReceipts.Any(item => item.ticketId == prior.ticketId));
            }
            if (receipts.Length >= 16384) throw new InvalidOperationException("FLOW_V2_PHASE_LIMIT");
            var pending = receipts.Any(item => item.occurrenceId == instanceId && item.state == "IntentCommitted" && item.ticketId != scope.ActiveTicket);
            if (pending) throw new InvalidOperationException("FLOW_V2_PHASE_ALREADY_PENDING");
            if (!string.IsNullOrEmpty(request.PredecessorTicketId))
            {
                var predecessor = receipts.SingleOrDefault(item => item.ticketId == request.PredecessorTicketId);
                if (predecessor == null || predecessor.occurrenceId != instanceId
                    || predecessor.state != "Observed" && predecessor.ticketId != scope.ActiveTicket)
                    throw new InvalidOperationException("FLOW_V2_PHASE_PREDECESSOR_UNVERIFIED");
            }
            else if (request.Purpose == FlowPhasePurpose.Business && receipts.Any(item => item.occurrenceId == instanceId && item.purpose == "Business"))
                throw new InvalidOperationException("FLOW_V2_CONTINUATION_PREDECESSOR_REQUIRED");
            long ordinal = receipts.LongLength;
            string ticket = instanceId + "/phase/" + ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture);
            child.phaseReceipts = receipts.Concat(new[] { new FlowPhaseCheckpoint {
                recordIndex = scope.RecordIndex, occurrenceId = instanceId, ticketId = ticket, phaseKey = request.PhaseKey,
                purpose = request.Purpose.ToString(), operation = request.Operation, payloadJson = request.PayloadJson,
                predecessorTicketId = request.PredecessorTicketId, state = "IntentCommitted", ordinal = ordinal,
                deadlineUtcMs = request.Purpose == FlowPhasePurpose.Business
                    ? V2CurrentDeadline
                    : V2Deadline(scope.Record.cleanupStartedAtUtcMs, V2Action.CleanupTimeoutMs, V2CleanupDeadlineCap(child.header))
            } }).ToArray();
            scope.Changed = true;
            return new FlowPhaseRequestReceipt(ticket, true);
        }

        private V2CallbackResult V2Invoke(string purpose, bool writable, Func<string, string, string, string, string> callback,
            string activeTicket = "", bool claim = false, Func<FlowStepContext, string> objectCallback = null,
            FlowActionBindingResult preparing = null)
        {
            using var envelopeMeasurement = V2Measure("callbackEnvelope/" + purpose);
            RequireOwnerThread();
            if (_callbackActive || _v2Callback != null) throw new InvalidOperationException("STEP_CALLBACK_REENTRANT");
            if (V2Child == null || V2Record == null || V2Child.header.finallyFailureAtUtcMs > 0 || _v2SafetyStop)
                throw new InvalidOperationException("STEP_CALLBACK_CLOSED");
            if (purpose == "Poll" || purpose == "Restore" || purpose == "GetError")
            {
                string refusal = V2Host.CheckAcceptedObservationAdmission(this, _v2Plan);
                if (!string.IsNullOrEmpty(refusal)) throw new InvalidOperationException(refusal);
            }
            else V2RequireAdmission(true);
            V2RequireCallbackDeadline();
            if (claim)
                using (V2Measure("callbackClaim")) V2ClaimCallback(purpose, activeTicket);
            var candidate = FlowExecutionDraft.Create(_acceptedV2);
            var draft = new V2CallbackDraft { Parent = candidate, RecordIndex = V2Child.header.cursor,
                Purpose = purpose, ActiveTicket = activeTicket ?? "", Writable = writable };
            var result = new V2CallbackResult { Candidate = candidate };
            _callbackActive = true; _callbackWritable = false; _v2Callback = draft;
            try
            {
                void CompilationStarted()
                {
                    if (!V2CompilationCanWait())
                        V2FreezeSafety("STEP_COMPILATION_STARTED", "步骤回调中的 Unity 编译开始事件；callback=" + purpose);
                }
                using (_v2FieldLimits.Enter())
                using (_host is IFlowProfiledCallbackHost profiledHost
                    ? profiledHost.EnterProfiledCallback(this, writable, CompilationStarted, purpose)
                    : _host.EnterCallback(this, writable, CompilationStarted))
                {
                    _callbackWritable = writable;
                    string context = null, arguments = V2Arguments(V2Action);
                    FlowStepContext objectContext = null;
                    using (V2Measure("callbackContext"))
                    {
                        if (_v2Step is IFlowObjectStep) objectContext = V2ObjectContext(preparing);
                        else if (purpose != "CommittedPhase" && purpose != "ObservedPhaseEffect") context = V2ContextJson();
                    }
                    if (_v2SafetyStop || _v2Failure != null || _suiteStorageDisposed)
                        throw new InvalidOperationException("FLOW_V2_CALLBACK_REVOKED");
                    V2RequireCallbackDeadline();
                    FlowFocusBudgetLedger focusLedger = null;
                    try
                    {
                        using (FlowFocusBudget.EnterCallback(key => {
                            if (!writable || purpose != "CommittedPhase")
                                throw new InvalidOperationException("FLOW_FOCUS_COMMITTED_PHASE_REQUIRED");
                            V2RequireCallbackDeadline();
                            if (_v2SafetyStop || _v2Failure != null || _suiteStorageDisposed)
                                throw new InvalidOperationException("FLOW_V2_CALLBACK_REVOKED");
                            if (focusLedger == null) {
                                V2FlushObjectDraft(draft);
                                focusLedger = new FlowFocusBudgetLedger(draft.Parent.activeChild.header.sharedCheckpointJson);
                            }
                            return focusLedger.ForTarget(key);
                        }))
                        {
                            if (purpose == "Execute") V2SubmitScreenshot(draft, "start");
                            long callbackStarted = _v2Performance.Timestamp();
                            try { result.Json = objectContext != null && objectCallback != null
                                ? objectCallback(objectContext) : callback(V2Child.header.runId, V2Record.instanceId, context, arguments); }
                            finally { V2PerformanceSample("callback", purpose, callbackStarted); }
                        }
                    }
                    finally
                    {
                        V2FlushObjectDraft(draft);
                        if (focusLedger?.Changed == true) {
                            var header = draft.Parent.activeChild.header;
                            header.sharedCheckpointJson = focusLedger.Merge(header.sharedCheckpointJson);
                            draft.Changed = true;
                        }
                    }
                    if (_v2SafetyStop || _v2Failure != null || _suiteStorageDisposed)
                        throw new InvalidOperationException("FLOW_V2_CALLBACK_REVOKED");
                    V2RequireCallbackDeadline();
                }
            }
            catch (Exception error) when (!(error is V2CallbackDeadlineException)) { result.Error = error; }
            finally
            {
                _callbackWritable = false; _callbackActive = false; _v2Callback = null;
                if (draft.FixtureSharedIndex >= 0)
                {
                    int index = draft.FixtureSharedIndex;
                    // The callback's failed draft cannot publish shared mutations even if failure evidence is committed.
                    if (result.Error != null)
                        candidate.fixtureGroups[index] = CopyGraph(_acceptedV2.fixtureGroups[index]);
                    else candidate.fixtureGroups[index].sharedStateRevision = checked(_acceptedV2.fixtureGroups[index].sharedStateRevision + 1);
                }
                result.Changed = draft.Changed;
                if (result.Error == null) result.AfterObservation = draft.AfterObservation;
            }
            return result;
        }
        private static string V2Arguments(FlowAction action) => action.ArgumentsJson;
        private void V2ClaimCallback(string purpose, string ticketId)
        {
            string raw = _host.GetSessionString(SuiteFenceKey, "");
            var fence = V2Host.DecodeV2SessionFence(raw);
            if (_v2LastFence == null || raw != V2Host.EncodeV2SessionFence(_v2LastFence))
                throw new InvalidDataException("FLOW_V2_SESSION_PREDECESSOR_CHANGED");
            if (fence.storagePending || fence.storageFailed || fence.commitId != _acceptedV2.commitId
                || fence.suiteRunId != _acceptedV2.suite.suiteRunId || fence.operationId != _acceptedV2.suite.operationId)
                throw new InvalidDataException("FLOW_V2_DISPATCH_FENCE_MISMATCH");
            if (fence.callbackDispatched && fence.callbackOccurrenceId == V2Record.instanceId
                && fence.callbackPurpose == purpose && fence.phaseTicketId == (ticketId ?? ""))
                throw new InvalidOperationException("FLOW_V2_CALLBACK_DISPATCH_ALREADY_CLAIMED");
            fence.callbackClaimId = Guid.NewGuid().ToString("N"); fence.callbackOccurrenceId = V2Record.instanceId;
            fence.callbackCommitId = _acceptedV2.commitId;
            fence.callbackPurpose = purpose; fence.phaseTicketId = ticketId ?? ""; fence.callbackDispatched = true;
            SaveV2Fence(fence);
            V2RequireAdmission(true); // Recheck after Session may have synchronously reentered observers.
            V2RequireCallbackDeadline();
        }
        private FlowCommittedPhase V2Phase(FlowPhaseCheckpoint receipt)
        {
            var parent = _acceptedV2;
            var phase = new FlowCommittedPhase(V2Child.header.runId,
                parent.suite.operationId, V2Record.instanceId, receipt.occurrenceId, receipt.ticketId, receipt.phaseKey,
                (FlowPhasePurpose)Enum.Parse(typeof(FlowPhasePurpose), receipt.purpose), receipt.operation, receipt.payloadJson,
                null, V2Arguments(V2Action), receipt.deadlineUtcMs, effect => {
                    var scope = V2RequireWritable(parent.activeChild.header.runId, receipt.occurrenceId);
                    if (scope.Purpose != "CommittedPhase" || scope.ActiveTicket != receipt.ticketId || scope.AfterObservation != null)
                        throw new InvalidOperationException("FLOW_PHASE_OBSERVATION_CALLBACK_FORBIDDEN");
                    scope.AfterObservation = effect;
                });
            // Freeze the context's dependencies now; a retained phase must never read a later plan or owner cache.
            phase.SetContextFactory(V2ContextFactory(parent));
            if (phase.Purpose == FlowPhasePurpose.Business && V2Occurrence.phase == "Normal")
                phase.ExpectedBusinessErrorCodes = V2CaseDefinition.ExpectedErrorCodes;
            if (_v2Step is IFlowObjectStep) phase.StepContext = V2ObjectContext();
            return phase;
        }

        private void V2TickAction()
        {
            try { V2TickActionCore(); }
            catch (V2CallbackDeadlineException) { V2TimeoutAction(); }
        }

        private void V2TimeoutAction()
        {
            var record = V2Record;
            if (V2Child.header.finallyDeadlineUtcMs > 0 && _clock() >= V2Child.header.finallyDeadlineUtcMs)
            { V2FreezeSafety("FLOW_FINALLY_TIMEOUT"); return; }
            if (record.stage == "Cleaning" || record.stage == "ResourceCleaning")
                V2FailAction("STEP_CLEANUP_TIMEOUT", FlowStepStatus.TimedOut, cleanup: true);
            else V2FailAction(V2Occurrence.phase == "Normal" && V2CaseDefinition.FinallyTimeoutMs > 0 && _clock() >= V2NormalDeadline
                ? "FLOW_CASE_TIMEOUT" : "STEP_TIMEOUT", FlowStepStatus.TimedOut, beforeExecute: record.startedAtUtcMs == 0);
        }

        private void V2TickActionCore()
        {
            var record = V2Record;
            var action = V2Action;
            if (_clock() >= V2CurrentDeadline)
            {
                V2TimeoutAction();
                return;
            }
            if ((_acceptedV2.suite.cancelRequested || V2Child.header.cancelRequested) && V2Occurrence.phase == "Normal" && record.stage != "Cleaning")
            { V2FailAction("STEP_CANCELED", FlowStepStatus.Canceled, beforeExecute: record.startedAtUtcMs == 0); return; }
            // 在消费 Execute/phase receipt 前等待；恢复与 Cleanup 同样保留原 occurrence 和时限。
            try { if (V2WaitForAdmission(_v2StepOccurrence != record.instanceId, _v2RestoreNeeded)) return; }
            catch (InvalidOperationException error) when (error.Message == "STEP_EDITOR_COMPILE_FAILED" && V2FinalEditModeExit(_v2Plan, _acceptedV2) != null)
            {
                V2ObserveFinalEditModeExit(action);
                return;
            }
            catch (InvalidOperationException error) when (error.Message == "STEP_MODE_NOT_SUPPORTED" && record.stage == "Pending" && !_v2RestoreNeeded)
            {
                // Mode refusal before the first callback belongs to the Case, including early-failure Finally.
                V2FailAction(error.Message, FlowStepStatus.Failed, beforeExecute: true, error: error); return;
            }
            if (_v2StepOccurrence != record.instanceId)
            {
                var registry = V2VerifyActionRegistration(action, out _v2FieldLimits);
                using var fieldLimits = _v2FieldLimits.Enter();
                var created = registry.Create(action.StepId);
                if (!(created is IFlowPhasedStep phased)) throw new InvalidOperationException("FLOW_V2_FACTORY_PROTOCOL_MISMATCH");
                _v2Step = phased; _v2StepOccurrence = record.instanceId;
                _v2NextPoll = 0;
            }
            if (_v2RestoreNeeded) { V2RestoreAction(); return; }
            if (record.stage == "Pending")
            {
                V2RequireAdmission(true);
                var candidate = FlowExecutionDraft.Create(_acceptedV2);
                var child = candidate.activeChild;
                var target = child.header.steps[child.header.cursor];
                var coordinate = V2Occurrence.loopAncestry.LastOrDefault();
                var scope = new FlowPredicateScope(child.header.runId, child.control.selectionId, child.control.caseId, child.control.caseActivationId,
                    coordinate?.nodeId ?? "", coordinate?.activationId ?? "", coordinate?.iteration ?? -1);
                var bound = V2BindingEvaluator.ResolveActionBindings(_v2Plan, action.NodeId, scope,
                    new FlowAcceptedOutputResolver(_v2Plan, _acceptedV2, child.header.cursor));
                if (!bound.Ok) { V2FailAction(bound.ErrorCode, FlowStepStatus.Failed, beforeExecute: true, error: bound.Exception); return; }
                if (!V2ValidateActionArguments(bound)) return;
                V2FreezeActionInputs(target, bound);
                target.startedAtUtcMs = _clock(); target.stage = "Executing";
                if (!string.IsNullOrEmpty(child.header.captureSessionId) && !child.header.captureStopVerified)
                    V2MarkStepStart(child.header, target.instanceId);
                child.actionRuntime.Single(item => item.recordIndex == child.header.cursor).executeDispatched = true;
                if (action.Gizmos != null)
                {
                    string payload = "{\"scene\":" + (action.Gizmos.Scene ? "true" : "false")
                        + ",\"game\":" + (action.Gizmos.Game ? "true" : "false") + ",\"enabled\":true}";
                    V2ProposeResource(new V2CallbackDraft { Parent = candidate, RecordIndex = child.header.cursor,
                        Purpose = "FrameworkPrepare", Writable = true }, FlowNativeResourceKind.Gizmos, "action", payload);
                }
                QueueV2Parent(candidate, "ExecuteIntent", V2CurrentDeadline, () => {
                    _v2ExecuteReady = record.instanceId;
                    V2Verbose(V2Child.header, V2Record, "step.started");
                });
                return;
            }
            if (record.stage == "Executing" && _v2ExecuteReady == record.instanceId)
            {
                _v2ExecuteReady = null; // Consumed before callback/reentrancy, never replayed.
                var result = V2Invoke("Execute", true, (run, instance, context, arguments) => {
                    _v2Step.Execute(run, instance, context, arguments); return ""; }, claim: true,
                    objectCallback: context => { ((IFlowObjectStep)_v2Step).Execute(context); return ""; });
                result.Candidate.activeChild.actionRuntime.Single(item => item.recordIndex == V2Child.header.cursor).executeObserved = true;
                if (result.Error != null) V2ApplyFailure(result.Candidate, "STEP_EXECUTE_EXCEPTION", FlowStepStatus.Failed, result.Error, businessCallback: true);
                QueueV2Parent(result.Candidate, "ExecuteObservation", V2PersistenceDeadline(result.Candidate), evidenceOnly: true);
                return;
            }
            var pendingPhase = V2Child.phaseReceipts.FirstOrDefault(item => item.occurrenceId == record.instanceId && item.state == "IntentCommitted"
                && (record.stage == "Executing" && item.purpose == "Business" || record.stage == "Cleaning" && item.purpose != "Business"));
            if (record.stage == "Executing" && _v2Step is IFlowStepPresentation view && view.WaitingForPresentation) return;
            if (pendingPhase != null)
            {
                if (_clock() >= pendingPhase.deadlineUtcMs) { V2FailAction("STEP_TIMEOUT", FlowStepStatus.TimedOut); return; }
                var result = V2Invoke("CommittedPhase", true, (run, instance, context, arguments) => {
                    _v2Step.ExecuteCommittedPhase(V2Phase(pendingPhase)); return ""; }, pendingPhase.ticketId, claim: true);
                var receipt = result.Candidate.activeChild.phaseReceipts.Single(item => item.ticketId == pendingPhase.ticketId);
                receipt.state = result.Error == null ? "Observed" : "Unknown";
                if (result.Error != null) V2ApplyFailure(result.Candidate, "STEP_COMMITTED_PHASE_EXCEPTION", FlowStepStatus.Failed, result.Error,
                    cleanup: pendingPhase.purpose != "Business" || record.stage == "Cleaning", businessCallback: pendingPhase.purpose == "Business");
                QueueV2Parent(result.Candidate, "PhaseObservation", V2PersistenceDeadline(result.Candidate), () => {
                    if (result.AfterObservation == null) return;
                    // The original worker and Session fence are verified before a mode change can reload the domain.
                    // This delegate belongs only to this adoption; restore never reconstructs or dispatches it.
                    var observed = V2Invoke("ObservedPhaseEffect", false, (run, instance, context, arguments) => {
                        result.AfterObservation(); return "";
                    });
                    if (observed.Error != null) throw observed.Error;
                }, evidenceOnly: true);
                return;
            }
            if (record.stage == "Cleaning" && _v2ScreenshotEndReady == record.instanceId)
            {
                _v2ScreenshotEndReady = null; // Accepted Poll adoption only; never reconstructed after Reload.
                var screenshot = V2Invoke("OptionalScreenshot", true, (run, instance, context, arguments) => {
                    V2SubmitScreenshot(_v2Callback, "end"); return "";
                }, claim: true);
                if (screenshot.Error != null) V2ReportWarning("Flow", "Optional screenshot: " + screenshot.Error, record.instanceId);
                QueueV2Parent(screenshot.Candidate, "OptionalScreenshotObservation", V2PersistenceDeadline(screenshot.Candidate), evidenceOnly: true);
                return;
            }
            if (record.stage == "Cleaning" && _v2CancelReady == record.instanceId)
            {
                _v2CancelReady = null;
                var canceled = V2Invoke("Cancel", true, (run, instance, context, arguments) => {
                    _v2Step.Cancel(run, instance, context, arguments); return ""; }, claim: true,
                    objectCallback: context => { ((IFlowObjectStep)_v2Step).Cancel(context); return ""; });
                canceled.Candidate.activeChild.actionRuntime.Single(item => item.recordIndex == V2Child.header.cursor).cancelObserved = true;
                if (canceled.Error != null) V2ApplyFailure(canceled.Candidate, "STEP_CANCEL_EXCEPTION", FlowStepStatus.Failed, canceled.Error, cleanup: true);
                QueueV2Parent(canceled.Candidate, "CancelObservation", V2PersistenceDeadline(canceled.Candidate), evidenceOnly: true);
                return;
            }
            if (record.stage == "Cleaning" && record.error != null && !record.cancelSent)
            {
                // The machine-readable failure is already accepted before diagnostic code runs.
                var diagnostic = V2Invoke("GetError", false, (run, instance, context, arguments) =>
                    _v2Step.GetError(run, instance, context, record.error.code, arguments),
                    objectCallback: context => ((IFlowObjectStep)_v2Step).GetError(context, record.error.code));
                var candidate = diagnostic.Candidate;
                if (diagnostic.Error == null)
                {
                    try
                    {
                        var details = FlowStepCallbackCodec.Error(diagnostic.Json, record.error.code);
                        var original = candidate.activeChild.header.steps[candidate.activeChild.header.cursor].error;
                        // The default code-only GetError response adds no evidence to the accepted failure.
                        // Keep its original exception message and stack instead of replacing them with empty details.
                        if (!string.Equals(details.message, original.code, StringComparison.Ordinal)
                            || !string.IsNullOrEmpty(details.diagnostic))
                        {
                            original.message = details.message; original.diagnostic = details.diagnostic;
                        }
                    }
                    catch (Exception error) { _host.ReportDiagnosticFailure(error); }
                }
                else _host.ReportDiagnosticFailure(diagnostic.Error);
                candidate.activeChild.header.steps[candidate.activeChild.header.cursor].cancelSent = true;
                candidate.activeChild.actionRuntime.Single(item => item.recordIndex == candidate.activeChild.header.cursor).cancelDispatched = true;
                QueueV2Parent(candidate, "CancelIntent", V2CurrentDeadline, () => _v2CancelReady = record.instanceId, evidenceOnly: true);
                return;
            }
            if (_clock() < _v2NextPoll) return;
            _v2NextPoll = checked(_clock() + action.PollIntervalMs);
            if (_v2Performance.Enabled) _v2PerformancePollDue = _v2Performance.Timestamp()
                + action.PollIntervalMs * System.Diagnostics.Stopwatch.Frequency / 1000;
            if (record.stage == "Executing" && _v2Step is IFlowPhaseContinuationStep continuation
                && V2Runtime.plannedObservationRevision < V2Runtime.observationRevision)
            {
                var previous = V2Child.phaseReceipts.LastOrDefault(item => item.occurrenceId == record.instanceId && item.state == "Observed");
                if (previous != null)
                {
                    var planning = V2Invoke("PlanNextPhase", true, (run, instance, context, arguments) => {
                        continuation.PlanNextPhase(new FlowPhaseContinuation(V2Phase(previous), context, arguments, V2Runtime.observationRevision)); return ""; });
                    planning.Candidate.activeChild.actionRuntime.Single(item => item.recordIndex == planning.Candidate.activeChild.header.cursor)
                        .plannedObservationRevision = V2Runtime.observationRevision;
                    if (planning.Error != null) V2ApplyFailure(planning.Candidate, "STEP_PHASE_PLANNING_EXCEPTION", FlowStepStatus.Failed, planning.Error);
                    QueueV2Parent(planning.Candidate, "PhasePlanning", V2PersistenceDeadline(planning.Candidate));
                    return;
                }
            }
            bool screenshotEnd = false;
            bool cleaning = record.stage == "Cleaning";
            var observed = V2Invoke(cleaning ? "Cleanup" : "Poll", cleaning, cleaning ? _v2Step.Cleanup : _v2Step.Poll,
                objectCallback: context => cleaning ? ((IFlowObjectStep)_v2Step).Cleanup(context) : ((IFlowObjectStep)_v2Step).Poll(context));
            var draftRecord = observed.Candidate.activeChild.header.steps[observed.Candidate.activeChild.header.cursor];
            observed.Candidate.activeChild.actionRuntime.Single(item => item.recordIndex == observed.Candidate.activeChild.header.cursor).observationRevision++;
            try
            {
                if (observed.Error != null) throw observed.Error;
                var result = FlowStepCallbackCodec.Result(observed.Json, cleaning);
                if (result.status != FlowStepStatus.Running)
                {
                    if (cleaning)
                    {
                        if (result.status != FlowStepStatus.Succeeded && result.status != FlowStepStatus.SucceededWithWarnings)
                            V2ApplyFailure(observed.Candidate, result.errorCode, FlowStepStatus.Failed, cleanup: true);
                        else if (!observed.Candidate.activeChild.phaseReceipts.Any(item => item.occurrenceId == record.instanceId && item.state == "IntentCommitted"))
                            V2CompleteAction(observed.Candidate, result.status == FlowStepStatus.SucceededWithWarnings);
                    }
                    else if (result.status == FlowStepStatus.Succeeded || result.status == FlowStepStatus.SucceededWithWarnings
                        || result.status == FlowStepStatus.Skipped && action.AllowSkipped)
                    {
                        draftRecord.outcome = result.status; draftRecord.stage = "Cleaning"; draftRecord.cleanupState = "Pending";
                        draftRecord.cleanupStartedAtUtcMs = _clock(); _v2NextPoll = 0;
                        screenshotEnd = result.status != FlowStepStatus.Skipped && V2ScreenshotEligible();
                        if (screenshotEnd) V2ScreenshotReceipt(draftRecord, "end", FlowJsonCodec.ParseObject("{\"status\":\"unknown\",\"reason\":\"intentCommitted\"}"));
                    }
                    else
                    {
                        draftRecord.reportedBusinessFailure = result.status == FlowStepStatus.Failed && !string.IsNullOrWhiteSpace(result.errorCode);
                        V2ApplyFailure(observed.Candidate, result.status == FlowStepStatus.Skipped ? "STEP_SKIP_NOT_ALLOWED" : result.errorCode,
                            result.status == FlowStepStatus.Skipped ? FlowStepStatus.Failed : result.status, businessCallback: draftRecord.reportedBusinessFailure);
                    }
                }
            }
            catch (Exception error) { V2ApplyFailure(observed.Candidate, cleaning ? "STEP_CLEANUP_EXCEPTION" : "STEP_POLL_EXCEPTION", FlowStepStatus.Failed, error, cleaning, businessCallback: !cleaning); }
            QueueV2Parent(observed.Candidate, cleaning ? "CleanupObservation" : "PollObservation", V2PersistenceDeadline(observed.Candidate),
                () => { if (screenshotEnd) _v2ScreenshotEndReady = record.instanceId; }, evidenceOnly: true);
        }

        private void V2ObserveFinalEditModeExit(FlowAction action)
        {
            string refusal = V2Host.CheckAcceptedObservationAdmission(this, _v2Plan);
            if (!string.IsNullOrEmpty(refusal)) throw new InvalidOperationException(refusal);
            var registry = V2VerifyActionRegistration(action, out var limits);
            using var fieldLimits = limits.Enter();
            var candidate = FlowExecutionDraft.Create(_acceptedV2);
            var child = candidate.activeChild;
            var record = child.header.steps[child.header.cursor];
            var exit = child.phaseReceipts.Single(item => item.occurrenceId == record.instanceId && item.operation == "editor.mode.exitPlay");
            string diagnostic = "STEP_EDITOR_COMPILE_FAILED";
            try
            {
                var observer = (IFlowFinalEditModeObservation)registry.Create(action.StepId);
                observer.VerifyExit(exit.payloadJson, out diagnostic);
                if (record.stage == "Executing") record.outcome = FlowStepStatus.Succeeded;
                if (record.cleanupStartedAtUtcMs == 0) record.cleanupStartedAtUtcMs = _clock();
                V2CompleteAction(candidate, false);
            }
            catch (Exception error)
            {
                V2ApplyFailure(candidate, "STEP_EDIT_MODE_EXIT_UNVERIFIED", FlowStepStatus.Failed, error);
            }
            var checkpoint = FlowJsonCodec.ParseObject(record.checkpointJson);
            FlowJsonCodec.SetProperty(checkpoint, "exitCompilationDiagnostic", FlowEvidenceJson.Text(diagnostic));
            record.checkpointJson = FlowCanonicalJson.Write(checkpoint);
            QueueV2Parent(candidate, "FinalExitObservation", V2PersistenceDeadline(candidate), evidenceOnly: true);
        }

        private void V2FailAction(string code, FlowStepStatus status, bool cleanup = false, bool beforeExecute = false, Exception error = null, bool alreadyReported = false)
        {
            var candidate = FlowExecutionDraft.Create(_acceptedV2);
            V2ApplyFailure(candidate, code, status, error, cleanup, beforeExecute, alreadyReported: alreadyReported);
            QueueV2Parent(candidate, "ActionFailure", V2PersistenceDeadline(candidate), evidenceOnly: true);
        }
        private void V2ApplyFailure(FlowSuiteCheckpointV2 candidate, string code, FlowStepStatus status,
            Exception error = null, bool cleanup = false, bool beforeExecute = false, string failureMessage = null, bool alreadyReported = false, bool synthetic = false,
            bool businessCallback = false)
        {
            if (_v2StepOccurrence == candidate.activeChild.header.steps[candidate.activeChild.header.cursor].instanceId)
                (_v2Step as IFlowStepPresentation)?.ReleasePresentation();
            if (error is IFlowStepFailure declared && !string.IsNullOrWhiteSpace(declared.Code)) code = declared.Code;
            if (string.IsNullOrWhiteSpace(code)) code = "STEP_ERROR_CODE_REQUIRED";
            var child = candidate.activeChild;
            var record = child.header.steps[child.header.cursor];
            long now = _clock();
            var details = _v2StepOccurrence == record.instanceId ? _v2Step as IFlowStepFailureDetails : null;
            var original = error ?? details?.OriginalException(code);
            bool timeout = original == null && (code == "STEP_TIMEOUT" || code == "STEP_CLEANUP_TIMEOUT");
            if (timeout) error = new TimeoutException(V2TimeoutDiagnostic(child, record, code, now));
            var failure = details?.ReadFailure(code) ?? new FlowStepError {
                code = code,
                message = failureMessage ?? (original ?? error)?.GetBaseException().Message ?? code, diagnostic = (original ?? error)?.ToString() ?? "" };
            if (status != FlowStepStatus.Canceled)
            {
                string message = failure.code + " occurrence=" + record.instanceId + ": " + failure.message;
                if ((original == null || synthetic) && !string.IsNullOrEmpty(failure.diagnostic)) message += "\n" + failure.diagnostic;
                bool reported = alreadyReported || details?.WasFailureReported(code) == true;
                bool expected = !reported && businessCallback && !cleanup && status == FlowStepStatus.Failed
                    && V2Occurrence.phase == "Normal" && !timeout && failure.code == code
                    && FlowBusinessDiagnostic.Matches(V2CaseDefinition.ExpectedErrorCodes, code, original);
                // Keep the original journal severity even when the ordinary diagnostic is Info.
                V2ReportFailure("Flow", message, original ?? error, record.instanceId, true, synthetic: timeout || synthetic,
                    alreadyReported: reported, code: failure.code,
                    expectedInfo: expected ? FlowBusinessDiagnostic.Message(code, record.instanceId, failure.message) : null);
            }
            record.outcome = status;
            _v2ExecuteReady = null;
            foreach (var phase in child.phaseReceipts.Where(item => item.occurrenceId == record.instanceId
                && item.state == "IntentCommitted" && (item.purpose == "Business" || cleanup || beforeExecute))) phase.state = "Unknown";
            foreach (var resource in child.resourceReceipts.Where(item => item.instanceId == record.instanceId && item.state == "IntentCommitted"
                && (item.operation == "Prepare" || item.operation == "Acquire" || item.operation == "TestExecute"))) resource.state = "Unknown";
            if (record.error == null || string.IsNullOrEmpty(record.error.code)) record.error = failure;
            else if (status != FlowStepStatus.Canceled && record.error.code != failure.code
                && !child.header.secondaryErrors.Any(item => item.code == failure.code && item.message == failure.message))
                child.header.secondaryErrors.Add(failure);
            if (child.header.error == null || string.IsNullOrEmpty(child.header.error.code)) child.header.error = failure;
            if (V2Occurrence.phase == "Normal" && (status != FlowStepStatus.Failed || cleanup
                || V2RunOptions?.ContinueOnStepFailure != true)) V2BeginShutdown(candidate, now);
            bool hardFinally = V2Occurrence.phase == "Finally" && status != FlowStepStatus.Canceled;
            if (hardFinally)
            {
                _v2FinallyRevoked = true;
                foreach (var phase in child.phaseReceipts.Where(item => item.state == "IntentCommitted")) phase.state = "Unknown";
                foreach (var resource in child.resourceReceipts.Where(item => item.kind == "UnityTestRun" && item.state == "IntentCommitted"))
                { resource.state = "Unknown"; resource.verified = false; }
                if (record.cleanupStartedAtUtcMs == 0) record.cleanupStartedAtUtcMs = now;
                record.stage = "Completed"; record.finishedAtUtcMs = now; record.cleanupState = "SkippedByFinallyFailure";
                child.header.finallyFailureAtUtcMs = now;
                V2FreezeFixtureGroups(candidate, code);
                child.header.finallyCleanupDeadlineUtcMs = V2Deadline(record.cleanupStartedAtUtcMs, V2Action.CleanupTimeoutMs, V2CleanupDeadlineCap(child.header));
                child.header.finalizationDeadlineUtcMs = V2FailureReportDeadline(now, child.header.finallyCleanupDeadlineUtcMs, child.header.caseDeadlineUtcMs);
                child.header.finishedAtUtcMs = now; child.header.status = status == FlowStepStatus.TimedOut ? "TimedOut" : "Failed";
                child.header.terminal = true; child.header.cleanupPending = true; child.header.stage = "ResourceReleasing";
                child.header.cleanupOutcome = "Pending"; child.header.evidenceOutcome = "Unverified";
                child.header.unresolvedResources = child.resourceReceipts.Where(item => !item.verified).Select(item => item.resourceId).ToArray();
                var control = FlowControlStorageMapper.FromCheckpoint(_v2Plan, child.control);
                var frozen = new FlowControlReducer(_v2Plan).Reduce(control, new FlowControlFacts(control.Revision,
                    hardFinallyFailureOccurrenceId: record.instanceId), 0);
                if (frozen.Effect != FlowControlEffectKind.Abandoned) throw new InvalidDataException("FLOW_V2_FINALLY_FREEZE_FAILED");
                child.control = FlowControlStorageMapper.ToCheckpoint(_v2Plan, frozen.State);
                _v2Step = null; _v2ExecuteReady = null; _v2CancelReady = null;
                V2CloseLogInterval(candidate, child.header.cursor);
                return;
            }
            if (cleanup || beforeExecute)
            {
                record.cleanupState = beforeExecute ? "NotRequired" : "Unresolved";
                record.stage = "Completed"; record.finishedAtUtcMs = now;
                V2CloseLogInterval(candidate, child.header.cursor);
                return;
            }
            record.stage = "Cleaning"; record.cleanupState = "Pending";
            if (record.cleanupStartedAtUtcMs == 0) record.cleanupStartedAtUtcMs = now;
            _v2NextPoll = 0;
        }

        private string V2TimeoutDiagnostic(FlowRunCheckpointV2 child, FlowStepRecord record, string code, long now)
        {
            var detail = new StringBuilder(code).Append(": occurrence=").Append(record.instanceId)
                .Append(" stage=").Append(record.stage).Append(" observedAtUtcMs=").Append(now)
                .Append(" deadlineUtcMs=").Append(V2CurrentDeadline)
                .Append(" admissionElapsedMs=").Append(record.admissionStartedAtUtcMs > 0 ? Math.Max(0, now - record.admissionStartedAtUtcMs) : -1)
                .Append(" executionElapsedMs=").Append(record.startedAtUtcMs > 0 ? Math.Max(0, now - record.startedAtUtcMs) : -1)
                .Append(" cleanupElapsedMs=").Append(record.cleanupStartedAtUtcMs > 0 ? Math.Max(0, now - record.cleanupStartedAtUtcMs) : -1);
            var resources = child.resourceReceipts.Where(item => item.instanceId == record.instanceId).ToArray();
            detail.Append(" resources=").Append(resources.Length);
            foreach (var resource in resources.Take(8))
            {
                detail.Append("\nresourceId=").Append(resource.resourceId).Append(" kind=").Append(resource.kind)
                    .Append(" operation=").Append(resource.operation).Append(" state=").Append(resource.state)
                    .Append(" deadlineUtcMs=").Append(resource.deadlineUtcMs);
                if (resource.kind != "Snapshot") continue;
                try
                {
                    string job = V2Fact(resource.ownedFactsJson, "jobJson");
                    if (string.IsNullOrEmpty(job)) continue;
                    detail.Append(" nativePhase=").Append(V2Fact(job, "phase"))
                        .Append(" nativeStartedAtUtcMs=").Append(V2Fact(job, "startedAtUtcMs"))
                        .Append(" nativeEndedAtUtcMs=").Append(V2Fact(job, "endedAtUtcMs"))
                        .Append(" persistenceStatus=").Append(V2Fact(job, "persistenceStatus"));
                }
                catch (Exception error)
                {
                    // Diagnostics cannot replace the original timeout or disclose ownership facts.
                    detail.Append(" nativeTimingUnavailable=").Append(error.GetType().Name);
                }
            }
            if (resources.Length > 8) detail.Append("\nresourcesTruncated=true");
            return detail.ToString();
        }

        private void V2CompleteAction(FlowSuiteCheckpointV2 candidate, bool warning)
        {
            var child = candidate.activeChild;
            var record = child.header.steps[child.header.cursor];
            record.cleanupState = "Verified";
            if (warning && record.outcome == FlowStepStatus.Succeeded) record.outcome = FlowStepStatus.SucceededWithWarnings;
            record.stage = "ResourceCleaning";
            if (!child.resourceReceipts.Any(item => item.recordIndex == child.header.cursor && !item.verified
                && (item.kind == "Snapshot" || item.kind == "Gizmos")))
            {
                record.stage = "Completed"; record.finishedAtUtcMs = _clock(); V2CommitRecordOutputs(record);
                V2CloseLogInterval(candidate, child.header.cursor);
            }
        }

        private void V2CommitRecordOutputs(FlowStepRecord record)
        {
            if (record.cleanupState != "Verified" || record.stage != "Completed"
                || record.outcome != FlowStepStatus.Succeeded && record.outcome != FlowStepStatus.SucceededWithWarnings) return;
            var pending = FlowJsonCodec.ParseObject(record.pendingOutputsJson);
            var metadata = FlowCompiledPlanReader.ReadActionMetadata(V2Action);
            if (metadata != null) FlowJsonSchema.Validate(pending, FlowJsonSchema.Parse(metadata.outputSchema), V2Action.StepId + ".output");
            record.outputsJson = FlowCanonicalJson.Write(pending); record.outputsSha256 = FlowExecutionJournal.IsJournal(_acceptedV2.storageFormatVersion) ? "" : InputEvidenceHash(record.outputsJson);
            record.outputsCommitted = true;
        }

        private void V2RestoreAction()
        {
            var result = V2Invoke("Restore", false, _v2Step.Restore,
                objectCallback: context => ((IFlowObjectStep)_v2Step).Restore(context));
            string code = "";
            bool restored = false;
            try { restored = result.Error == null && FlowStepCallbackCodec.Restore(result.Json, out code) == "Restored"; }
            catch (Exception error) { result.Error = error; }
            _v2RestoreNeeded = false;
            if (!restored) V2ApplyFailure(result.Candidate, string.IsNullOrEmpty(code) ? "STEP_RESTORE_FAILED" : code,
                FlowStepStatus.Failed, result.Error, cleanup: true);
            else result.Candidate.activeChild.actionRuntime.Single(item => item.recordIndex == result.Candidate.activeChild.header.cursor).restoreObserved = true;
            QueueV2Parent(result.Candidate, "RestoreObservation", V2PersistenceDeadline(result.Candidate), evidenceOnly: true);
        }

        private void V2WriteCheckpoint(string runId, string instanceId, string json)
        {
            var scope = V2RequireWritable(runId, instanceId);
            FlowJsonCodec.ParseObject(json); scope.Record.checkpointJson = json; scope.Changed = true;
        }
        private void V2WriteShared(string runId, string instanceId, string key, string json)
        {
            V2RequireWritable(runId, instanceId);
            V2WriteObjectShared(runId, key, V2Object(json));
        }
        private void V2PublishOutput(string runId, string instanceId, string key, string json)
        {
            V2RequireWritable(runId, instanceId);
            V2PublishObject(runId, instanceId, key, V2Object(json));
        }
    }
}
