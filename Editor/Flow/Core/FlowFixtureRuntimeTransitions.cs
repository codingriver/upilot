using System;
using System.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    // Detached transformations used by the original parent owner. No clock, runner, task or native object is retained here.
    internal static class FlowFixtureRuntimeTransitions
    {
        internal static FlowFixtureRuntimeCheckpoint Empty() => new() {
            activationId = "", activePhaseTicketId = "", cleanupOutcome = "NotRequired", errorCode = "", detail = "",
            resources = Array.Empty<FlowResourceCheckpoint>(), effects = Array.Empty<FlowFixtureEffectCheckpoint>(), unverifiedResourceIds = Array.Empty<string>()
        };
        internal static void BeginAcquire(FlowSuiteCheckpointV2 parent, FlowFixtureGroup definition, int index, long now, string activation, FlowPlan plan = null)
        {
            var group = parent.fixtureGroups[index]; var runtime = group.runtime;
            if (parent.phaseProtocolVersion != 3 || group.state != "NotAcquired" || definition.DefinitionContractVersion != 2
                || definition.LifecyclePolicy == null || !Guid.TryParseExact(activation, "N", out var identity) || identity.ToString("N") != activation)
                throw new InvalidOperationException("FLOW_FIXTURE_ACQUIRE_FORBIDDEN");
            long deadline = FlowFixtureRuntimeValidator.Deadline(now, definition.AcquireMs, FixturePhaseCap(parent, ResolveFixturePlan(parent, plan), index, false));
            if (deadline <= now) throw new TimeoutException("FLOW_FIXTURE_RESERVE_EXHAUSTED");
            runtime.activationId = activation; runtime.acquireStartedAtUtcMs = now; runtime.acquireDeadlineUtcMs = deadline;
            runtime.cleanupOutcome = "Pending"; group.state = "Acquiring";
            runtime.resources = new[] { "Host", "UiSession" }.Select(kind => new FlowResourceCheckpoint {
                recordIndex = -2, resourceId = FlowFixtureRuntimeValidator.ResourceId(parent.suite.suiteRunId, activation, kind),
                instanceId = activation, kind = kind, payloadJson = "{}", ownedFactsJson = "{}", state = "Prepared",
                ticketId = "", operation = "", errorCode = "", deadlineUtcMs = deadline
            }).ToArray();
        }
        internal static void BeginRelease(FlowSuiteCheckpointV2 parent, FlowFixtureGroup definition, int index, long now, FlowPlan plan = null)
        {
            var group = parent.fixtureGroups[index]; var runtime = group.runtime;
            if (group.state != "Ready" || runtime.releaseStartedAtUtcMs != 0) throw new InvalidOperationException("FLOW_FIXTURE_RELEASE_FORBIDDEN");
            long deadline = FlowFixtureRuntimeValidator.Deadline(now, definition.ReleaseMs, FixturePhaseCap(parent, ResolveFixturePlan(parent, plan), index, true));
            if (deadline <= now) throw new TimeoutException("FLOW_FIXTURE_RESERVE_EXHAUSTED");
            runtime.releaseStartedAtUtcMs = now; runtime.releaseDeadlineUtcMs = deadline; group.state = "Releasing";
        }
        internal static void AppendIntent(FlowSuiteCheckpointV2 parent, FlowFixtureGroup definition, int index)
        {
            var group = parent.fixtureGroups[index]; var runtime = group.runtime;
            if (group.state != "Acquiring" && group.state != "Releasing" || !string.IsNullOrEmpty(runtime.activePhaseTicketId)
                || runtime.effects.Any(e => e.state != "Observed" || !e.terminal || !e.verified))
                throw new InvalidOperationException("FLOW_FIXTURE_PHASE_FORBIDDEN");
            long ordinal = runtime.nextPhaseOrdinal; int acquireCount = definition.LifecyclePolicy.Acquire.Count;
            var sequence = definition.LifecyclePolicy.Acquire.Concat(definition.LifecyclePolicy.Release).ToArray();
            if (ordinal >= sequence.Length || (ordinal < acquireCount) != (group.state == "Acquiring"))
                throw new InvalidOperationException("FLOW_FIXTURE_PHASE_SEQUENCE_COMPLETE");
            var template = sequence[(int)ordinal];
            var effect = new FlowFixtureEffectCheckpoint {
                ticketId = FlowFixtureRuntimeValidator.TicketId(runtime.activationId, ordinal), ordinal = ordinal,
                resourceId = FlowFixtureRuntimeValidator.ResourceId(parent.suite.suiteRunId, runtime.activationId, template.Resource.ToString()),
                operation = template.Operation.ToString(), purpose = group.state == "Acquiring" ? "Acquire" : "Release",
                predecessorTicketId = ordinal == 0 ? "" : runtime.effects[(int)ordinal - 1].ticketId,
                intentCommitId = "", intentRevision = 0,
                deadlineUtcMs = group.state == "Acquiring" ? runtime.acquireDeadlineUtcMs : runtime.releaseDeadlineUtcMs,
                payloadJson = FlowFixtureNativePayload.Create(definition, runtime, (int)ordinal), state = "IntentCommitted", observationJson = "{}", errorCode = ""
            };
            runtime.effects = runtime.effects.Concat(new[] { effect }).ToArray(); runtime.nextPhaseOrdinal++;
            runtime.activePhaseTicketId = effect.ticketId;
            var resource = runtime.resources.Single(r => r.resourceId == effect.resourceId);
            resource.ticketId = effect.ticketId; resource.operation = effect.operation; resource.payloadJson = effect.payloadJson;
            resource.deadlineUtcMs = effect.deadlineUtcMs; resource.state = "IntentCommitted"; resource.terminal = false; resource.verified = false; resource.errorCode = "";
        }
        internal static void ValidateSuccessor(FlowSuiteCheckpointV2 original, FlowSuiteCheckpointV2 candidate)
        {
            if (original?.phaseProtocolVersion != 3) return;
            if (candidate.phaseProtocolVersion != 3 || candidate.fixtureGroups.Length != original.fixtureGroups.Length)
                throw new InvalidOperationException("FLOW_FIXTURE_PROTOCOL_REPLACEMENT_FORBIDDEN");
            for (int index = 0; index < original.fixtureGroups.Length; index++)
            {
                var before = original.fixtureGroups[index]; var after = candidate.fixtureGroups[index];
                var old = before.runtime; var next = after.runtime;
                if (before.groupId != after.groupId || next == null || next.effects.Length < old.effects.Length
                    || next.effects.Length > old.effects.Length + 1
                    || !string.IsNullOrEmpty(old.activationId) && (old.activationId != next.activationId
                        || old.acquireStartedAtUtcMs != next.acquireStartedAtUtcMs || old.acquireDeadlineUtcMs != next.acquireDeadlineUtcMs)
                    || old.releaseStartedAtUtcMs > 0 && (old.releaseStartedAtUtcMs != next.releaseStartedAtUtcMs || old.releaseDeadlineUtcMs != next.releaseDeadlineUtcMs))
                    throw new InvalidOperationException("FLOW_FIXTURE_ORIGINAL_IDENTITY_OR_DEADLINE_CHANGED");
                bool sameRevision = after.sharedStateRevision == before.sharedStateRevision;
                if (sameRevision ? after.sharedStateJson != before.sharedStateJson
                    : after.sharedStateRevision != checked(before.sharedStateRevision + 1) || before.state != "Ready"
                        || original.activeChild == null || candidate.activeChild == null)
                    throw new InvalidOperationException("FLOW_FIXTURE_SHARED_SUCCESSOR_INVALID");
                for (int ordinal = 0; ordinal < old.effects.Length; ordinal++)
                {
                    var prior = old.effects[ordinal]; var effect = next.effects[ordinal];
                    if (prior.ticketId != effect.ticketId || prior.resourceId != effect.resourceId || prior.ordinal != effect.ordinal
                        || prior.operation != effect.operation || prior.purpose != effect.purpose || prior.predecessorTicketId != effect.predecessorTicketId
                        || prior.intentCommitId != effect.intentCommitId || prior.intentRevision != effect.intentRevision
                        || prior.deadlineUtcMs != effect.deadlineUtcMs || prior.payloadJson != effect.payloadJson
                        || prior.state != "IntentCommitted" && (prior.state != effect.state || prior.observationJson != effect.observationJson
                            || prior.terminal != effect.terminal || prior.verified != effect.verified || prior.errorCode != effect.errorCode))
                        throw new InvalidOperationException("FLOW_FIXTURE_ORIGINAL_TICKET_CHANGED");
                }
                if ((before.state == "Unverified" || before.state == "Completed") && (after.state != before.state
                    || next.effects.Length != old.effects.Length || next.activePhaseTicketId != old.activePhaseTicketId))
                    throw new InvalidOperationException("FLOW_FIXTURE_TERMINAL_REOPEN_FORBIDDEN");
            }
        }
        internal static void StampNewIntents(FlowSuiteCheckpointV2 original, FlowSuiteCheckpointV2 candidate)
        {
            if (candidate.phaseProtocolVersion != 3) return;
            foreach (var group in candidate.fixtureGroups)
                foreach (var effect in group.runtime.effects.Where(e => e.intentRevision == 0))
                {
                    if (original?.fixtureGroups?.Any(g => g.runtime?.effects?.Any(e => e.ticketId == effect.ticketId) == true) == true
                        || effect.state != "IntentCommitted" || effect.intentCommitId != "")
                        throw new InvalidOperationException("FLOW_FIXTURE_INTENT_RESTAMP_FORBIDDEN");
                    effect.intentCommitId = candidate.commitId; effect.intentRevision = candidate.revision;
                }
        }
        internal static void ApplyObservation(FlowSuiteCheckpointV2 parent, FlowFixtureGroup definition, int index,
            string ticket, FlowNativeResourceObservation observation)
        {
            var group = parent.fixtureGroups[index]; var runtime = group.runtime;
            var effect = runtime.effects.Single(e => e.ticketId == ticket);
            if (effect.state != "IntentCommitted" || runtime.activePhaseTicketId != ticket || observation == null
                || observation.ResourceId != effect.resourceId) throw new InvalidOperationException("FLOW_FIXTURE_OBSERVATION_MISMATCH");
            FlowFixtureRuntimeValidator.JsonObject(observation.FactsJson);
            effect.observationJson = observation.FactsJson; effect.terminal = observation.Terminal;
            effect.verified = observation.Terminal && observation.Verified && string.IsNullOrEmpty(observation.ErrorCode);
            effect.errorCode = observation.ErrorCode; effect.state = effect.verified ? "Observed" : "Unknown";
            var resource = runtime.resources.Single(r => r.resourceId == effect.resourceId);
            resource.ownedFactsJson = observation.FactsJson; resource.state = effect.state; resource.terminal = effect.terminal;
            resource.verified = effect.verified; resource.errorCode = effect.errorCode;
            runtime.activePhaseTicketId = "";
            if (!effect.verified) { Freeze(group, "FLOW_FIXTURE_NATIVE_UNVERIFIED"); return; }
            if (group.state == "Acquiring" && runtime.effects.Length == definition.LifecyclePolicy.Acquire.Count) group.state = "Ready";
            if (group.state == "Releasing" && runtime.effects.Length == definition.LifecyclePolicy.Acquire.Count + definition.LifecyclePolicy.Release.Count)
            { group.state = "Completed"; runtime.cleanupOutcome = definition.Host.ClosePolicy == "LeaveOpen" ? "PreservedByPolicy" : "Verified"; }
        }
        internal static void Freeze(FlowFixtureGroupCheckpoint group, string code)
        {
            if (group.state == "NotAcquired") { group.state = "Completed"; return; }
            if (group.state == "Completed") return;
            group.state = "Unverified"; group.runtime.cleanupOutcome = "Unverified"; group.runtime.errorCode = code;
            foreach (var effect in group.runtime.effects.Where(e => e.state == "IntentCommitted"))
            {
                effect.state = "Unknown"; effect.errorCode = code;
                var resource = group.runtime.resources.Single(r => r.resourceId == effect.resourceId);
                // Retain last-known ownership facts in the failed ticket projection. This is
                // not a new native observation: terminal and verified remain false.
                effect.observationJson = resource.ownedFactsJson;
                resource.state = "Unknown"; resource.errorCode = code;
            }
            group.runtime.activePhaseTicketId = "";
            group.runtime.unverifiedResourceIds = group.runtime.resources.Select(r => r.resourceId).ToArray();
        }
        internal static void WriteShared(FlowFixtureGroupCheckpoint group, FlowFixtureGroup definition, string key, string json)
        {
            if (group.state != "Ready" || string.IsNullOrWhiteSpace(key)) throw new InvalidOperationException("FLOW_FIXTURE_SHARED_WRITE_FORBIDDEN");
            FlowPlanCompiler.CheckSharedStateInput(json); FlowJsonCodec.ValidateArtifactJson(json); FlowCanonicalJson.RequireUnicodeText(json);
            var state = FlowJsonCodec.ParseObject(group.sharedStateJson);
            FlowJsonCodec.SetProperty(state, key, FlowJsonCodec.ParseJson(json));
            string canonical = FlowCanonicalJson.Write(state);
            FlowPlanCompiler.CheckSharedStateInput(canonical); FlowJsonSchema.Validate(state, FlowJsonSchema.Parse(definition.SharedStateSchemaJson));
            group.sharedStateJson = canonical;
        }
        private static FlowPlan ResolveFixturePlan(FlowSuiteCheckpointV2 parent, FlowPlan plan)
        {
            if (plan != null)
            {
                if (plan.PlanHash != parent.acceptedPlan.sha256) throw new InvalidOperationException("FLOW_FIXTURE_FROZEN_PLAN_MISMATCH");
                return plan;
            }
            var artifact = parent.acceptedPlan;
            var decoded = new FlowCompiledPlanReader().Read(artifact.canonicalJson, artifact.hashFormat, artifact.sha256, artifact.sourceJson, artifact.sourceMapJson);
            if (!decoded.Ok) throw new InvalidOperationException("FLOW_FIXTURE_FROZEN_PLAN_INVALID", decoded.Exception);
            return decoded.Plan;
        }
        internal static long FixturePhaseCap(FlowSuiteCheckpointV2 parent, FlowPlan plan, int index, bool release)
        {
            if (index < 0 || index >= plan.Suite.FixtureGroups.Count) throw new ArgumentOutOfRangeException(nameof(index));
            long reserve = plan.SuiteReportTimeoutMs;
            // Frozen group order determines historical caps. Today's Completed flags cannot renew them.
            for (int future = release ? index + 1 : index; future < plan.Suite.FixtureGroups.Count; future++)
                reserve = checked(reserve + plan.Suite.FixtureGroups[future].ReleaseMs);
            return checked(parent.suite.deadlineUtcMs - reserve);
        }
        internal static long CaseDeadlineCap(FlowSuiteCheckpointV2 parent, FlowPlan plan, int selectionOrdinal = -1)
        {
            long reserves = plan.SuiteReportTimeoutMs;
            int ordinal = selectionOrdinal < 0 ? parent.suite.cursor : selectionOrdinal;
            // Historical Case caps are derived from frozen selection intervals, never today's release state.
            foreach (var definition in plan.Suite.FixtureGroups)
                if (definition.SelectionEndOrdinalExclusive > ordinal) reserves = checked(reserves + definition.ReleaseMs);
            return checked(parent.suite.deadlineUtcMs - reserves);
        }
    }
}
