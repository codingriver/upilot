using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    // Call-local proof of retained facts only. No dispatch, cached native object or recovery authority.
    internal static class FlowFixtureRuntimeValidator
    {
        internal static string ResourceId(string suiteId, string activation, string kind) =>
            suiteId + "/fixture/" + activation + "/resource/" + kind + "/main";
        internal static string TicketId(string activation, long ordinal) =>
            activation + "/fixture-phase/" + ordinal.ToString(CultureInfo.InvariantCulture);
        internal static long Deadline(long origin, long duration, long cap) => Math.Min(checked(origin + duration), cap);
        internal static void JsonObject(string json)
        {
            FlowPlanCompiler.CheckSharedStateInput(json); FlowCanonicalJson.RequireUnicodeText(json);
            FlowJsonCodec.ValidateArtifactJson(json);
            Require(FlowCanonicalJson.Write(FlowJsonCodec.ParseObject(json)) == json, "json", "Retained native/shared facts must be bounded canonical objects.");
        }
        internal static void Shared(FlowFixtureGroupCheckpoint group, FlowFixtureGroup definition)
        {
            Require(group.sharedStateRevision >= 0, "sharedStateRevision", "Shared revision cannot be negative.");
            Require(group.sharedStateRevision != 0 || group.sharedStateJson == definition.SharedStateDefaultsJson,
                "sharedStateJson", "Revision zero retains the accepted shared defaults.");
            JsonObject(group.sharedStateJson);
            FlowJsonSchema.Validate(FlowJsonCodec.ParseObject(group.sharedStateJson), FlowJsonSchema.Parse(definition.SharedStateSchemaJson));
        }
        internal static void Validate(FlowSuiteCheckpointV2 parent, FlowPlan plan, IList<string> unsupported)
        {
            Require(parent.phaseProtocolVersion == FlowFixtureGroup.RuntimeParentProtocolVersion && parent.fixtureGroups != null
                && parent.fixtureGroups.Length == plan.Suite.FixtureGroups.Count, "fixtureGroups", "Runtime fixture contract requires protocol three and every original group.");
            var activations = new HashSet<string>(StringComparer.Ordinal); int openGroups = 0;
            for (int index = 0; index < parent.fixtureGroups.Length; index++)
            {
                var group = parent.fixtureGroups[index]; var definition = plan.Suite.FixtureGroups[index];
                Require(definition.DefinitionContractVersion == FlowFixtureGroup.RuntimeContractVersion && definition.LifecyclePolicy != null
                    && group != null && group.groupId == definition.GroupId && group.runtime != null,
                    "fixtureGroups", "Runtime definitions and original ordered group identities must match.");
                Shared(group, definition);
                if (group.state != "NotAcquired" && group.state != "Completed")
                {
                    openGroups++;
                    Require(parent.suite.cursor >= definition.SelectionStartOrdinal && parent.suite.cursor <= definition.SelectionEndOrdinalExclusive,
                        "state", "An open group remains at its accepted selection interval or its immediate release boundary.");
                }
                if (parent.activeChild != null && parent.suite.cursor >= definition.SelectionStartOrdinal
                    && parent.suite.cursor < definition.SelectionEndOrdinalExclusive)
                    Require(group.state == "Ready" || group.state == "Unverified" && (parent.activeChild.header.finallyFailureAtUtcMs > 0
                        || parent.activeChild.header.compilationStartedAtUtcMs > 0 || parent.activeChild.header.immediateStopRequestedAtUtcMs > 0),
                        "state", "A live Case uses its original Ready fixture; only hard safety evidence permits a frozen parent.");
                var runtime = group.runtime;
                Require(runtime.resources != null && runtime.effects != null && runtime.unverifiedResourceIds != null
                    && new[] { "NotAcquired", "Acquiring", "Ready", "Releasing", "Completed", "Unverified" }.Contains(group.state),
                    "runtime", "Runtime state and required collections are closed.");
                if (group.state == "NotAcquired" || group.state == "Completed" && string.IsNullOrEmpty(runtime.activationId))
                {
                    Require(string.IsNullOrEmpty(runtime.activationId) && runtime.acquireStartedAtUtcMs == 0 && runtime.acquireDeadlineUtcMs == 0
                        && runtime.releaseStartedAtUtcMs == 0 && runtime.releaseDeadlineUtcMs == 0 && runtime.nextPhaseOrdinal == 0
                        && string.IsNullOrEmpty(runtime.activePhaseTicketId) && runtime.effects.Length == 0 && runtime.resources.Length == 0
                        && runtime.unverifiedResourceIds.Length == 0 && runtime.cleanupOutcome == "NotRequired"
                        && string.IsNullOrEmpty(runtime.errorCode) && group.sharedStateRevision == 0 && group.sharedStateJson == definition.SharedStateDefaultsJson,
                        "runtime", "An unacquired group cannot claim effects, resources, deadlines or shared mutation.");
                    continue;
                }
                Require(Guid.TryParseExact(runtime.activationId, "N", out var activation) && activation.ToString("N") == runtime.activationId
                    && activations.Add(runtime.activationId), "activationId", "Each started group retains its own exact canonical activation.");
                Require(runtime.acquireStartedAtUtcMs >= parent.suite.startedAtUtcMs && runtime.acquireStartedAtUtcMs > 0
                    && runtime.acquireDeadlineUtcMs == Deadline(runtime.acquireStartedAtUtcMs, definition.AcquireMs,
                        FlowFixtureRuntimeTransitions.FixturePhaseCap(parent, plan, index, false))
                    && runtime.acquireDeadlineUtcMs > runtime.acquireStartedAtUtcMs,
                    "acquireDeadlineUtcMs", "Acquisition retains its fixed original bounded reserve.");
                bool releasing = runtime.releaseStartedAtUtcMs > 0;
                Require(releasing ? runtime.releaseStartedAtUtcMs >= runtime.acquireStartedAtUtcMs
                    && runtime.releaseDeadlineUtcMs == Deadline(runtime.releaseStartedAtUtcMs, definition.ReleaseMs,
                        FlowFixtureRuntimeTransitions.FixturePhaseCap(parent, plan, index, true))
                    && runtime.releaseDeadlineUtcMs > runtime.releaseStartedAtUtcMs : runtime.releaseDeadlineUtcMs == 0,
                    "releaseDeadlineUtcMs", "Release never invents or renews its original deadline.");
                Require(runtime.resources.Length == 2, "resources", "A started group has one exact Host and one UiSession projection.");
                foreach (string kind in new[] { "Host", "UiSession" })
                {
                    var resources = runtime.resources.Where(r => r != null && r.kind == kind).ToArray();
                    Require(resources.Length == 1, "resources", "Fixture resource identities cannot alias or multiply.");
                    var resource = resources[0];
                    Require(resource.recordIndex == -2 && resource.instanceId == runtime.activationId
                        && resource.resourceId == ResourceId(parent.suite.suiteRunId, runtime.activationId, kind),
                        "resourceId", "Parent resources never belong to a Case or derive identity from a user group name.");
                    JsonObject(resource.payloadJson); JsonObject(resource.ownedFactsJson);
                }
                var all = definition.LifecyclePolicy.Acquire.Concat(definition.LifecyclePolicy.Release).ToArray();
                Require(runtime.nextPhaseOrdinal == runtime.effects.LongLength && runtime.effects.Length <= all.Length,
                    "nextPhaseOrdinal", "Every original ticket is retained in contiguous order.");
                int pending = 0;
                for (int ordinal = 0; ordinal < runtime.effects.Length; ordinal++)
                {
                    var effect = runtime.effects[ordinal]; var template = all[ordinal];
                    string purpose = ordinal < definition.LifecyclePolicy.Acquire.Count ? "Acquire" : "Release";
                    Require(effect != null && effect.ordinal == ordinal && effect.ticketId == TicketId(runtime.activationId, ordinal)
                        && effect.resourceId == ResourceId(parent.suite.suiteRunId, runtime.activationId, template.Resource.ToString())
                        && effect.operation == template.Operation.ToString() && effect.purpose == purpose
                        && effect.payloadJson == FlowFixtureNativePayload.Create(definition, runtime, ordinal)
                        && effect.predecessorTicketId == (ordinal == 0 ? "" : runtime.effects[ordinal - 1].ticketId)
                        && !string.IsNullOrEmpty(effect.intentCommitId) && effect.intentRevision > 0 && effect.intentRevision <= parent.revision
                        && (effect.intentRevision != parent.revision || effect.intentCommitId == parent.commitId)
                        && effect.deadlineUtcMs == (purpose == "Acquire" ? runtime.acquireDeadlineUtcMs : runtime.releaseDeadlineUtcMs)
                        && (purpose != "Release" || releasing), "effects", "Each effect is bound to its exact template, original commit, identity, purpose and deadline.");
                    Require(ordinal == 0 || runtime.effects[ordinal - 1].state == "Observed"
                        && runtime.effects[ordinal - 1].terminal && runtime.effects[ordinal - 1].verified
                        && runtime.effects[ordinal - 1].intentRevision < effect.intentRevision,
                        "effects", "A next effect cannot precede adoption of the prior verified observation.");
                    JsonObject(effect.payloadJson); JsonObject(effect.observationJson);
                    Require(effect.state == "IntentCommitted" || effect.state == "Observed" || effect.state == "Unknown",
                        "effects.state", "Effect state is closed.");
                    if (effect.state == "IntentCommitted")
                    {
                        pending++;
                        Require(ordinal == runtime.effects.Length - 1 && runtime.activePhaseTicketId == effect.ticketId
                            && !effect.terminal && !effect.verified && effect.observationJson == "{}" && string.IsNullOrEmpty(effect.errorCode),
                            "activePhaseTicketId", "Only the final original intent may be active, with no invented observation.");
                    }
                    if (effect.state == "Unknown") Require(group.state == "Unverified", "effects", "Unknown native effects freeze the group.");
                    if (effect.state == "Observed" && (!effect.terminal || !effect.verified || !string.IsNullOrEmpty(effect.errorCode)))
                        Require(group.state == "Unverified", "effects", "An incomplete or failed native observation cannot advance the sequence.");
                }
                Require(pending <= 1 && (pending == 1 || string.IsNullOrEmpty(runtime.activePhaseTicketId)),
                    "activePhaseTicketId", "There is at most one active parent phase.");
                foreach (var resource in runtime.resources)
                {
                    var last = runtime.effects.LastOrDefault(e => e.resourceId == resource.resourceId);
                    if (last == null)
                        Require(resource.state == "Prepared" && string.IsNullOrEmpty(resource.ticketId) && !resource.terminal && !resource.verified,
                            "resources", "No native observation exists before its exact original phase.");
                    else
                        Require(resource.ticketId == last.ticketId && resource.operation == last.operation && resource.state == last.state
                            && resource.deadlineUtcMs == last.deadlineUtcMs && resource.terminal == last.terminal && resource.verified == last.verified
                            && resource.errorCode == last.errorCode && resource.payloadJson == last.payloadJson
                            && (last.state == "IntentCommitted" || resource.ownedFactsJson == last.observationJson), "resources", "Resource projection must match its latest retained original ticket.");
                }
                Require(runtime.unverifiedResourceIds.Distinct(StringComparer.Ordinal).Count() == runtime.unverifiedResourceIds.Length
                    && runtime.unverifiedResourceIds.All(id => runtime.resources.Any(r => r.resourceId == id)),
                    "unverifiedResourceIds", "Unverified resources are exact known identities.");
                bool acquireComplete = runtime.effects.Length >= definition.LifecyclePolicy.Acquire.Count
                    && runtime.effects.Take(definition.LifecyclePolicy.Acquire.Count).All(e => e.state == "Observed" && e.terminal && e.verified);
                if (group.state == "Ready") Require(acquireComplete && !releasing && pending == 0
                    && runtime.effects.Length == definition.LifecyclePolicy.Acquire.Count && runtime.cleanupOutcome == "Pending"
                    && runtime.unverifiedResourceIds.Length == 0 && string.IsNullOrEmpty(runtime.errorCode),
                    "state", "Ready requires every accepted acquire observation and no release.");
                if (group.state == "Releasing") Require(runtime.cleanupOutcome == "Pending" && runtime.unverifiedResourceIds.Length == 0
                    && string.IsNullOrEmpty(runtime.errorCode), "cleanupOutcome", "Release stays pending until every exact disposition is observed.");
                if (group.state == "Releasing" || group.state == "Completed") Require(acquireComplete && releasing,
                    "state", "Release requires complete acquisition and its original release origin.");
                if (group.state == "Completed") Require(runtime.effects.Length == all.Length
                    && runtime.effects.All(e => e.state == "Observed" && e.terminal && e.verified)
                    && runtime.cleanupOutcome == (definition.Host.ClosePolicy == "LeaveOpen" ? "PreservedByPolicy" : "Verified")
                    && runtime.unverifiedResourceIds.Length == 0 && pending == 0,
                    "cleanupOutcome", "Completed release retains verified exact dispositions; LeaveOpen is policy preservation.");
                if (group.state == "Unverified") Require(runtime.cleanupOutcome == "Unverified"
                    && runtime.unverifiedResourceIds.Length > 0 && !string.IsNullOrEmpty(runtime.errorCode),
                    "cleanupOutcome", "Frozen fixture failures retain explicit unverified resources and reason.");
                Require(group.state != "Acquiring" || !releasing && runtime.cleanupOutcome == "Pending"
                    && runtime.unverifiedResourceIds.Length == 0 && string.IsNullOrEmpty(runtime.errorCode), "state", "Acquisition cannot retain release progress.");
            }
            Require(openGroups <= 1, "state", "Only one original parent fixture activation can be open at the current Case boundary.");
            unsupported.Add("FLOW_CHECKPOINT_FIXTURE_RUNTIME_UNSUPPORTED");
        }
        private static void Require(bool value, string path, string message) =>
            FlowCheckpointChecks.Require(value, "FLOW_CHECKPOINT_FIXTURE_RUNTIME_INVALID", "fixtureGroups." + path, message);
    }
}
