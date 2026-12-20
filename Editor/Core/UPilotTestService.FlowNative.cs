using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    public partial class UPilotTestService
    {
        private TestRunResultPayload _flowAdmissionCandidate;
        private UnityEngine.Object _flowDiscoveryApi;
        private bool HasPendingFlowAdmission => _flowAdmissionCandidate != null || _flowActualStoreTask != null
            || IsFlowManagedRun && (_flowNativeOwnerRevoked || _flowNativeReloaded)
                && (!_lastResults.cleanupResourcesReleased || !_lastResults.terminal);

        internal sealed class FlowNativeRunObservation
        {
            internal readonly string OfficialGuid, AdmissionId, SourceJson, RunnerState, Diagnostic, Outcome;
            internal readonly bool EvidencePending, OwnershipUnknown, ResultAuthoritative, NoTests,
                ResourcesReleased, Terminal, CancelRequested, CancelAccepted, OwnedDiscovery, OwnedApi, OwnedCallback, EditorCleanupReady;
            internal FlowNativeRunObservation(TestRunResultPayload source, string officialGuid, string runner,
                string diagnostic, bool pending, bool unknown, bool discovery, bool api, bool callback, bool editorCleanupReady)
            {
                OfficialGuid = officialGuid; AdmissionId = source.runAdmissionId;
                SourceJson = JsonUtility.ToJson(source.ShallowCopyForPersistence());
                RunnerState = runner; Diagnostic = diagnostic; Outcome = source.outcomeStatus ?? "unknown";
                EvidencePending = pending; OwnershipUnknown = unknown; EditorCleanupReady = editorCleanupReady;
                ResultAuthoritative = source.resultAuthoritative; NoTests = source.noTests;
                ResourcesReleased = source.cleanupResourcesReleased;
                Terminal = source.terminal && source.cleanupResourcesReleased && !pending && !unknown;
                CancelRequested = source.cancelRequested; CancelAccepted = source.cancelAccepted;
                OwnedDiscovery = discovery; OwnedApi = api; OwnedCallback = callback;
            }
        }
        private TestRunResultPayload FlowNativeSource(FlowTestRunOwner owner)
        {
            RequireFlowThread(); owner?.Validate();
            var source = _flowAdmissionCandidate?.flowOwner?.SameResource(owner) == true
                ? _flowAdmissionCandidate : _lastResults;
            if (owner == null || source?.flowOwner?.SameResource(owner) != true)
                throw new InvalidOperationException("FLOW_NATIVE_ORIGINAL_RESOURCE_MISMATCH");
            return source;
        }
        internal FlowNativeRunObservation ObserveFlowNativeRun(FlowTestRunOwner owner, string expectedOfficialGuid = "")
        {
            // This is a pure query. In particular, do not call SnapshotStatus,
            // ProbeFrameworkRun, persistence, reattachment, cancellation or cleanup here.
            var source = FlowNativeSource(owner);
            string official = source.runGuid != source.runAdmissionId && Guid.TryParse(source.runGuid, out _)
                ? source.runGuid : "";
            if (!string.IsNullOrEmpty(expectedOfficialGuid) && expectedOfficialGuid != official)
                throw new InvalidDataException("FLOW_NATIVE_OFFICIAL_GUID_MISMATCH");
            string runner = source.runnerStartAttempted ? "unknown" : "inactive";
            string diagnostic = "";
            if (!string.IsNullOrEmpty(official))
            {
                var type = !ReferenceEquals(_activeApi, null) ? _activeApi.GetType()
                    : FindType("UnityEditor.TestTools.TestRunner.Api.TestRunnerApi");
                try
                {
                    runner = ResolveRunnerAdapter(type).Probe(official, out _, out diagnostic, out var failure);
                    if (failure != null) ReportTestFailure("flow-native-observe", failure);
                }
                catch (Exception error)
                {
                    diagnostic = error.ToString(); runner = "unknown";
                    ReportTestFailure("flow-native-observe", error);
                }
            }
            bool unknown = _flowNativeReloaded || _flowNativeOwnerRevoked || owner.serviceLifecycleId != UPilotServiceLifetime.Id;
            return new FlowNativeRunObservation(source, official, runner, diagnostic,
                FlowNativeEvidencePending || _flowAdmissionCandidate != null, unknown,
                !ReferenceEquals(_flowDiscoveryApi, null), !ReferenceEquals(_activeApi, null), _activeCallback != null,
                ReadFlowNativeEditorCleanupReady(source));
        }
        private static bool ReadFlowNativeEditorCleanupReady(TestRunResultPayload source)
        {
            // Main-thread Unity facts only; no mode switch, setting write, recovery or synthesized success.
            string mode = UPilotPlayModeCompilePolicy.CurrentMode;
            bool stable = !EditorApplication.isCompiling && !EditorApplication.isUpdating
                && (mode == "edit" || mode == "play" || mode == "pause");
            return stable && (!string.Equals(source.testMode, "PlayMode", StringComparison.OrdinalIgnoreCase)
                || mode == "edit"
                    && !EditorApplication.isPlaying && !EditorApplication.isPlayingOrWillChangePlaymode);
        }
        private void RequireFlowPhase(FlowTestRunOwner owner, Action mainGuard, long committedPhaseDeadlineUtcMs = 0)
        {
            var source = FlowNativeSource(owner);
            if (source.serviceLifecycleId != UPilotServiceLifetime.Id || _flowNativeReloaded || _flowNativeOwnerRevoked)
                throw new InvalidOperationException("FLOW_NATIVE_OWNER_REVOKED_OR_RELOADED");
            long frozenDeadline = committedPhaseDeadlineUtcMs > 0 ? committedPhaseDeadlineUtcMs : owner.deadlineUtcMs;
            if (NowMs() >= frozenDeadline) throw new TimeoutException("FLOW_NATIVE_ORIGINAL_PHASE_DEADLINE_EXPIRED");
            if (mainGuard == null) throw new ArgumentNullException(nameof(mainGuard));
            mainGuard();
        }
        private async Task CommitFlowNativeSnapshotAsync(FlowTestRunOwner owner, TestRunResultPayload candidate,
            bool active, bool clearActive, bool admitting, Action mainGuard, Action workerGuard, long committedPhaseDeadlineUtcMs = 0)
        {
            RequireFlowPhase(owner, mainGuard, committedPhaseDeadlineUtcMs);
            if (workerGuard == null) throw new ArgumentNullException(nameof(workerGuard));
            if (_flowActualStoreTask != null) throw new InvalidOperationException("FLOW_NATIVE_STORE_SLOT_OCCUPIED");
            if (_flowEvidenceFailure != null)
                throw new InvalidOperationException("FLOW_NATIVE_EVIDENCE_COMMIT_UNVERIFIED: no automatic retry.", _flowEvidenceFailure);
            var frozen = UPilotTestRunStore.Freeze(candidate);
            string directory = RunPersistenceDirectory, expectedLifetime = owner.serviceLifecycleId;
            long originalDeadline = committedPhaseDeadlineUtcMs > 0 ? committedPhaseDeadlineUtcMs : owner.deadlineUtcMs;
            void Guard()
            {
                workerGuard();
                if (_flowNativeOwnerRevoked || UPilotServiceLifetime.Id != expectedLifetime)
                    throw new InvalidOperationException("FLOW_NATIVE_ORIGINAL_WORKER_OWNER_REVOKED");
                if (NowMs() >= originalDeadline) throw new TimeoutException("FLOW_NATIVE_ORIGINAL_PHASE_DEADLINE_EXPIRED");
            }
            var actual = Task.Run(() => UPilotTestRunStore.SaveFrozen(directory, frozen, active, clearActive, Guard, admitting));
            _flowActualStoreTask = actual;
            try
            {
                long sequence = await actual;
                // Retain physical-write history even when the later original adoption guard refuses.
                candidate.snapshotSequence = Math.Max(candidate.snapshotSequence, sequence);
                RequireFlowPhase(owner, mainGuard, committedPhaseDeadlineUtcMs);
            }
            catch (Exception error)
            {
                _flowEvidenceFailure = error;
                if (error is UPilotTestRunStore.FrozenCommitException partial)
                    candidate.snapshotSequence = Math.Max(candidate.snapshotSequence, partial.WrittenSequence);
                candidate.persistenceError = error.GetType().Name + ": " + error.Message;
                ReportTestFailure("flow-native-commit", error);
                throw;
            }
            finally
            {
                if (actual.IsCompleted && ReferenceEquals(_flowActualStoreTask, actual)) _flowActualStoreTask = null;
            }
        }
        internal static TestRunPayload FreezeFlowNativeRequest(TestRunPayload request)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            // Missing selector arrays, explicit empty arrays and populated selectors have
            // different official selection semantics. A serializer roundtrip cannot own
            // this identity: detach arrays directly and preserve null exactly.
            return new TestRunPayload {
                testMode = request.testMode,
                testNames = request.testNames == null ? null : (string[])request.testNames.Clone(),
                fixtures = request.fixtures == null ? null : (string[])request.fixtures.Clone(),
                assemblies = request.assemblies == null ? null : (string[])request.assemblies.Clone(),
                categories = request.categories == null ? null : (string[])request.categories.Clone(),
                matchMode = request.matchMode, requireAllSelectorsMatch = request.requireAllSelectorsMatch,
                expectedSelectionDomain = request.expectedSelectionDomain,
                expectedSelectionSnapshotId = request.expectedSelectionSnapshotId,
                requestId = request.requestId, operationId = request.operationId, dirtyScenePolicy = request.dirtyScenePolicy,
            };
        }
        internal async Task<FlowNativeRunObservation> StartFlowNativeRunAsync(FlowTestRunOwner originalOwner,
            TestRunPayload request, Action mainGuard, Action workerGuard, Action actionGuard = null)
        {
            if (originalOwner == null || request == null || mainGuard == null || workerGuard == null)
                throw new ArgumentNullException();
            originalOwner.Validate(); mainGuard(); (actionGuard ?? mainGuard)();
            if (originalOwner.serviceLifecycleId != UPilotServiceLifetime.Id || NowMs() >= originalOwner.deadlineUtcMs)
                throw new InvalidOperationException("FLOW_NATIVE_ORIGINAL_ADMISSION_REQUIRED");
            if (_isRunning || HasPendingFlowAdmission || ObserveActiveWork().Length != 0)
                throw new InvalidOperationException("FLOW_NATIVE_SERVICE_OCCUPIED");
            // Freeze caller data before any await; no stale cached selection can substitute
            // for the official discovery tree read by this exact original admission.
            var p = FreezeFlowNativeRequest(request);
            ValidateExpectedSelectionIdentity(p.expectedSelectionDomain, p.expectedSelectionSnapshotId);
            ValidateSelectors(p.testNames, p.fixtures, p.assemblies, p.categories, p.matchMode);
            string mode = NormalizeTestMode(p.testMode);
            var apiType = FindType("UnityEditor.TestTools.TestRunner.Api.TestRunnerApi");
            RequireNativeRunnerAdmission(apiType); // Refuse an outer/native runner before IO or API effects.
            ResetRunTracking(); _flowOwnerThreadId = Thread.CurrentThread.ManagedThreadId;
            var owner = originalOwner.Copy();
            void EffectGuard() { RequireFlowPhase(owner, mainGuard); (actionGuard ?? mainGuard)(); }
            string admissionId = "admission-" + Guid.NewGuid().ToString("N");
            var admission = new TestRunResultPayload {
                flowOwner = owner.Copy(), runAdmissionId = admissionId, runGuid = admissionId,
                serviceLifecycleId = owner.serviceLifecycleId, testMode = mode, status = "started", phase = "admitted",
                startedAt = NowMs(), lastProgressAt = NowMs(), isRunning = true,
                originatingRequestId = p.requestId ?? owner.runId, originatingCommandId = owner.executeTicketId,
                operationId = owner.operationId, callbackDomain = CallbackDomain,
                expectedSelectionDomain = p.expectedSelectionDomain ?? "", expectedSelectionSnapshotId = p.expectedSelectionSnapshotId ?? "",
                outcomeStatus = "pending", cleanupStatus = "not_started", watchdogState = "flow_owned_no_automatic_watchdog",
            };
            var authorization = UPilotUserPreferences.Current.AgentAuthorization;
            _flowAdmissionCandidate = admission; // Original admission/real Task occupies this service before IO.
            try
            {
                await CommitFlowNativeSnapshotAsync(owner, admission, true, false, true, mainGuard, workerGuard);
                RequireFlowPhase(owner, mainGuard);
                _lastResults = admission; _isRunning = true; _flowAdmissionCandidate = null;
                RequireFlowPhase(owner, mainGuard);
                EffectGuard();
                var preparation = UPilotSceneService.PrepareForAutomation(p.dirtyScenePolicy, authorization);
                EnsureCleanScenesBeforeRunner(preparation.remainingDirtyScenes, p.dirtyScenePolicy);
                RequireFlowPhase(owner, mainGuard);
                var selection = await DiscoverTestsAsync(owner.executeTicketId, mode, p.testNames, p.fixtures,
                    p.assemblies, p.categories, p.matchMode, p.requireAllSelectorsMatch,
                    checkOriginalOwner: EffectGuard,
                    apiOwned: api => _flowDiscoveryApi = api,
                    apiReleased: api => { if (ReferenceEquals(_flowDiscoveryApi, api)) _flowDiscoveryApi = null; },
                    directOriginalSlot: true);
                RequireFlowPhase(owner, mainGuard);
                if (p.requireAllSelectorsMatch && !selection.selectionValid)
                    throw new InvalidOperationException("TEST_SELECTOR_UNMATCHED");
                if (!SelectionSnapshotMatches(selection, p.expectedSelectionDomain, p.expectedSelectionSnapshotId))
                    throw new TestSelectionStaleException("Official discovery selection no longer matches the original request.", selection);
                admission.selectionDomain = selection.selectionDomain; admission.selectionSnapshotId = selection.selectionSnapshotId;
                admission.selectedLeafIdentities = selection.selectedTests.ConvertAll(item => item.uniqueName).ToArray();
                admission.discoveredCount = selection.discoveredCount; admission.matchedCount = selection.matchedCount;
                admission.discoveryStatus = selection.discoveryStatus; admission.selectors = selection.selectors;
                if (selection.matchedCount == 0)
                {
                    admission.noTests = true; admission.resultAuthoritative = true; admission.outcomeStatus = "no_tests";
                    admission.status = "cleanup"; admission.phase = "flow_release_pending"; admission.cleanupPending = true;
                    FreezePendingFlowEvidence(); await FlushFlowNativeEvidenceAsync(owner, mainGuard, workerGuard);
                    return ObserveFlowNativeRun(owner);
                }
                // A second fresh scene/selection boundary immediately precedes the unique official Execute.
                RequireFlowPhase(owner, mainGuard);
                EffectGuard();
                preparation = UPilotSceneService.PrepareForAutomation(p.dirtyScenePolicy, authorization);
                EnsureCleanScenesBeforeRunner(preparation.remainingDirtyScenes, p.dirtyScenePolicy);
                if (!RunSelectionMatches(selection, p.expectedSelectionDomain, p.expectedSelectionSnapshotId))
                    throw new TestSelectionStaleException("Selection changed before the unique official Execute.", selection);
                var prepared = PrepareOfficialRunner(mode, p, selection, EffectGuard);
                admission.runnerStartAttempted = true; admission.phase = "starting";
                FreezePendingFlowEvidence(); await FlushFlowNativeEvidenceAsync(owner, mainGuard, workerGuard);
                RequireFlowPhase(owner, mainGuard);
                EffectGuard();
                if (mode == "PlayMode")
                    UPilotPlayModeTransitions.RegisterIntent("testFramework", "play", admission.originatingRequestId,
                        admission.originatingCommandId, admission.operationId, "unity_test_run");
                string official = ExecuteOfficialRunOnce(prepared.Api, prepared.Execute, prepared.Settings,
                    admission, EffectGuard);
                // Record the actual returned official identity as evidence even if the next
                // adoption guard expires; it never becomes a substitute successful Flow result.
                admission.runGuid = official;
                FreezePendingFlowEvidence();
                RequireFlowPhase(owner, mainGuard);
                _activeRunGuid = official;
                if (_activeCallback is TestCallbackProxy proxy) proxy.BindRun(official);
                UPilotPlayModeTransitions.AttachRunIdentity(admission.originatingCommandId, official);
                admission.status = "running"; admission.phase = "running"; admission.lastProgressAt = NowMs();
                FreezePendingFlowEvidence(); await FlushFlowNativeEvidenceAsync(owner, mainGuard, workerGuard);
                return ObserveFlowNativeRun(owner, official);
            }
            catch (Exception error)
            {
                // Unknown/failed dispatch is observed, not canceled, released, reattached or replayed.
                ReportTestFailure("flow-native-start", error);
                admission.recoveryDiagnostic = error.ToString(); admission.terminalReason = "Original Flow native start failed; do not replay Execute.";
                if (ReferenceEquals(_lastResults, admission)) FreezePendingFlowEvidence();
                throw;
            }
        }
        internal async Task<FlowNativeRunObservation> CancelFlowNativeRunAsync(FlowTestRunOwner owner,
            string officialGuid, string originalCancelTicketId, Action mainGuard, Action workerGuard, long committedPhaseDeadlineUtcMs = 0, Action actionGuard = null)
        {
            RequireFlowPhase(owner, mainGuard, committedPhaseDeadlineUtcMs);
            if (string.IsNullOrWhiteSpace(originalCancelTicketId)) throw new ArgumentException("FLOW_NATIVE_CANCEL_TICKET_REQUIRED");
            if (_flowAdmissionCandidate != null) throw new InvalidOperationException("FLOW_NATIVE_ADMISSION_UNCOMMITTED");
            var source = _lastResults; var observed = ObserveFlowNativeRun(owner, officialGuid);
            if (source.cancelRequested || !string.IsNullOrEmpty(source.flowCancelTicketId))
            {
                if (source.flowCancelTicketId != originalCancelTicketId)
                    throw new InvalidDataException("FLOW_NATIVE_ORIGINAL_CANCEL_TICKET_MISMATCH");
                return observed;
            }
            if (observed.RunnerState == "inactive") return observed;
            if (observed.RunnerState != "active" || !Guid.TryParse(officialGuid, out _))
                throw new InvalidOperationException("FLOW_NATIVE_ORIGINAL_RUN_NOT_ACTIVE_OR_UNKNOWN");
            var apiType = !ReferenceEquals(_activeApi, null) ? _activeApi.GetType()
                : FindType("UnityEditor.TestTools.TestRunner.Api.TestRunnerApi");
            _cancelApiType = apiType; _cancelMethod = ResolveRunnerAdapter(apiType).Cancel;
            source.flowCancelTicketId = originalCancelTicketId; source.cancelRequested = true;
            source.cancelAttemptCount++; source.stopRequestedAt = source.stopRequestedAt > 0 ? source.stopRequestedAt : NowMs();
            source.status = "cancel_requested"; source.phase = "cancel_requested";
            FreezePendingFlowEvidence(); await FlushFlowNativeEvidenceAsync(owner, mainGuard, workerGuard, committedPhaseDeadlineUtcMs);
            try
            {
                RequireFlowPhase(owner, mainGuard, committedPhaseDeadlineUtcMs);
                source.cancelAccepted = InvokeOfficialCancelOnce(_cancelMethod, officialGuid, () => {
                    RequireFlowPhase(owner, mainGuard, committedPhaseDeadlineUtcMs); (actionGuard ?? mainGuard)(); });
            }
            catch (Exception error)
            {
                source.recoveryDiagnostic = "Original official cancellation response is unknown: " + error;
                ReportTestFailure("flow-native-cancel", error); FreezePendingFlowEvidence(); throw;
            }
            if (source.cancelAccepted) { source.status = "stopping"; source.phase = "stopping"; source.stoppingAt = NowMs(); }
            FreezePendingFlowEvidence(); await FlushFlowNativeEvidenceAsync(owner, mainGuard, workerGuard, committedPhaseDeadlineUtcMs);
            return ObserveFlowNativeRun(owner, officialGuid);
        }
        internal async Task<FlowNativeRunObservation> ReleaseFlowNativeRunAsync(FlowTestRunOwner owner,
            string expectedOfficialGuid, string originalReleaseTicketId, Action mainGuard, Action workerGuard, long committedPhaseDeadlineUtcMs = 0, Action actionGuard = null)
        {
            RequireFlowPhase(owner, mainGuard, committedPhaseDeadlineUtcMs);
            if (string.IsNullOrWhiteSpace(originalReleaseTicketId)) throw new ArgumentException("FLOW_NATIVE_RELEASE_TICKET_REQUIRED");
            if (_flowAdmissionCandidate != null) throw new InvalidOperationException("FLOW_NATIVE_ADMISSION_UNCOMMITTED");
            var source = _lastResults; var observed = ObserveFlowNativeRun(owner, expectedOfficialGuid);
            if (source.flowReleaseDispatched)
            {
                if (source.flowReleaseTicketId != originalReleaseTicketId)
                    throw new InvalidDataException("FLOW_NATIVE_ORIGINAL_RELEASE_TICKET_MISMATCH");
                return observed; // A dispatch receipt never authorizes replay.
            }
            if (observed.RunnerState != "inactive" || observed.OwnershipUnknown)
                throw new InvalidOperationException("FLOW_NATIVE_ORIGINAL_RUN_NOT_VERIFIED_INACTIVE");
            void ReleaseEffectGuard()
            {
                RequireFlowPhase(owner, mainGuard, committedPhaseDeadlineUtcMs);
                (actionGuard ?? mainGuard)();
                if (!ReadFlowNativeEditorCleanupReady(source)) throw new InvalidOperationException("FLOW_NATIVE_EDITOR_CLEANUP_PENDING");
            }
            if (!observed.EditorCleanupReady) throw new InvalidOperationException("FLOW_NATIVE_EDITOR_CLEANUP_PENDING");
            if (!source.resultAuthoritative && source.cancelAccepted)
            { source.outcomeStatus = "aborted"; source.resultAuthoritative = true; }
            source.flowReleaseTicketId = originalReleaseTicketId; source.flowReleaseDispatched = true;
            source.cleanupPending = true; source.cleanupSucceeded = false; source.cleanupStatus = "flow_release_dispatched";
            FreezePendingFlowEvidence(); await FlushFlowNativeEvidenceAsync(owner, mainGuard, workerGuard, committedPhaseDeadlineUtcMs);
            RequireFlowPhase(owner, mainGuard, committedPhaseDeadlineUtcMs);
            if (!ReferenceEquals(_flowDiscoveryApi, null))
            {
                var originalDiscovery = _flowDiscoveryApi;
                ReleaseEffectGuard();
                if (originalDiscovery != null) UnityEngine.Object.DestroyImmediate(originalDiscovery);
                _flowDiscoveryApi = null;
            }
            if (!ReleaseOwnedRunnerResources(checkOriginalOwner: ReleaseEffectGuard))
                throw new InvalidOperationException("FLOW_NATIVE_OWNED_CALLBACK_API_RELEASE_UNVERIFIED");
            source.cleanupResourcesReleased = true;
            FreezePendingFlowEvidence(); await FlushFlowNativeEvidenceAsync(owner, mainGuard, workerGuard, committedPhaseDeadlineUtcMs);
            RequireFlowPhase(owner, mainGuard, committedPhaseDeadlineUtcMs);
            var terminal = source.ShallowCopyForPersistence();
            terminal.status = terminal.resultAuthoritative ? terminal.outcomeStatus : "aborted";
            terminal.phase = terminal.status; terminal.terminal = true; terminal.isRunning = false;
            terminal.cleanupPending = false; terminal.cleanupSucceeded = true; terminal.cleanupStatus = "completed";
            terminal.endedAt = Math.Max(terminal.endedAt, NowMs()); terminal.currentTest = null;
            foreach (var phase in terminal.consolePhases) EndConsolePhase(phase);
            terminal.unresolvedResources.Clear();
            long finalRevision = _flowEvidenceRevision;
            void TerminalWorkerGuard()
            {
                workerGuard();
                if (Interlocked.Read(ref _flowEvidenceRevision) != finalRevision)
                    throw new InvalidOperationException("FLOW_NATIVE_LATE_EVIDENCE_DURING_TERMINAL_COMMIT");
            }
            await CommitFlowNativeSnapshotAsync(owner, terminal, false, true, false, mainGuard, TerminalWorkerGuard, committedPhaseDeadlineUtcMs);
            RequireFlowPhase(owner, mainGuard, committedPhaseDeadlineUtcMs);
            if (_flowEvidenceRevision != finalRevision)
            {
                var error = new InvalidOperationException("FLOW_NATIVE_LATE_EVIDENCE_BEFORE_TERMINAL_ADOPTION");
                _flowEvidenceFailure = error; ReportTestFailure("flow-native-terminal-adoption", error); throw error;
            }
            _lastResults = terminal; _isRunning = false; _activeRunGuid = null; _pendingTerminalStatus = null;
            StopCleanupScheduling(); Logger.CloseDiagnostics(terminal.runGuid);
            return ObserveFlowNativeRun(owner, expectedOfficialGuid);
        }
    }
}
