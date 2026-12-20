using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    public sealed partial class FlowStepExecutor : IFlowFailureSnapshotSource, IFlowCallbackDiagnosticContext
    {
        // These are never assigned to the mutable v1 _run/_suite. Only exact parent adoption
        // may replace the single accepted v2 graph; callback/storage drafts remain detached.
        private FlowSuiteCheckpointV2 _acceptedV2;
        private FlowPlan _v2Plan;
        private FlowStartReceipt _v2StartReceipt;
        private IFlowPhasedStep _currentV2Step;
        private IFlowPhasedStep _v2Step
        {
            get => _currentV2Step;
            set
            {
                if (ReferenceEquals(_currentV2Step, value)) return;
                (_currentV2Step as IFlowStepPresentation)?.ReleasePresentation();
                _currentV2Step = value;
            }
        }
        private FlowFieldLimits _v2FieldLimits = FlowFieldLimits.Legacy;
        private string _v2StepOccurrence;
        private string _v2ExecuteReady, _v2CancelReady;
        private bool _v2RestoreNeeded;
        private int _v2TickQuota;
        private long _v2NextPoll;
        private bool _v2SafetyStop;
        private bool _v2FinallyRevoked;
        private string _v2SafetyCode;
        private long _v2SafetyRequestedAt, _v2SafetyDeadline, _v2SafetyReportDeadline;
        private const long V2BoundedReportIoMs = 5000;
        private long V2ReportIoMs => _v2Plan?.ReportTimeoutMs > 0 ? _v2Plan.ReportTimeoutMs : V2BoundedReportIoMs;
        private long V2FailureReportDeadline(long failureAt, long cleanupDeadline, long caseDeadline) =>
            Math.Min(caseDeadline, checked(Math.Max(failureAt, cleanupDeadline) + V2ReportIoMs));
        public bool IsV2Execution => _v2Plan != null || _acceptedV2 != null || (_v2StartReceipt != null && _run == null && _suite == null);
        private bool V2Active => IsV2Execution && (_acceptedV2 == null || !_acceptedV2.suite.terminal);
        public FlowStartReceipt StartReceipt => _v2StartReceipt;
        public FlowExecutorFailureSnapshot ReadFailureSnapshot()
        {
            RequireOwnerThread();
            if (!_suiteRecoveryFailed) return null;
            var fence = _suiteStorageWork?.restoreV2?.Fence ?? _suiteStorageWork?.v2?.Fence ?? _v2LastFence;
            return new FlowExecutorFailureSnapshot {
                suiteRunId = fence?.suiteRunId ?? _v2StartReceipt?.SuiteRunId ?? "",
                operationId = fence?.operationId ?? _v2StartReceipt?.OperationId ?? "",
                commitId = fence?.commitId ?? _v2StartReceipt?.CommitId ?? "",
                storagePhase = fence?.storagePhase ?? _suiteStorageWork?.phase ?? "",
                errorCode = fence?.errorCode ?? _suiteRecoveryError ?? "",
                detail = fence?.detail ?? "",
                reportDirectory = _acceptedV2?.suite.reportDirectory ?? ""
            };
        }
        private IFlowV2ExecutorHost V2Host => _host as IFlowV2ExecutorHost
            ?? throw new InvalidOperationException("FLOW_V2_HOST_REQUIRED");
        private FlowRunCheckpointV2 V2Child => _acceptedV2?.activeChild;
        private FlowStepRecord V2Record => V2Child != null && V2Child.header.cursor < V2Child.header.steps.Count
            ? V2Child.header.steps[V2Child.header.cursor] : null;
        private FlowOccurrenceCheckpoint V2Occurrence => V2Record == null ? null
            : V2Child.occurrences.Single(item => item.recordIndex == V2Child.header.cursor);
        private FlowAction V2Action => V2Occurrence == null ? null : (FlowAction)V2FindNode(V2Occurrence.nodeId);
        private FlowActionRuntimeCheckpoint V2Runtime => V2Record == null ? null
            : V2Child.actionRuntime.Single(item => item.recordIndex == V2Child.header.cursor);
        private long V2LoopDeadline => V2Child?.control?.frames?.Where(item => item.loopDeadlineUtcMs > 0)
            .Select(item => item.loopDeadlineUtcMs).DefaultIfEmpty(long.MaxValue).Min() ?? long.MaxValue;
        private static bool V2ControlFinallyFault(FlowRunCheckpointV2 child) => child?.control?.storageFormatVersion >= FlowLoopSemantics.ExtendedControlFormatVersion
            && child.control.phase == "Abandoned" && child.control.abandonments.LastOrDefault()?.phase == "Finally";
        private long V2CurrentDeadline => V2Record == null ? _acceptedV2?.suite.deadlineUtcMs ?? 0
            : V2Record.cleanupStartedAtUtcMs > 0 ? V2Deadline(V2Record.cleanupStartedAtUtcMs, V2Action.CleanupTimeoutMs, V2CleanupDeadlineCap(V2Child.header))
            : Math.Min(V2LoopDeadline, V2Deadline(V2Record.admissionStartedAtUtcMs, V2Action.TimeoutMs, V2Occurrence.phase == "Normal" ? V2NormalDeadline : V2BusinessDeadline));
        private static long V2Deadline(long origin, long budget, long cap) => Math.Min(cap, checked(origin + budget));

        public FlowStartReceipt StartAccepted(FlowAcceptedPlanCheckpoint acceptedPlan, string operationId)
            => StartAcceptedCore(acceptedPlan, operationId, null, null);

        public FlowStartReceipt StartAccepted(FlowAcceptedPlanCheckpoint acceptedPlan, string operationId,
            string initialCommandId, FlowControlCommandKind initialControl)
        {
            if (string.IsNullOrWhiteSpace(initialCommandId) || initialCommandId.Length > 128
                || !Enum.IsDefined(typeof(FlowControlCommandKind), initialControl))
                throw new ArgumentException("FLOW_V2_CONTROL_INVALID");
            return StartAcceptedCore(acceptedPlan, operationId, initialCommandId, initialControl);
        }

        private FlowStartReceipt StartAcceptedCore(FlowAcceptedPlanCheckpoint acceptedPlan, string operationId,
            string initialCommandId, FlowControlCommandKind? initialControl)
        {
            RequireControlEntry(); RequireExecutionEligibility();
            RestoreSourceBatch();
            if (_sourceBatchFault) throw new InvalidOperationException("FLOW_SOURCE_BATCH_CHECKPOINT_UNVERIFIED");
            if (Busy) throw new InvalidOperationException("STEP_EXECUTOR_BUSY");
            if (string.IsNullOrWhiteSpace(operationId)) throw new ArgumentException("Operation identity required.", nameof(operationId));
            var predecessor = CaptureHandoffPredecessor();
            var artifact = CopyGraph(acceptedPlan ?? throw new ArgumentNullException(nameof(acceptedPlan)));
            var decoded = new FlowCompiledPlanReader().Read(artifact.canonicalJson, artifact.hashFormat, artifact.sha256,
                artifact.sourceJson, artifact.sourceMapJson);
            if (!decoded.Ok) throw new InvalidDataException("FLOW_V2_ACCEPTED_PLAN_INVALID", decoded.Exception);
            // Definition-only contracts cannot acquire runtime authority. Provider admission remains a host fact.
            bool fixtures = decoded.Plan.Suite.FixtureGroups.Count != 0;
            if (decoded.Plan.Suite.FixtureGroups.Any(group => group.DefinitionContractVersion != FlowFixtureGroup.RuntimeContractVersion
                || group.LifecyclePolicy == null)) throw new InvalidOperationException("FLOW_FIXTURE_RUNTIME_UNSUPPORTED");
            V2VerifyRegistrations(decoded.Plan);
            FlowSourceCompileDiagnostic diagnostic = null;
            string admission = _sourceBatchStarting && _host is IFlowSourceStartAdmissionHost sourceHost
                ? sourceHost.CheckSourceStartAdmission(this, decoded.Plan, out diagnostic)
                : V2Host.CheckAcceptedPlanAdmission(this, decoded.Plan);
            if (!string.IsNullOrEmpty(admission))
            {
                if (_sourceBatchStarting && admission == FlowSourceCompileDiagnostic.FailureCode)
                    RecordSourceCompileRefusal(_sourceBatch, _sourceBatch.items[_sourceBatch.cursor], diagnostic);
                throw new InvalidOperationException(admission);
            }
            // Capture once after admission, before the first accepted parent write.
            artifact.executionSettingsJson = (_host as IFlowExecutionSettingsHost)?.CaptureExecutionSettingsJson();
            if (!_sourceBatchStarting || _sourceBatch.outputLayoutVersion >= 6)
            {
                var frozenSettings = FlowJsonCodec.ParseObject(artifact.executionSettingsJson ?? "{}");
                bool detailed = _sourceBatchStarting ? _sourceBatch.performanceDetails
                    : FlowJsonSchema.Property(frozenSettings, "flowPerformanceDetails")?.Value == "true";
                FlowJsonCodec.SetProperty(frozenSettings, "flowPerformanceDetails", FlowEvidenceJson.Boolean(detailed));
                if (!_sourceBatchStarting || _sourceBatch.outputLayoutVersion >= FlowRunOutput.TextConsoleBatchLayout)
                    FlowJsonCodec.SetProperty(frozenSettings, "flowConsoleText", FlowEvidenceJson.Boolean(true));
                FlowJsonCodec.SetProperty(frozenSettings, "flowReportTitle", FlowEvidenceJson.Text(FlowRunOutput.ReportTitle(decoded.Plan)));
                FlowJsonCodec.SetProperty(frozenSettings, "flowBatchReport", FlowEvidenceJson.Boolean(_sourceBatchStarting));
                if (_sourceBatchStarting && _sourceBatch.outputLayoutVersion >= FlowRunOutput.SharedBatchLayout)
                {
                    FlowJsonCodec.SetProperty(frozenSettings, "flowReportBatchId", FlowEvidenceJson.Text(_sourceBatch.batchId));
                    FlowJsonCodec.SetProperty(frozenSettings, "flowReportOrdinal", FlowEvidenceJson.Number(_sourceBatch.cursor + 1));
                }
                artifact.executionSettingsJson = FlowCanonicalJson.Write(frozenSettings);
            }
            if (acceptedPlan.omitJUnitForAdmission)
            {
                var settings = FlowJsonCodec.ParseObject(artifact.executionSettingsJson ?? "{}");
                FlowJsonCodec.SetProperty(settings, "flowOmitJUnit", FlowEvidenceJson.Boolean(true));
                artifact.executionSettingsJson = FlowCanonicalJson.Write(settings);
            }
            else if (artifact.executionSettingsJson != null) FlowJsonCodec.ParseObject(artifact.executionSettingsJson);
            long now = _clock();
            string reportRoot = decoded.Plan.ExecutionPolicy == null ? _host.FlowReportsDirectory
                : V2PolicyOutputRoot(_host.ProjectRoot, decoded.Plan.ExecutionPolicy.RunOptions.ReportOutputPath);
            if (!string.IsNullOrWhiteSpace(decoded.Plan.ExecutionPolicy?.RunOptions.ScreenshotPath))
                V2PolicyOutputRoot(_host.ProjectRoot, decoded.Plan.ExecutionPolicy.RunOptions.ScreenshotPath);
            bool legacyBatch = _sourceBatchStarting && _sourceBatch.outputLayoutVersion < 5;
            var suite = new FlowStepSuiteRun {
                logLevel = AcceptedDiagnosticLevel(artifact.executionSettingsJson, decoded.Plan.ExecutionPolicy?.RunOptions).ToString(),
                version = 2, budgetPolicyVersion = fixtures ? FlowFixtureGroup.RuntimeBudgetPolicyVersion : FlowStepSuiteLimits.BudgetPolicyVersion,
                suiteRunId = Guid.NewGuid().ToString("N"), operationId = operationId,
                serviceLifecycleId = _host.ServiceLifecycleId, editorIdentity = _host.EditorIdentity,
                planHash = decoded.Plan.PlanHash, startedAtUtcMs = now,
                deadlineUtcMs = Math.Min(checked(now + decoded.Plan.TotalBudgetMs), _sourceBatchStarting ? SourceBatchExecutionDeadline : long.MaxValue),
                plan = null, acceptanceSnapshot = null, stage = "BetweenCases", status = "Running",
                reportDirectory = legacyBatch ? Path.Combine(reportRoot, "suite-" + Guid.NewGuid().ToString("N"))
                    : _sourceBatchStarting ? _sourceBatch.outputDirectory : reportRoot,
                caseRuns = decoded.Plan.Suite.Selection.Select(selection => new FlowStepSuiteCaseResult {
                    caseId = selection.CaseId, rowId = selection.SelectionId,
                    displayName = string.IsNullOrEmpty(selection.Subtitle)
                        ? decoded.Plan.Cases.First(item => item.CaseId == selection.CaseId).Subtitle is string title && title.Length > 0 ? title : selection.CaseId
                        : selection.Subtitle,
                    caseInstanceId = Guid.NewGuid().ToString("N"), runId = Guid.NewGuid().ToString("N")
                }).ToArray()
            };
            // Bind the original caller credential before the first Session/store dispatch.
            if (_host is IFlowInvocationHost invocationHost)
                invocationHost.BindAcceptedInvocation(this, decoded.Plan, new FlowInvocationIdentity(suite));
            var candidate = new FlowSuiteCheckpointV2 {
                storageFormatVersion = legacyBatch ? 4 : FlowExecutionJournal.Format,
                phaseProtocolVersion = fixtures ? FlowFixtureGroup.RuntimeParentProtocolVersion : 1,
                acceptedPlan = artifact, suite = suite,
                fixtureGroups = fixtures ? decoded.Plan.Suite.FixtureGroups.Select(group => new FlowFixtureGroupCheckpoint {
                    groupId = group.GroupId, state = "NotAcquired", sharedStateJson = group.SharedStateDefaultsJson,
                    runtime = FlowFixtureRuntimeTransitions.Empty()
                }).ToArray() : null,
                pause = InitialPause(initialCommandId, initialControl)
            };
            if (!_sourceBatchStarting) _v2Reports = new FlowReportStream();
            if (predecessor == null) _v2Plan = decoded.Plan;
            _v2Failure = null; _v2SafetyStop = false; _v2FinallyRevoked = false;
            _v2SafetyCode = null; _v2SafetyRequestedAt = _v2SafetyDeadline = _v2SafetyReportDeadline = 0;
            _v2CancelRequested = false;
            _v2StartReceipt = new FlowStartReceipt(FlowStartStatus.PendingAcceptance, suite.suiteRunId, operationId, "");
            QueueV2Parent(candidate, "Acceptance", suite.deadlineUtcMs, () => {
                _v2Plan = decoded.Plan;
                if (predecessor != null) { _suite = null; _run = null; } // Verified successor adoption only.
                _v2StartReceipt = new FlowStartReceipt(FlowStartStatus.Accepted, suite.suiteRunId, operationId, _acceptedV2.commitId);
            }, handoff: predecessor, acceptingPlan: decoded.Plan);
            if (_v2StartReceipt.Status != FlowStartStatus.Unverified)
                _v2StartReceipt = new FlowStartReceipt(FlowStartStatus.PendingAcceptance, suite.suiteRunId, operationId, candidate.commitId);
            return _v2StartReceipt;
        }

        // Initial control is part of this original acceptance parent. No post-start replay or second owner.
        private static FlowPauseCheckpoint InitialPause(string commandId, FlowControlCommandKind? command)
        {
            string grant = command == FlowControlCommandKind.SingleStep ? Guid.NewGuid().ToString("N") : "";
            return new FlowPauseCheckpoint {
                mode = command == FlowControlCommandKind.SingleStep ? "SingleStep"
                    : command == FlowControlCommandKind.Pause ? "Paused" : "Running",
                grantId = grant, grantedOccurrenceId = "",
                commands = command.HasValue ? new[] { new FlowControlCommandCheckpoint {
                    commandId = commandId, kind = command.Value.ToString(), grantId = grant } }
                    : Array.Empty<FlowControlCommandCheckpoint>()
            };
        }

        private void V2VerifyRegistrations(FlowPlan plan)
        {
            foreach (var action in plan.Cases.SelectMany(item => V2Nodes(item.Normal).Concat(V2Nodes(item.Finally))).OfType<FlowAction>())
                V2VerifyActionRegistration(action);
        }
        private void V2VerifyActionRegistration(FlowAction action) => V2VerifyActionRegistration(action, out _);
        private IFlowStepRegistry V2VerifyActionRegistration(FlowAction action, out FlowFieldLimits limits)
        {
                var frozen = FlowCompiledPlanReader.ReadActionMetadata(action);
                limits = FlowFieldLimits.From(frozen);
                var registry = _registry;
                bool registered = registry.TryGet(action.StepId, out var descriptor);
                if (registered && descriptor.metadata?.defaultStringLength > 0 && !limits.Matches(descriptor.metadata.defaultStringLength, descriptor.metadata.defaultArrayItems)
                    && _host is IFlowFieldLimitRegistryHost provider)
                {
                    registry = provider.RegistryFor(limits);
                    registered = registry.TryGet(action.StepId, out descriptor);
                }
                if (!registered || descriptor.typeIdentity != action.TypeIdentity
                    || !Guid.TryParse(descriptor.implementationRevision, out Guid revision) || revision.ToString("D") != action.ImplementationRevision)
                    throw new InvalidOperationException("FLOW_V2_IMPLEMENTATION_CHANGED");
                if (action.PhaseProtocolVersion != 1 || !(registry is IFlowStepPhaseRegistry phases)
                    || !phases.TryGetPhaseProtocolVersion(action.StepId, out int protocol) || protocol != action.PhaseProtocolVersion)
                    throw new InvalidOperationException("FLOW_V2_PHASE_PROTOCOL_REQUIRED");
                if (descriptor.hasMetadata != (frozen != null)
                    || !FlowCompiledPlanReader.MatchesActionMetadata(action, descriptor.hasMetadata ? descriptor.metadata : null))
                    throw new InvalidOperationException("FLOW_V2_METADATA_CHANGED");
                return registry;
        }
        private static IEnumerable<FlowNode> V2Nodes(FlowNode node)
        {
            if (node == null) yield break;
            yield return node;
            if (node is FlowSequence sequence) foreach (var item in sequence.Children) foreach (var child in V2Nodes(item)) yield return child;
            if (node is FlowIf branch)
            {
                foreach (var child in V2Nodes(branch.Then)) yield return child;
                foreach (var child in V2Nodes(branch.Else)) yield return child;
            }
            if (node is FlowBoundedLoop loop)
            {
                foreach (var child in V2Nodes(loop.Probe)) yield return child;
                foreach (var child in V2Nodes(loop.Body)) yield return child;
            }
        }
        private FlowNode V2FindNode(string id) => _v2Plan.Cases.SelectMany(item => V2Nodes(item.Normal).Concat(V2Nodes(item.Finally)))
            .Single(item => item.NodeId == id);
        private void V2RequireAdmission(bool action, bool restoring = false)
        {
            string refusal = V2AdmissionRefusal(action, restoring);
            if (!string.IsNullOrEmpty(refusal)) throw new InvalidOperationException(refusal);
        }
        private bool V2WaitForAdmission(bool action, bool restoring = false)
        {
            string refusal = V2AdmissionRefusal(action, restoring);
            if (V2AdmissionPending(refusal, _v2Plan, _acceptedV2.suite.serviceLifecycleId))
            { _v2PerformanceReasonOverride = "admission/" + refusal; return true; }
            if (!string.IsNullOrEmpty(refusal)) throw new InvalidOperationException(refusal);
            return false;
        }
        private string V2AdmissionRefusal(bool action, bool restoring = false)
        {
            using var measurement = V2Measure("actionAdmission");
            RequireOwnerThread(); RequireExecutionEligibility();
            if (_v2Failure != null || _v2SafetyStop) throw new InvalidOperationException("FLOW_V2_EXECUTION_FROZEN");
            var suite = _acceptedV2?.suite;
            if (suite != null && (suite.serviceLifecycleId != _host.ServiceLifecycleId || suite.editorIdentity != V2MeasuredEditorIdentity()))
                throw new InvalidOperationException("FLOW_V2_OWNER_IDENTITY_CHANGED");
            if (_host.IsCompiling) throw new InvalidOperationException("STEP_COMPILATION_STARTED");
            V2RequireOriginalInvocation();
            return action && V2Action != null
                ? V2Host.CheckAcceptedActionAdmission(this, V2Action, FlowCompiledPlanReader.ReadActionMetadata(V2Action), restoring)
                : V2Host.CheckAcceptedPlanAdmission(this, _v2Plan);
        }

        public FlowControlReceipt RequestControl(string commandId, FlowControlCommandKind command)
        {
            RequireControlEntry(); RequireExecutionEligibility();
            if (_acceptedV2 == null || _acceptedV2.suite.terminal) throw new InvalidOperationException("FLOW_V2_CONTROL_CLOSED");
            if (string.IsNullOrWhiteSpace(commandId) || commandId.Length > 128 || !Enum.IsDefined(typeof(FlowControlCommandKind), command))
                throw new ArgumentException("FLOW_V2_CONTROL_INVALID");
            var prior = _acceptedV2.pause.commands.SingleOrDefault(item => item.commandId == commandId);
            if (prior != null)
            {
                if (prior.kind != command.ToString()) throw new InvalidOperationException("FLOW_V2_COMMAND_ID_CONFLICT");
                return new FlowControlReceipt(commandId, false);
            }
            if (_suiteStorageWork != null) throw new InvalidOperationException("SUITE_STORAGE_OCCUPIED");
            if (_acceptedV2.pause.commands.Length >= 256) throw new InvalidOperationException("FLOW_V2_CONTROL_COMMAND_LIMIT");
            var candidate = FlowExecutionDraft.Create(_acceptedV2);
            var pause = candidate.pause;
            string grant = command == FlowControlCommandKind.SingleStep ? Guid.NewGuid().ToString("N") : "";
            pause.commands = pause.commands.Concat(new[] { new FlowControlCommandCheckpoint {
                commandId = commandId, kind = command.ToString(), grantId = grant } }).ToArray();
            if (command == FlowControlCommandKind.Resume) { pause.mode = "Running"; pause.grantId = ""; pause.grantedOccurrenceId = ""; pause.caseBoundaryStop = false; }
            else if (command == FlowControlCommandKind.Pause) pause.mode = V2Record != null && V2Record.stage != "Completed" ? "PauseRequested" : "Paused";
            else
            {
                if (V2Record != null && V2Record.stage != "Completed" || pause.mode == "SingleStep")
                    throw new InvalidOperationException("FLOW_V2_SINGLESTEP_REQUIRES_SAFE_BOUNDARY");
                pause.mode = "SingleStep"; pause.grantId = grant; pause.grantedOccurrenceId = ""; pause.caseBoundaryStop = false;
            }
            QueueV2Parent(candidate, "Control", _acceptedV2.suite.deadlineUtcMs);
            return new FlowControlReceipt(commandId, true);
        }

        private void TickAcceptedV2()
        {
            if (_acceptedV2 == null || _v2Failure != null || _acceptedV2.suite.terminal || _ticking) return;
            _ticking = true; _v2TickQuota = FlowPlanCompiler.MaxTransitionsPerTick;
            try
            {
                // Exit was dispatched only after its checkpoint was verified. While that
                // original exit waits for deferred compilation, create no new pending writes.
                if (V2CompilationCanWait() && (_host.IsCompiling
                    || V2AdmissionPending(V2Host.CheckAcceptedPlanAdmission(this, _v2Plan), _v2Plan, _acceptedV2.suite.serviceLifecycleId))) return;
                if (V2TickFixtureRestoreReconciliation()) return;
                if (_v2SafetyStop) { V2TickSafetyFrozen(); return; }
                // A control fault has no pending action and no source for a new cleanup allowance.
                // Freeze business/native hydration before this same parent's bounded failure report.
                if (V2ControlFinallyFault(V2Child)) { V2TickCaseFinalization(boundedFailure: true); return; }
                if (V2TickNormalDeadline()) return;
                if (V2TickRestoreReconciliation()) return;
                if (V2TickCaptureHydration()) return;
                if (_v2SafetyStop) { V2TickSafetyFrozen(); return; }
                if (_acceptedV2.suite.serviceLifecycleId != _host.ServiceLifecycleId || _acceptedV2.suite.editorIdentity != V2MeasuredEditorIdentity())
                { V2FreezeSafety("FLOW_V2_OWNER_IDENTITY_CHANGED"); return; }
                if (V2Child?.header.finallyFailureAtUtcMs > 0) { V2TickFinallyFrozen(); return; }
                if (_host.IsCompiling) { V2FreezeSafety("STEP_COMPILATION_STARTED", "主线程轮询（UStatus 已确认编译或编译重载）"); return; }
                if (V2CommitPendingCancel()) return;
                if (V2Child == null) { V2TickCaseBoundary(); return; }
                if (V2Child.header.terminal && V2Child.header.stage == "Completed") { V2ArchiveCase(); return; }
                if (V2Child.header.stage == "Finalizing") { V2TickCaseFinalization(); return; }
                // Safety precedes native progress. A noisy Snapshot cannot postpone cancellation
                // or an original Action deadline by continuously producing observation commits.
                if (V2Record != null && V2Record.stage != "Completed" && V2Child.header.stage != "Finalizing"
                    && (_clock() >= V2CurrentDeadline || (V2Child.header.cancelRequested || _acceptedV2.suite.cancelRequested)
                        && V2Occurrence.phase == "Normal" && V2Record.stage != "Cleaning" && V2Record.stage != "ResourceCleaning"))
                { V2TickAction(); return; }
                if (V2TickResources()) return;
                if (V2UnityTestTransitionPending()) return; // No new Step callback while the owned Runner changes mode.
                var control = FlowControlStorageMapper.FromCheckpoint(_v2Plan, V2Child.control);
                if (V2Record != null && V2Record.stage != "Completed") { V2TickAction(); return; }
                if (!string.IsNullOrEmpty(control.PendingOccurrenceId))
                {
                    if (V2TickFailurePolicy(control)) return;
                    var record = V2Record ?? throw new InvalidDataException("FLOW_V2_PENDING_RECORD_MISSING");
                    V2Reduce(control, new FlowControlActionCompletion(control.PendingOccurrenceId, record.outcome, true,
                        true, record.cleanupState == "Verified" || record.cleanupState == "NotRequired",
                        record.cleanupState != "Verified" && record.cleanupState != "NotRequired"));
                    return;
                }
                if (!string.IsNullOrEmpty(control.PendingPredicateId))
                { V2EvaluatePredicate(control); return; }
                if (control.Frames.LastOrDefault()?.Stage == FlowControlStage.PreparePending
                    && !V2Child.header.cancelRequested && !_acceptedV2.suite.cancelRequested && _clock() < V2NormalDeadline
                    && _acceptedV2.pause.mode != "Paused" && _acceptedV2.pause.mode != "PauseRequested")
                { if (!V2WaitForAdmission(false)) V2MatchPrepare(control); return; }
                V2Reduce(control);
            }
            catch (Exception error)
            {
                V2ReportFailure("Flow", "Flow 执行失败：推进当前计划时发生异常，具体原因见原始异常及堆栈。 " + V2DiagnosticContext(), error,
                    _acceptedV2.suite.suiteRunId, true);
                if (_suiteStorageWork == null && !_suiteRecoveryFailed) V2FreezeSafety("FLOW_V2_EXECUTOR_EXCEPTION");
            }
            finally { _ticking = false; }
        }

        private void V2TickCaseBoundary()
        {
            var suite = _acceptedV2.suite;
            if (V2TickFixtureBoundary()) return;
            if (suite.stage == "Finalizing") { V2TickSuiteFinalization(); return; }
            if (suite.cancelRequested || !string.IsNullOrEmpty(suite.pendingCompletionStatus)
                || _clock() >= suite.deadlineUtcMs - _v2Plan.SuiteReportTimeoutMs || suite.cursor >= suite.caseRuns.Length)
            { V2BeginSuiteFinalization(); return; }
            if (_acceptedV2.pause.mode == "Paused" || _acceptedV2.pause.mode == "PauseRequested") return;
            if (V2WaitForAdmission(false)) return;
            var candidate = FlowExecutionDraft.Create(_acceptedV2);
            var row = candidate.suite.caseRuns[candidate.suite.cursor];
            var selection = _v2Plan.Suite.Selection[candidate.suite.cursor];
            long now = _clock();
            long cap = candidate.phaseProtocolVersion == FlowFixtureGroup.RuntimeParentProtocolVersion
                ? FlowFixtureRuntimeTransitions.CaseDeadlineCap(candidate, _v2Plan)
                : candidate.suite.deadlineUtcMs - _v2Plan.SuiteReportTimeoutMs;
            long deadline = Math.Min(cap, checked(now + selection.WorstCaseMs));
            var definition = _v2Plan.Cases.Single(item => item.CaseId == selection.CaseId);
            if (deadline <= now || definition.FinallyTimeoutMs > 0 && deadline < checked(now + selection.WorstCaseMs))
            {
                if (_v2Plan.Suite.SkipIntermediateFinally)
                    V2RejectCaseStart(candidate, "FLOW_CASE_START_BUDGET", "本项所需时间超过剩余可用预算。");
                else V2BeginSuiteFinalization();
                return;
            }
            if (_v2Plan.Suite.SkipIntermediateFinally)
            {
                // Check only the immediate entry. Prepare, predicates and mode-changing steps own later admission.
                var entry = definition.Normal;
                while (entry is FlowSequence sequence && sequence.PrepareTimeoutMs == 0 && sequence.Children.Count > 0)
                    entry = sequence.Children[0];
                if (entry is FlowAction first && string.IsNullOrEmpty(first.Prepare))
                {
                    string refusal = V2Host.CheckAcceptedActionAdmission(this, first, FlowCompiledPlanReader.ReadActionMetadata(first), false);
                    if (refusal == "STEP_MODE_NOT_SUPPORTED" || refusal == "STEP_EDIT_MODE_REQUIRED")
                    {
                        V2RejectCaseStart(candidate, refusal, "当前 Editor 模式无法执行入口步骤 " + first.StepId);
                        return;
                    }
                    if (!string.IsNullOrEmpty(refusal))
                    {
                        if (V2AdmissionPending(refusal, _v2Plan, candidate.suite.serviceLifecycleId)) return;
                        throw new InvalidOperationException(refusal);
                    }
                }
            }
            row.startIntent = row.startCommitted = true; row.startedAtUtcMs = now; row.deadlineUtcMs = deadline;
            row.status = "Running"; row.originalStatus = "Running";
            var header = new FlowStepRun { version = 2, runId = row.runId, operationId = candidate.suite.operationId,
                serviceLifecycleId = candidate.suite.serviceLifecycleId, editorIdentity = candidate.suite.editorIdentity,
                plan = null, planHash = _v2Plan.PlanHash, startedAtUtcMs = now, caseDeadlineUtcMs = deadline,
                cleanupTrackingVersion = 1, reportDirectory = (candidate.storageFormatVersion >= 5 ? candidate.suite.reportDirectory : Path.Combine(candidate.suite.reportDirectory, "cases", row.runId)),
                inputBindings = Array.Empty<FlowStepInputBinding>() };
            var control = new FlowControlState(_v2Plan.PlanHash, row.runId, selection.SelectionId, selection.CaseId, row.caseInstanceId);
            candidate.activeChild = new FlowRunCheckpointV2 { storageFormatVersion = candidate.storageFormatVersion, parentSuiteRunId = candidate.suite.suiteRunId,
                planHash = _v2Plan.PlanHash, header = header, identityPrefix = row.runId + "/",
                control = FlowControlStorageMapper.ToCheckpoint(_v2Plan, control), occurrences = Array.Empty<FlowOccurrenceCheckpoint>(),
                predicateDecisions = Array.Empty<FlowPredicateDecisionCheckpoint>(), actionRuntime = Array.Empty<FlowActionRuntimeCheckpoint>(),
                phaseReceipts = Array.Empty<FlowPhaseCheckpoint>(), resourceReceipts = Array.Empty<FlowResourceCheckpoint>() };
            candidate.suite.stage = "ExecutingCase"; candidate.suite.childInitializationCompleted = true;
            QueueV2Parent(candidate, "CaseReceipt", deadline, adopted: () => _v2FinallyRevoked = false);
        }

        private void V2RejectCaseStart(FlowSuiteCheckpointV2 candidate, string code, string reason)
        {
            var suite = candidate.suite;
            var row = suite.caseRuns[suite.cursor];
            row.status = "Failed";
            row.originalStatus = "NotRun";
            row.businessOutcome = "NotRun";
            row.cleanupOutcome = row.evidenceOutcome = row.reportOutcome = "NotRequired";
            row.executionBlocker = "";
            row.finishedAtUtcMs = _clock();
            row.errorCode = code;
            row.detail = reason;
            suite.cursor++;
            suite.stage = "CaseArchived";
            V2StopAtSourceBoundary(candidate);
            QueueV2Parent(candidate, "CaseStartRejected", suite.deadlineUtcMs, evidenceOnly: true, adopted: () =>
                V2ReportFailure("Flow", $"Suite {suite.suiteRunId}, 测试项 {row.rowId} ({row.caseId}) 接入失败 [{code}] {reason}",
                    new InvalidOperationException(code), row.runId, true, synthetic: true));
        }

        private void V2Reduce(FlowControlState state, FlowControlActionCompletion completion = null, FlowControlPredicateEvidence predicate = null, int? prepareStartAt = null, string prepareError = null)
        {
            long now = _clock();
            bool safety = V2Child.header.cancelRequested || _acceptedV2.suite.cancelRequested || now >= V2NormalDeadline || V2Child.header.finallyDeadlineUtcMs > 0;
            bool paused = !safety && (_acceptedV2.pause.mode == "Paused" || _acceptedV2.pause.mode == "PauseRequested");
            var tokens = Enumerable.Range(0, _v2TickQuota).Select(index => new FlowControlIdentityToken(state.NextOrdinal + index,
                V2Child.identityPrefix + (state.NextOrdinal + index).ToString(CultureInfo.InvariantCulture))).ToArray();
            var reduced = new FlowControlReducer(_v2Plan).Reduce(state, new FlowControlFacts(state.Revision,
                tokens, completion, predicate, paused: paused, stopNormal: safety,
                nowUtcMs: now, caseDeadlineUtcMs: V2NormalDeadline,
                finallyDeadlineUtcMs: V2Child.header.finallyDeadlineUtcMs > 0 ? V2BusinessDeadline
                    : V2CaseDefinition.FinallyTimeoutMs > 0 ? checked(Math.Min(now, V2NormalDeadline) + FlowCaseTiming.ShutdownWindowMs(V2CaseDefinition, V2CaseSelection))
                    : V2Child.header.caseDeadlineUtcMs, prepareStartAt: prepareStartAt, prepareError: prepareError), _v2TickQuota);
            _v2TickQuota -= reduced.Transitions;
            if (reduced.Effect == FlowControlEffectKind.Blocked) throw new InvalidDataException(reduced.ErrorCode);
            if (ReferenceEquals(reduced.State, state)) return;
            var candidate = FlowExecutionDraft.Create(_acceptedV2);
            var child = candidate.activeChild;
            child.control = FlowControlStorageMapper.ToCheckpoint(_v2Plan, reduced.State);
            if (prepareStartAt.HasValue && prepareError == null)
                child.prepareSelections = child.prepareSelections.Concat(new[] { new FlowPrepareSelection {
                    nodeId = state.Frames.Last().NodeId, selected = prepareStartAt.Value } }).ToArray();
            if (state.Phase == FlowControlPhase.Normal && reduced.State.Phase != FlowControlPhase.Normal) V2BeginShutdown(candidate, now);
            child.header.stage = reduced.State.Phase == FlowControlPhase.Finally ? "Finally" : "Normal";
            var newFault = reduced.State.Abandonments.Skip(state.Abandonments.Count).LastOrDefault();
            // A limit is a business failure even without a loop-local timeout or final probe.
            // The persistence format determines which timing fields exist, not the outcome of an observed exhaustion.
            if (newFault != null && (newFault.Reason == FlowControlStopReason.LimitExceeded
                || FlowLoopSemantics.ControlFormat(_v2Plan) >= FlowLoopSemantics.ExtendedControlFormatVersion))
            {
                string code = newFault.Reason == FlowControlStopReason.LoopTimedOut ? "FLOW_LOOP_TIMEOUT"
                    : newFault.Reason == FlowControlStopReason.LimitExceeded ? "FLOW_LOOP_LIMIT_EXCEEDED"
                    : newFault.Reason == FlowControlStopReason.PredicateUnknown || newFault.Reason == FlowControlStopReason.PrepareFailed ? newFault.Detail : null;
                if (code != null)
                {
                    child.header.error ??= new FlowStepError { code = code, message = "The original loop/control boundary failed: " + newFault.Detail };
                    V2ReportFailure("Flow", "The accepted control boundary failed: " + code,
                        newFault.Reason == FlowControlStopReason.LoopTimedOut ? (Exception)new TimeoutException(code) : new InvalidOperationException(code), child.header.runId, true, synthetic: true);
                    if (newFault.Phase == FlowControlPhase.Finally) V2FreezeFixtureGroups(candidate, code);
                }
            }
            if (completion != null)
            {
                child.header.cursor = child.header.steps.Count;
                if (candidate.pause.mode == "PauseRequested" || candidate.pause.mode == "SingleStep"
                    && candidate.pause.grantedOccurrenceId == completion.OccurrenceId)
                { candidate.pause.mode = "Paused"; candidate.pause.caseBoundaryStop = false; }
            }
            if (reduced.Request != null && reduced.Effect == FlowControlEffectKind.Action)
            {
                var request = reduced.Request;
                var action = (FlowAction)V2FindNode(request.NodeId);
                int index = child.header.steps.Count;
                child.header.steps.Add(new FlowStepRecord { instanceId = request.Id, typeIdentity = action.TypeIdentity,
                    admissionStartedAtUtcMs = _clock(), cleanupState = "NotStarted" });
                child.header.cursor = index;
                child.occurrences = child.occurrences.Concat(new[] { new FlowOccurrenceCheckpoint {
                    recordIndex = index, occurrenceId = request.Id, nodeId = request.NodeId, parentActivationId = request.ParentActivationId,
                    phase = request.Phase.ToString(), implementationRevision = action.ImplementationRevision,
                    loopAncestry = request.LoopAncestry.Select(item => new FlowLoopCoordinateCheckpoint {
                        nodeId = item.NodeId, activationId = item.ActivationId, iteration = item.Iteration }).ToArray() } }).ToArray();
                child.actionRuntime = child.actionRuntime.Concat(new[] { new FlowActionRuntimeCheckpoint { recordIndex = index, occurrenceId = request.Id } }).ToArray();
                if (candidate.pause.mode == "SingleStep") candidate.pause.grantedOccurrenceId = request.Id;
            }
            if (reduced.AcceptedPredicate != null) V2AppendPredicate(candidate, state, reduced);
            if (reduced.State.Phase == FlowControlPhase.Completed || reduced.State.Phase == FlowControlPhase.Abandoned)
            {
                child.header.stage = "Finalizing";
                child.header.cleanupPending = _v2Plan.ReportTimeoutMs > 0 && !V2ControlFinallyFault(child);
                child.header.finalizationDeadlineUtcMs = Math.Min(child.header.caseDeadlineUtcMs,
                    checked(_v2Plan.ReportTimeoutMs > 0 && !V2ControlFinallyFault(child)
                        ? FlowCaseTiming.ShutdownDeadline(child.header) + V2ReportIoMs
                        : now + (V2ControlFinallyFault(child) ? V2ReportIoMs : 60000)));
                if (FlowCaseTiming.SharesFrameworkReserve(V2CaseDefinition, V2CaseSelection))
                    child.header.finalizationDeadlineUtcMs = Math.Min(child.header.finalizationDeadlineUtcMs, FlowCaseTiming.ShutdownDeadline(child.header));
                if (candidate.pause.mode == "SingleStep" && string.IsNullOrEmpty(candidate.pause.grantedOccurrenceId))
                { candidate.pause.mode = "Paused"; candidate.pause.caseBoundaryStop = true; }
            }
            var completedRecord = completion == null ? null : V2Record;
            var completedRun = completion == null ? null : V2Child.header;
            QueueV2Parent(candidate, "ControlTransition", V2PersistenceDeadline(candidate),
                evidenceOnly: reduced.Request == null && state.Phase == FlowControlPhase.Finally
                    && V2FinalEditModeExit(_v2Plan, _acceptedV2) != null,
                adopted: () => { if (completedRecord != null) V2Verbose(completedRun, completedRecord, "step.completed"); });
        }
        private long V2PersistenceDeadline(FlowSuiteCheckpointV2 candidate) => candidate.activeChild == null
            ? candidate.suite.reportDeadlineUtcMs > 0 ? candidate.suite.reportDeadlineUtcMs : candidate.suite.deadlineUtcMs
            : candidate.activeChild.header.finallyFailureAtUtcMs > 0 ? candidate.activeChild.header.finalizationDeadlineUtcMs
            : candidate.activeChild.header.finalizationDeadlineUtcMs > 0 ? candidate.activeChild.header.finalizationDeadlineUtcMs
            : candidate.activeChild.header.caseDeadlineUtcMs;

        private void V2EvaluatePredicate(FlowControlState state)
        {
            long now = _clock();
            if (now >= FlowLoopSemantics.ActiveDeadline(state.Frames) || now >= V2BusinessDeadline
                || state.Phase == FlowControlPhase.Normal && (now >= V2NormalDeadline
                    || V2Child.header.cancelRequested || _acceptedV2.suite.cancelRequested))
            { V2Reduce(state); return; }
            if (V2WaitForAdmission(false)) return;
            var frame = state.Frames.Last();
            var loops = state.Frames.Where(item => V2FindNode(item.NodeId) is FlowBoundedLoop).ToArray();
            var loop = loops.LastOrDefault();
            var scope = new FlowPredicateScope(state.RunId, state.SelectionId, state.CaseId, state.CaseActivationId,
                loop?.NodeId ?? "", loop?.ActivationId ?? "", loop?.Iteration ?? -1);
            var result = V2BindingEvaluator.Evaluate(_v2Plan, frame.NodeId, scope,
                new FlowAcceptedOutputResolver(_v2Plan, _acceptedV2));
            if (result.Exception != null) _host.ReportDiagnosticFailure(result.Exception);
            V2Reduce(state, predicate: new FlowControlPredicateEvidence(state.PendingPredicateId, frame.NodeId, scope, result));
        }
        private static FlowPredicateScopeCheckpoint V2ScopeCheckpoint(FlowPredicateScope scope) => new() {
            runId = scope.RunId, selectionId = scope.SelectionId, caseId = scope.CaseId, caseActivationId = scope.CaseActivationId,
            loopDefinitionId = scope.LoopDefinitionId, loopActivationId = scope.LoopActivationId, iteration = scope.Iteration };
        private void V2AppendPredicate(FlowSuiteCheckpointV2 candidate, FlowControlState previous, FlowControlReduction reduced)
        {
            var evidence = reduced.AcceptedPredicate;
            var frame = previous.Frames.Last();
            var loops = previous.Frames.Where(item => V2FindNode(item.NodeId) is FlowBoundedLoop);
            candidate.activeChild.predicateDecisions = candidate.activeChild.predicateDecisions.Concat(new[] { new FlowPredicateDecisionCheckpoint {
                requestId = evidence.RequestId, nodeId = evidence.NodeId, frameActivationId = frame.ActivationId,
                parentActivationId = frame.ParentActivationId, phase = previous.Phase.ToString(),
                requestControlRevision = previous.Revision, acceptedControlRevision = reduced.State.Revision,
                loopAncestry = loops.Select(item => new FlowLoopCoordinateCheckpoint {
                    nodeId = item.NodeId, activationId = item.ActivationId, iteration = item.Iteration }).ToArray(),
                known = evidence.Result.Ok, value = evidence.Result.Value ?? false, errorCode = evidence.Result.ErrorCode ?? "",
                errorMessage = evidence.Result.ErrorMessage ?? "", diagnostic = evidence.Result.Exception?.ToString() ?? "",
                operands = evidence.Result.Operands.Select(item => new FlowPredicateOperandCheckpoint {
                    kind = item.Kind, reference = item.Reference, scope = V2ScopeCheckpoint(item.Scope), jsonPointer = item.JsonPointer,
                    occurrenceId = item.OccurrenceId, valueJson = item.ValueJson, sourceSha256 = item.SourceSha256 }).ToArray()
            } }).ToArray();
        }

        private void V2FreezeSafety(string code, [System.Runtime.CompilerServices.CallerMemberName] string triggerSource = "")
        {
            if (_v2SafetyStop) return;
            _v2SafetyStop = true; // Execution-local revocation; never another service state.
            _v2SafetyCode = code; _v2SafetyRequestedAt = _clock();
            _v2ExecuteReady = null; _v2CancelReady = null; _v2Step = null;
            long cap = V2Child?.header.caseDeadlineUtcMs ?? _acceptedV2?.suite.deadlineUtcMs ?? _v2SafetyRequestedAt;
            _v2SafetyDeadline = Math.Min(cap, checked(_v2SafetyRequestedAt + RuntimeTimeouts.stopReleaseMs));
            if (_v2SafetyCode == "FLOW_FINALLY_TIMEOUT") _v2SafetyDeadline = Math.Min(_v2SafetyDeadline, V2Child.header.finallyDeadlineUtcMs);
            if (V2Record?.cleanupStartedAtUtcMs > 0) _v2SafetyDeadline = Math.Min(_v2SafetyDeadline, V2CurrentDeadline);
            _v2SafetyReportDeadline = V2FailureReportDeadline(_v2SafetyRequestedAt, _v2SafetyDeadline, cap);
            if (V2Child?.header.finalizationDeadlineUtcMs > 0)
                _v2SafetyReportDeadline = Math.Min(_v2SafetyReportDeadline, V2Child.header.finalizationDeadlineUtcMs);
            if (_suiteStorageWork?.v2 != null)
            {
                if (_suiteStorageWork.v2.CheckpointOnly)
                    System.Threading.Volatile.Write(ref _suiteStorageWork.v2.Abort, V2NewStorageAbort());
                InterlockedRevokeV2Work();
            }
            var restore = _suiteStorageWork?.restoreV2;
            if (restore != null)
            {
                System.Threading.Interlocked.CompareExchange(ref restore.RevocationCode, code, null);
                System.Threading.Interlocked.Exchange(ref restore.Revoked, 1);
            }
            string message = restore != null ? "Flow 恢复已中断，业务回调尚未恢复。"
                : _acceptedV2 == null || _acceptedV2.suite.terminal ? "Flow 接纳已中断，业务步骤尚未获准执行。"
                : "Flow 运行已中止，业务回调已冻结。";
            var fence = restore?.Fence ?? _suiteStorageWork?.v2?.Fence ?? _v2LastFence;
            V2ReportFailure("Flow", message + " 原因：" + V2SafetyReason(code)
                + " 错误码=" + code + " 触发来源=" + triggerSource
                + " observedIsCompiling=" + _host.IsCompiling + " " + V2DiagnosticContext(), new InvalidOperationException(code),
                fence?.suiteRunId ?? _acceptedV2?.suite.suiteRunId ?? _v2StartReceipt?.SuiteRunId ?? "", true, synthetic: true);
        }
        private string V2DiagnosticContext()
        {
            var fence = _suiteStorageWork?.restoreV2?.Fence ?? _suiteStorageWork?.v2?.Fence ?? _v2LastFence;
            // Diagnostics must not require occurrence uniqueness or a valid action cast.
            var occurrence = V2Child?.occurrences?.FirstOrDefault(item => item.recordIndex == V2Child.header.cursor);
            var action = _v2Plan != null && occurrence != null
                ? _v2Plan.Cases.SelectMany(item => V2Nodes(item.Normal).Concat(V2Nodes(item.Finally)))
                    .OfType<FlowAction>().FirstOrDefault(item => item.NodeId == occurrence.nodeId) : null;
            return "suiteRunId=" + (fence?.suiteRunId ?? _acceptedV2?.suite.suiteRunId ?? _v2StartReceipt?.SuiteRunId ?? "")
                + " operationId=" + (fence?.operationId ?? _acceptedV2?.suite.operationId ?? _v2StartReceipt?.OperationId ?? "")
                + " runId=" + (V2Child?.header.runId ?? "<none>")
                + " commitId=" + (fence?.commitId ?? _acceptedV2?.commitId ?? _v2StartReceipt?.CommitId ?? "")
                + " serviceLifecycleId=" + (fence?.serviceLifecycleId ?? _acceptedV2?.suite.serviceLifecycleId ?? "")
                + " editorIdentity=" + (fence?.editorIdentity ?? _acceptedV2?.suite.editorIdentity ?? "")
                + " suiteStage=" + (_acceptedV2?.suite.stage ?? "<unadopted>")
                + " childStage=" + (V2Child?.header.stage ?? "<none>")
                + " stepId=" + (action?.StepId ?? "<none>")
                + " instanceId=" + (V2Record?.instanceId ?? "<none>")
                + " nodeId=" + (occurrence?.nodeId ?? "<none>")
                + " phase=" + (occurrence?.phase ?? "<none>")
                + " recoveryPending=" + _suiteRecoveryPending + " recoveryFailed=" + _suiteRecoveryFailed
                + " storagePhase=" + (_suiteStorageWork?.phase ?? "<none>");
        }
        private void InterlockedRevokeV2Work()
        {
            System.Threading.Interlocked.Exchange(ref _suiteStorageWork.v2.Revoked, 1);
            _suiteStorageWork.v2.Permit.TrySetResult(false);
        }
    }
}
