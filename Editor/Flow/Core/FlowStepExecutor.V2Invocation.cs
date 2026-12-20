using System;

namespace CodingRiver.UPilot.Flow.Core
{
    public sealed partial class FlowStepExecutor
    {
        private FlowFixtureSnapshot V2InvocationFixtures(FlowInvocationIdentity identity) =>
            identity != null && _acceptedV2?.suite.suiteRunId == identity.SuiteRunId
                && _acceptedV2.suite.operationId == identity.OperationId ? ProjectFixtureSnapshot(_acceptedV2) : null;

        private FlowInvocationDisposition V2Invocation(FlowPlan plan, FlowInvocationIdentity identity) =>
            _host is IFlowManagedInvocationHost managed
                ? managed.CheckScopedInvocation(this, plan, identity, V2InvocationFixtures(identity))
                : _host is IFlowInvocationHost invocation
                ? invocation.CheckAcceptedInvocation(this, plan, identity) : FlowInvocationDisposition.NotRequired;

        private void V2AdvanceOriginalInvocation(bool ending = false)
        {
            if (!(_host is IFlowManagedInvocationHost managed)) return;
            FlowPlan plan;
            FlowInvocationIdentity identity;
            if (ending && _acceptedV2?.suite != null)
            { plan = _v2Plan; identity = new FlowInvocationIdentity(_acceptedV2.suite); }
            else if (!V2TryOriginalInvocation(out plan, out identity)) return;
            if (plan == null || _acceptedV2?.suite.suiteRunId != identity.SuiteRunId) return;
            try
            {
                managed.AdvanceAcceptedInvocation(this, plan, identity, V2InvocationFixtures(identity),
                    ending || _suiteStorageDisposed || _v2SafetyStop || _v2Failure != null || _acceptedV2.suite.terminal
                        || _host.IsCompiling || identity.ServiceLifecycleId != _host.ServiceLifecycleId
                        || identity.EditorIdentity != _host.EditorIdentity,
                    _clock(), Tick);
            }
            catch (Exception error)
            {
                V2ReportFailure("Flow", "The original native test host could not advance; no launch is replayed.", error, identity.SuiteRunId, true);
                if (!_suiteStorageDisposed && !_v2SafetyStop && _v2Failure == null) V2FreezeSafety("FLOW_ORIGINAL_INVOCATION_RELEASE_UNVERIFIED");
            }
        }

        private bool V2TryOriginalInvocation(out FlowPlan plan, out FlowInvocationIdentity identity)
        {
            var transaction = _suiteStorageWork?.v2;
            if (transaction != null)
            {
                // A pending successor cannot borrow the accepted predecessor's invocation.
                plan = transaction.AcceptingPlan ?? _v2Plan; identity = transaction.InvocationIdentity;
                return plan != null && identity != null;
            }
            plan = _v2Plan;
            identity = _acceptedV2?.suite == null ? null : new FlowInvocationIdentity(_acceptedV2.suite);
            return plan != null && identity != null && !_acceptedV2.suite.terminal;
        }
        // Same original owner Tick, before history, storage permits/adoption and business callbacks.
        private bool V2DeferOriginalInvocation()
        {
            // Existing frozen report/release work retains its strict non-business guards.
            if (_v2SafetyStop || _v2Failure != null || !V2TryOriginalInvocation(out var plan, out var identity)) return false;
            var decision = V2Invocation(plan, identity);
            if (decision == FlowInvocationDisposition.NotRequired || decision == FlowInvocationDisposition.Authorized) return false;
            var work = _suiteStorageWork;
            bool sameAcceptedParent = _acceptedV2?.suite.suiteRunId == identity.SuiteRunId;
            bool ownerChanged = identity.ServiceLifecycleId != _host.ServiceLifecycleId || identity.EditorIdentity != _host.EditorIdentity;
            // A deferred original caller still observes the accepted parent's own fixed
            // fixture phase reserve. It grants no fixture planner or release permission.
            bool fixtureExpired = false;
            if (sameAcceptedParent && _acceptedV2.phaseProtocolVersion == 3)
                foreach (var group in _acceptedV2.fixtureGroups)
                {
                    long phaseDeadline = group.state == "Acquiring" ? group.runtime.acquireDeadlineUtcMs
                        : group.state == "Releasing" ? group.runtime.releaseDeadlineUtcMs : 0;
                    if (phaseDeadline > 0 && _clock() >= phaseDeadline) { fixtureExpired = true; break; }
                }
            // ActionFailure already freezes the timeout and enters bounded cleanup in its
            // candidate. A deferred Editor tick must not reject that evidence transaction
            // using the predecessor's expired business deadline. Its own deadline and the
            // original invocation identity still apply; no callback is authorized here.
            bool committingActionFailure = work?.phase == "ActionFailure" && work.v2?.EvidenceOnly == true;
            bool expired = fixtureExpired || _clock() >= identity.DeadlineUtcMs
                || work?.v2 != null && _clock() >= work.v2.Deadline
                || sameAcceptedParent && V2Child?.header.caseDeadlineUtcMs > 0 && _clock() >= V2Child.header.caseDeadlineUtcMs
                || sameAcceptedParent && !committingActionFailure && _clock() >= V2LoopDeadline
                || sameAcceptedParent && !committingActionFailure && V2Record != null
                    && (V2Record.admissionStartedAtUtcMs > 0 || V2Record.cleanupStartedAtUtcMs > 0) && _clock() >= V2CurrentDeadline;
            if (decision == FlowInvocationDisposition.Revoked || decision == FlowInvocationDisposition.ReleaseUnverified
                || expired || ownerChanged || _host.IsCompiling)
            {
                string code = _host.IsCompiling ? "STEP_COMPILATION_STARTED" : ownerChanged ? "FLOW_V2_OWNER_IDENTITY_CHANGED"
                    : decision == FlowInvocationDisposition.ReleaseUnverified ? "FLOW_ORIGINAL_INVOCATION_RELEASE_UNVERIFIED"
                    : fixtureExpired ? "FLOW_FIXTURE_ORIGINAL_PHASE_DEADLINE_EXPIRED"
                    : expired ? "FLOW_ORIGINAL_INVOCATION_DEADLINE_EXPIRED" : "FLOW_ORIGINAL_INVOCATION_REVOKED";
                if (work?.v2 != null) FailV2Storage(work, new InvalidOperationException(code));
                else V2FreezeSafety(code);
                return true;
            }
            _v2PerformanceReasonOverride = "originalInvocationDeferred";
            if (work?.v2 != null) TickV2SuiteStorage(work, allowAdvance: false);
            return true; // Deferred is not failure; original deadlines never change.
        }
        private void V2RequireOriginalInvocation()
        {
            if (!V2TryOriginalInvocation(out var plan, out var identity)) return;
            var decision = V2Invocation(plan, identity);
            if (decision != FlowInvocationDisposition.NotRequired && decision != FlowInvocationDisposition.Authorized)
                throw new InvalidOperationException("FLOW_ORIGINAL_INVOCATION_REQUIRED");
        }
    }
}
