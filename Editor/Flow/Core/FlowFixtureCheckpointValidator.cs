using System;
using System.Collections.Generic;

namespace CodingRiver.UPilot.Flow.Core
{
    // Pure retained-definition checks. No acquired lease, dispatch or runtime permission exists in this protocol slice.
    internal static class FlowFixtureCheckpointValidator
    {
        internal static void Validate(FlowSuiteCheckpointV2 envelope, FlowPlan plan, IList<string> unsupported)
        {
            var definitions = plan.Suite.FixtureGroups;
            if (definitions.Count == 0)
            {
                Require(envelope.phaseProtocolVersion < FlowFixtureGroup.ParentProtocolVersion && envelope.fixtureGroups == null,
                    "fixtureGroups", "Fixture-free checkpoints retain their original protocol and raw field set.");
                return;
            }
            if (definitions[0].DefinitionContractVersion == FlowFixtureGroup.RuntimeContractVersion)
            { FlowFixtureRuntimeValidator.Validate(envelope, plan, unsupported); return; }
            Require(envelope.phaseProtocolVersion == FlowFixtureGroup.ParentProtocolVersion && envelope.fixtureGroups != null
                && envelope.fixtureGroups.Length == definitions.Count, "fixtureGroups", "Every accepted fixture declaration requires its original protocol-two retained group.");
            var suite = envelope.suite;
            Require(envelope.activeChild == null && suite.cursor == 0 && !suite.terminal && suite.stage == "BetweenCases"
                && suite.status == "Running" && !suite.childInitializationCompleted && !suite.cancelRequested
                && string.IsNullOrEmpty(suite.pendingCompletionStatus) && string.IsNullOrEmpty(suite.pendingCompletionCode)
                && string.IsNullOrEmpty(suite.pendingCompletionDetail),
                "suite", "Fixture runtime is not enabled: only the initial retained parent is structurally supported.");
            var pause = envelope.pause;
            Require(pause != null && pause.mode == "Running" && pause.commands != null && pause.commands.Length == 0
                && !pause.caseBoundaryStop && string.IsNullOrEmpty(pause.grantId) && string.IsNullOrEmpty(pause.grantedOccurrenceId),
                "pause", "A definition-only checkpoint cannot retain a control dispatch or permit.");
            for (int index = 0; index < definitions.Count; index++)
            {
                var declared = definitions[index]; var retained = envelope.fixtureGroups[index];
                string path = "fixtureGroups[" + index + "]";
                Require(retained != null && retained.groupId == declared.GroupId, path + ".groupId", "Fixture order and identity must match the sole accepted definition.");
                Require(retained.runtime == null && retained.state == "NotAcquired" && retained.sharedStateRevision == 0,
                    path, "A definition-only fixture cannot claim acquired resources, release, dispatch or shared mutations.");
                FlowPlanCompiler.CheckSharedStateInput(retained.sharedStateJson);
                FlowCanonicalJson.RequireUnicodeText(retained.sharedStateJson);
                FlowJsonCodec.ValidateArtifactJson(retained.sharedStateJson);
                var state = FlowJsonCodec.ParseObject(retained.sharedStateJson);
                FlowJsonSchema.Validate(state, FlowJsonSchema.Parse(declared.SharedStateSchemaJson));
                Require(FlowCanonicalJson.Write(state) == retained.sharedStateJson && retained.sharedStateJson == declared.SharedStateDefaultsJson,
                    path + ".sharedStateJson", "An unacquired fixture retains the exact accepted canonical defaults.");
            }
            unsupported.Add("FLOW_CHECKPOINT_FIXTURE_RUNTIME_UNSUPPORTED");
        }
        private static void Require(bool condition, string path, string message) =>
            FlowCheckpointChecks.Require(condition, "FLOW_CHECKPOINT_FIXTURE_INVALID", path, message);
    }
}
