using System;
using System.Linq;
using System.Text;

namespace CodingRiver.UPilot.Flow.Core
{
    public sealed partial class FlowStepExecutor
    {
        private bool _v2RestoreFixtureReconciliationPending;
        private static bool V2FixturesCleanupVerified(FlowSuiteCheckpointV2 parent) => parent.phaseProtocolVersion != 3
            || parent.fixtureGroups.All(g => g.state == "Completed"
                && (g.runtime.cleanupOutcome == "Verified" || g.runtime.cleanupOutcome == "NotRequired" || g.runtime.cleanupOutcome == "PreservedByPolicy"));
        private static void V2CompleteUnacquiredFixtureGroups(FlowSuiteCheckpointV2 candidate)
        {
            if (candidate.phaseProtocolVersion != 3) return;
            foreach (var group in candidate.fixtureGroups.Where(g => g.state == "NotAcquired")) group.state = "Completed";
        }
        private static void V2FreezeFixtureGroups(FlowSuiteCheckpointV2 candidate, string code)
        {
            if (candidate.phaseProtocolVersion != 3) return;
            foreach (var group in candidate.fixtureGroups) FlowFixtureRuntimeTransitions.Freeze(group, code);
        }
        // Runs only at the original parent Case boundary. It never creates another task owner.
        private bool V2TickFixtureBoundary()
        {
            if (_acceptedV2.phaseProtocolVersion != 3 || _acceptedV2.activeChild != null || _acceptedV2.suite.stage == "Finalizing") return false;
            var parent = _acceptedV2; var suite = parent.suite; long now = _clock();
            bool ending = suite.cancelRequested || !string.IsNullOrEmpty(suite.pendingCompletionStatus)
                || suite.cursor >= suite.caseRuns.Length || now >= FlowFixtureRuntimeTransitions.CaseDeadlineCap(parent, _v2Plan);
            for (int index = 0; index < parent.fixtureGroups.Length; index++)
            {
                var group = parent.fixtureGroups[index]; var definition = _v2Plan.Suite.FixtureGroups[index]; var runtime = group.runtime;
                if (group.state == "Unverified")
                {
                    if (suite.pendingCompletionCode == runtime.errorCode) return false;
                    var failed = CopyGraph(parent);
                    failed.suite.pendingCompletionStatus = suite.cancelRequested ? "Canceled" : "Failed";
                    failed.suite.pendingCompletionCode = runtime.errorCode;
                    failed.suite.pendingCompletionDetail = "Fixture native ownership/disposition remains unverified; remaining Cases were not started.";
                    V2CompleteUnacquiredFixtureGroups(failed);
                    V2BeginSuiteFinalization(failed);
                    return true;
                }
                if (group.state == "Completed") continue;
                if (group.state == "Ready")
                {
                    if (!ending && suite.cursor < definition.SelectionEndOrdinalExclusive)
                    {
                        try { V2VerifyFixtureLeases(parent, index); }
                        catch (Exception error) { V2FailFixture(index, "FLOW_FIXTURE_CASE_BOUNDARY_LEASE_UNVERIFIED", error); return true; }
                        return false;
                    }
                    try
                    {
                        var release = CopyGraph(parent);
                        FlowFixtureRuntimeTransitions.BeginRelease(release, definition, index, now, _v2Plan);
                        QueueV2Parent(release, "FixtureReleaseBoundary", release.fixtureGroups[index].runtime.releaseDeadlineUtcMs, evidenceOnly: true);
                    }
                    catch (Exception error) { V2FailFixture(index, "FLOW_FIXTURE_RELEASE_RESERVE_EXHAUSTED", error); }
                    return true;
                }
                if (group.state == "Acquiring" || group.state == "Releasing")
                {
                    if (group.state == "Acquiring" && ending)
                    {
                        V2FailFixture(index, suite.cancelRequested ? "FLOW_FIXTURE_PARTIAL_ACQUIRE_CANCELED" : "FLOW_FIXTURE_ACQUIRE_BUDGET_EXHAUSTED",
                            suite.cancelRequested ? null : new TimeoutException("Original fixture acquire budget no longer permits a Case."));
                        return true;
                    }
                    long deadline = group.state == "Acquiring" ? runtime.acquireDeadlineUtcMs : runtime.releaseDeadlineUtcMs;
                    if (now >= deadline)
                    { V2FailFixture(index, "FLOW_FIXTURE_ORIGINAL_PHASE_DEADLINE_EXPIRED", new TimeoutException("The original fixture phase deadline expired.")); return true; }
                    if (group.state == "Acquiring" && parent.pause.mode != "Running") return true;
                    if (V2WaitForAdmission(false)) return true;
                    if (!string.IsNullOrEmpty(runtime.activePhaseTicketId))
                    {
                        if (_v2LastFence?.callbackDispatched == true && _v2LastFence.phaseTicketId == runtime.activePhaseTicketId)
                        { V2FailFixture(index, "FLOW_FIXTURE_DISPATCH_UNCONFIRMED", new InvalidOperationException("The original ticket was already dispatched; it cannot be replayed.")); return true; }
                        V2DispatchFixturePhase(index); return true;
                    }
                    var intent = CopyGraph(parent);
                    FlowFixtureRuntimeTransitions.AppendIntent(intent, definition, index);
                    QueueV2Parent(intent, "FixturePhaseIntent", deadline, evidenceOnly: true);
                    return true;
                }
                if (group.state == "NotAcquired" && suite.cursor == definition.SelectionStartOrdinal && !ending)
                {
                    if (parent.pause.mode != "Running") return true;
                    try
                    {
                        if (V2WaitForAdmission(false)) return true;
                        var acquire = CopyGraph(parent);
                        FlowFixtureRuntimeTransitions.BeginAcquire(acquire, definition, index, now, Guid.NewGuid().ToString("N"), _v2Plan);
                        QueueV2Parent(acquire, "FixtureAcquireBoundary", acquire.fixtureGroups[index].runtime.acquireDeadlineUtcMs, evidenceOnly: true);
                    }
                    catch (Exception error)
                    {
                        V2ReportFailure("Flow", "A fixture could not begin under its original frozen reserves.", error, suite.suiteRunId, true);
                        var failed = CopyGraph(parent); V2CompleteUnacquiredFixtureGroups(failed);
                        failed.suite.pendingCompletionStatus = "Failed"; failed.suite.pendingCompletionCode = "FLOW_FIXTURE_ACQUIRE_RESERVE_EXHAUSTED";
                        failed.suite.pendingCompletionDetail = error.Message;
                        V2BeginSuiteFinalization(failed);
                    }
                    return true;
                }
            }
            return false;
        }
        private void V2FailFixture(int index, string code, Exception error)
        {
            var candidate = FlowExecutionDraft.Create(_acceptedV2);
            FlowFixtureRuntimeTransitions.Freeze(candidate.fixtureGroups[index], code);
            candidate.suite.pendingCompletionStatus = candidate.suite.cancelRequested ? "Canceled" : "Failed";
            candidate.suite.pendingCompletionCode = code;
            candidate.suite.pendingCompletionDetail = "Fixture business effects are frozen. Host/UiSession were not implicitly released.";
            V2CompleteUnacquiredFixtureGroups(candidate);
            if (error != null) V2ReportFailure("Flow", candidate.suite.pendingCompletionDetail, error, candidate.suite.suiteRunId, true);
            // Commit the frozen inventory and the legal finalization boundary together.
            // A BetweenCases checkpoint cannot contain a pending terminal completion tuple.
            V2BeginSuiteFinalization(candidate);
        }
        private void V2VerifyFixtureLeases(FlowSuiteCheckpointV2 parent, int index)
        {
            var group = parent.fixtureGroups[index];
            var provider = V2Host.NativeResources ?? throw new InvalidOperationException("FLOW_FIXTURE_PROVIDER_UNAVAILABLE");
            foreach (var resource in group.runtime.resources)
            {
                if (resource.ownedFactsJson == "{}") continue;
                RequireV2FenceRaw(_v2LastFenceRaw);
                var request = new FlowNativeResourceRequest(parent.suite.suiteRunId, parent.suite.operationId, group.runtime.activationId,
                    resource.resourceId, (FlowNativeResourceKind)Enum.Parse(typeof(FlowNativeResourceKind), resource.kind), resource.payloadJson, resource.deadlineUtcMs);
                var observed = provider.Observe(request, resource.ownedFactsJson);
                if (observed == null || observed.ResourceId != resource.resourceId || !observed.Terminal || !observed.Verified
                    || !string.IsNullOrEmpty(observed.ErrorCode) || observed.FactsJson != resource.ownedFactsJson)
                    throw new InvalidOperationException("FLOW_FIXTURE_EXACT_LEASE_OBSERVATION_MISMATCH", observed?.NativeError);
            }
        }
        private bool V2TickFixtureRestoreReconciliation()
        {
            if (!_v2RestoreFixtureReconciliationPending) return false;
            _v2RestoreFixtureReconciliationPending = false;
            try
            {
                RequireV2FenceRaw(_v2LastFenceRaw);
                for (int index = 0; index < _acceptedV2.fixtureGroups.Length; index++)
                {
                    var group = _acceptedV2.fixtureGroups[index];
                    if (group.state == "NotAcquired" || group.state == "Completed") continue;
                    // A partly dispatched/setup SDK phase cannot be reconstructed after reload.
                    // Never rerun setup/selectors, rebind a window, or dispose on this observation path.
                    if (group.state != "Ready") throw new InvalidOperationException("FLOW_FIXTURE_RESTORE_PHASE_UNVERIFIED");
                    V2VerifyFixtureLeases(_acceptedV2, index);
                }
                _v2StartReceipt = OriginalAcceptanceReceipt(FlowStartStatus.Accepted, _v2LastFence);
                return false;
            }
            catch (Exception error)
            {
                V2ReportFailure("Flow", "Fixture restore cannot prove the original live leases; no native call was replayed.", error,
                    _acceptedV2.suite.suiteRunId, true);
                V2FreezeSafety("FLOW_FIXTURE_RESTORE_LEASE_UNVERIFIED");
                // The original safety branch persists the frozen graph and bounded report.
                // This flag requests that branch; it grants no Host/UiSession cleanup permission.
                return true;
            }
        }
        private static string V2FixtureReportText(FlowSuiteCheckpointV2 parent)
        {
            if (parent.phaseProtocolVersion != 3) return "";
            var text = new StringBuilder();
            foreach (var group in parent.fixtureGroups)
            {
                text.AppendLine("fixture " + group.groupId + ": " + group.state + "; activation=" + group.runtime.activationId
                    + "; sharedRevision=" + group.sharedStateRevision + "; cleanup=" + group.runtime.cleanupOutcome + "; error=" + group.runtime.errorCode);
                foreach (var id in group.runtime.unverifiedResourceIds) text.AppendLine("unverified fixture resource: " + id);
            }
            return text.ToString();
        }
    }
}
