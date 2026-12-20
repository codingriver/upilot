using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace CodingRiver.UPilot.Flow.Core
{
    public sealed partial class FlowStepExecutor
    {
        // Private location binding in the existing QueueV2Parent. This stores no independent execution state.
        private sealed class V2FixtureNativeBinding
        {
            internal FlowResourceCheckpoint Resource;
            internal FlowFixtureEffectCheckpoint Effect;
        }
        private V2FixtureNativeBinding V2BindFixtureNative(FlowSuiteCheckpointV2 candidate, int index, string resourceId)
        {
            if (_acceptedV2?.phaseProtocolVersion != 3 || candidate.phaseProtocolVersion != 3
                || index < 0 || index >= _acceptedV2.fixtureGroups.Length || candidate.activeChild != null
                || _acceptedV2.activeChild != null || _v2SafetyStop || _host.IsCompiling || _v2CancelRequested)
                throw new InvalidOperationException("FLOW_FIXTURE_NATIVE_SCOPE_FORBIDDEN");
            var original = _acceptedV2.fixtureGroups[index]; var next = candidate.fixtureGroups[index];
            var definition = _v2Plan.Suite.FixtureGroups[index]; int cursor = _acceptedV2.suite.cursor;
            if (original.state == "Acquiring" && (cursor < definition.SelectionStartOrdinal || cursor >= definition.SelectionEndOrdinalExclusive
                    || _acceptedV2.suite.cancelRequested || _acceptedV2.pause.mode != "Running")
                || original.state == "Releasing" && cursor < definition.SelectionEndOrdinalExclusive && !_acceptedV2.suite.cancelRequested && string.IsNullOrEmpty(_acceptedV2.suite.pendingCompletionStatus))
                throw new InvalidOperationException("FLOW_FIXTURE_NATIVE_CASE_BOUNDARY_MISMATCH");
            if (original.state != "Acquiring" && original.state != "Releasing" || original.state != next.state
                || original.runtime.activationId != next.runtime.activationId || original.runtime.activePhaseTicketId != next.runtime.activePhaseTicketId)
                throw new InvalidDataException("FLOW_FIXTURE_NATIVE_ACTIVATION_MISMATCH");
            var effect = next.runtime.effects.Single(e => e.ticketId == next.runtime.activePhaseTicketId);
            var accepted = original.runtime.effects.Single(e => e.ticketId == effect.ticketId);
            var resource = next.runtime.resources.Single(r => r.resourceId == resourceId);
            if (effect.state != "IntentCommitted" || accepted.state != "IntentCommitted" || resource.recordIndex != -2
                || resource.ticketId != effect.ticketId || effect.resourceId != resourceId || effect.intentRevision > _acceptedV2.revision
                || effect.intentRevision != accepted.intentRevision || effect.intentCommitId != accepted.intentCommitId
                || effect.operation != accepted.operation || effect.payloadJson != accepted.payloadJson || effect.deadlineUtcMs != accepted.deadlineUtcMs
                || (_v2LastFence?.callbackDispatched == true && _v2LastFence.phaseTicketId == effect.ticketId))
                throw new InvalidOperationException("FLOW_FIXTURE_NATIVE_DISPATCH_UNKNOWN");
            return new V2FixtureNativeBinding { Resource = resource, Effect = effect };
        }

        // The original parent slot dispatches one retained fixture ticket. Provider support is checked by the original host.
        // Acceptance, case boundaries, exact-lease restore and reporting share this same owner and fixed reserves.
        private void V2DispatchFixturePhase(int index)
        {
            RequireOwnerThread(); V2RequireAdmission(true);
            if (_suiteStorageWork != null) throw new InvalidOperationException("SUITE_STORAGE_OCCUPIED");
            var group = _acceptedV2.fixtureGroups[index]; var runtime = group.runtime;
            var effect = runtime.effects.Single(e => e.ticketId == runtime.activePhaseTicketId);
            var resource = runtime.resources.Single(r => r.resourceId == effect.resourceId);
            var definition = _v2Plan.Suite.FixtureGroups[index];
            var request = new FlowNativeResourceRequest(_acceptedV2.suite.suiteRunId, _acceptedV2.suite.operationId,
                runtime.activationId, resource.resourceId, (FlowNativeResourceKind)Enum.Parse(typeof(FlowNativeResourceKind), resource.kind),
                effect.payloadJson, effect.deadlineUtcMs);
            var phase = new FlowCommittedResourcePhase(request,
                (FlowNativeResourceOperation)Enum.Parse(typeof(FlowNativeResourceOperation), effect.operation), effect.ticketId, resource.ownedFactsJson);
            var provider = V2Host.NativeResources ?? throw new InvalidOperationException("FLOW_FIXTURE_PROVIDER_UNSUPPORTED");
            var candidate = FlowExecutionDraft.Create(_acceptedV2);
            QueueV2Parent(candidate, "ParentFixtureNativeObservation", effect.deadlineUtcMs, evidenceOnly: true,
                actionAdmission: true, parentFixtureIndex: index, nativeResourceId: resource.resourceId,
                nativeStart: (guard, release, worker, action) => {
                    if (provider is IFlowV2NativeResourceAsync asynchronous)
                        return asynchronous.ExecuteCommittedAsync(phase, guard, release, worker, action);
                    guard();
                    return Task.FromResult(provider.ExecuteCommitted(phase, guard));
                },
                nativeResult: (parent, observed) => FlowFixtureRuntimeTransitions.ApplyObservation(parent, definition, index, effect.ticketId, observed));
        }

        private int V2CurrentFixtureIndex(FlowSuiteCheckpointV2 parent)
        {
            if (parent?.phaseProtocolVersion != 3) return -1;
            for (int i = 0; i < _v2Plan.Suite.FixtureGroups.Count; i++)
            {
                var definition = _v2Plan.Suite.FixtureGroups[i];
                if (parent.suite.cursor >= definition.SelectionStartOrdinal && parent.suite.cursor < definition.SelectionEndOrdinalExclusive) return i;
            }
            return -1;
        }

        public void SaveFixtureSharedValue(string runId, string instanceId, string activationId,
            long expectedRevision, string key, string valueJson)
        {
            var scope = V2RequireWritable(runId, instanceId);
            int index = V2CurrentFixtureIndex(_acceptedV2);
            if (index < 0 || scope.Parent.activeChild == null || !scope.Writable)
                throw new InvalidOperationException("FLOW_FIXTURE_SHARED_WRITE_FORBIDDEN");
            var original = _acceptedV2.fixtureGroups[index];
            if (original.state != "Ready" || original.runtime.activationId != activationId || original.sharedStateRevision != expectedRevision
                || expectedRevision == long.MaxValue)
                throw new InvalidOperationException("FLOW_FIXTURE_SHARED_REVISION_MISMATCH");
            FlowFixtureRuntimeTransitions.WriteShared(scope.Parent.fixtureGroups[index], _v2Plan.Suite.FixtureGroups[index], key, valueJson);
            scope.FixtureSharedIndex = index; scope.Changed = true;
        }

        private string V2ContextJson() => V2ContextJson(_acceptedV2);
        private string V2ContextJson(FlowSuiteCheckpointV2 parent) => V2ContextFactory(parent)();
        private Func<string> V2ContextFactory(FlowSuiteCheckpointV2 parent)
        {
            var settings = parent.acceptedPlan.executionSettingsJson == null ? null : V2Object(parent.acceptedPlan.executionSettingsJson);
            int index = V2CurrentFixtureIndex(parent);
            var group = index < 0 ? null : parent.fixtureGroups[index];
            var definition = index < 0 ? null : _v2Plan.Suite.FixtureGroups[index];
            return () => V2BuildContextJson(parent, settings, group, definition);
        }
        private static string V2BuildContextJson(FlowSuiteCheckpointV2 parent, FlowJsonValue settings,
            FlowFixtureGroupCheckpoint group, FlowFixtureGroup definition)
        {
            var child = parent.activeChild;
            var root = FlowStepContextJson.CreateNode(child.header, child.header.cursor);
            FlowCaseOutcomeContextJson.AppendTo(root, child);
            FlowSourceOccurrenceContextJson.AppendTo(root, child);
            if (settings != null) FlowJsonCodec.SetProperty(root, "executionSettings", settings.Node);
            if (group != null) FlowFixtureContextJson.AppendTo(root, group, definition);
            return FlowJsonCodec.WriteJson(root);
        }
    }
}
