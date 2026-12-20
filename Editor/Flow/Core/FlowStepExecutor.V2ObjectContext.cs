using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    public sealed partial class FlowStepExecutor
    {
        private FlowCaseContext _v2ObjectCase;
        private readonly Dictionary<string, FlowJsonValue> _v2ObjectValues = new(StringComparer.Ordinal);
        private int _v2ObjectCharacters, _v2ObjectScannedCursor;
        private FlowPredicateEvaluator _v2BindingEvaluator;
        private FlowPlan _v2BindingPlan;

        private FlowPredicateEvaluator V2BindingEvaluator
        {
            get
            {
                if (!ReferenceEquals(_v2BindingPlan, _v2Plan))
                { _v2BindingPlan = _v2Plan; _v2BindingEvaluator = new FlowPredicateEvaluator(_v2Plan); }
                return _v2BindingEvaluator;
            }
        }
        private FlowJsonValue V2Object(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) throw new FormatException("Expected nonempty JSON.");
            if (json == "{}") return FlowJsonValue.EmptyObject;
            if (_v2ObjectValues.TryGetValue(json, out var cached)) return cached;
            var value = FlowJsonValue.FromNode(FlowJsonCodec.ParseJson(json));
            V2RememberObject(json, value); return value;
        }
        private void V2RememberObject(string json, FlowJsonValue value)
        {
            if (_v2ObjectValues.ContainsKey(json)) return;
            if (json.Length > 4 * 1024 * 1024) return;
            if (_v2ObjectValues.Count >= 512 || _v2ObjectCharacters + json.Length > 4 * 1024 * 1024)
            { _v2ObjectValues.Clear(); _v2ObjectCharacters = 0; }
            _v2ObjectValues.Add(json, value); _v2ObjectCharacters += json.Length;
        }
        private FlowJsonValue V2EffectiveArguments(FlowAction action, string boundInputs)
        {
            var arguments = V2Object(action.ArgumentsJson);
            var inputs = V2Object(boundInputs);
            if (arguments.Kind != "object")
            {
                if (inputs.Properties.Count != 0) throw new FormatException("FLOW_OBJECT_BINDINGS_REQUIRE_OBJECT");
                return arguments;
            }
            var fields = arguments.Properties.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            foreach (var field in inputs.Properties) fields[field.Key] = field.Value;
            var defaults = V2Object(action.MetadataJson).Property("argumentSchema")?.Property("properties");
            if (defaults != null)
                foreach (var field in defaults.Properties)
                    if (!fields.ContainsKey(field.Key) && field.Value.Property("default") is FlowJsonValue fallback)
                        fields.Add(field.Key, fallback);
            return FlowJsonValue.Object(fields);
        }
        private void V2RequireObjectCase(string runId)
        {
            RequireOwnerThread();
            if (_suiteStorageDisposed || V2Child?.header.runId != runId)
                throw new InvalidOperationException("FLOW_OBJECT_CASE_CLOSED");
        }
        private FlowStepRecord V2ObjectRecord(string runId, int index)
        {
            V2RequireObjectCase(runId);
            return _v2Callback != null && _v2Callback.RecordIndex == index
                ? _v2Callback.Record : V2Child.header.steps[index];
        }
        private FlowJsonValue V2ReadObjectShared(string runId)
        {
            V2RequireObjectCase(runId);
            return _v2Callback?.SharedValues != null ? FlowJsonValue.Object(_v2Callback.SharedValues)
                : V2Object((_v2Callback?.Parent.activeChild ?? V2Child).header.sharedCheckpointJson);
        }
        private void V2WriteObjectShared(string runId, string key, FlowJsonValue value)
        {
            V2RequireObjectCase(runId);
            var scope = V2RequireWritable(runId, V2Record.instanceId);
            if (string.IsNullOrWhiteSpace(key)) throw new ArgumentException("Shared key must be nonempty.");
            if (key == FlowFocusBudgetLedger.SharedKey) throw new InvalidOperationException("FLOW_FOCUS_BUDGET_OWNER_REQUIRED");
            scope.SharedValues ??= V2Object(scope.Parent.activeChild.header.sharedCheckpointJson).Properties
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            if (value == null) scope.SharedValues.Remove(key);
            else scope.SharedValues[key] = value;
            scope.Changed = true;
        }
        private void V2PublishObject(string runId, string instanceId, string key, FlowJsonValue value)
        {
            var scope = V2RequireWritable(runId, instanceId);
            if (scope.Record.outputsCommitted || scope.Record.stage != "Executing" && scope.Record.stage != "Cleaning")
                throw new InvalidOperationException("STEP_OUTPUT_PUBLICATION_CLOSED");
            var schema = V2Object(V2Action.MetadataJson).Property("outputSchema")?.Property("properties")?.Property(key);
            if (string.IsNullOrWhiteSpace(key) || schema == null) throw new FormatException("Output key is not declared.");
            FlowJsonSchema.Validate(value.Node, schema.Node, V2Action.StepId + ".output." + key);
            scope.OutputValues ??= V2Object(scope.Record.pendingOutputsJson).Properties
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            scope.OutputValues[key] = value; scope.Changed = true;
        }
        private void V2FlushObjectDraft(V2CallbackDraft draft)
        {
            if (draft.SharedValues != null)
            {
                var value = FlowJsonValue.Object(draft.SharedValues);
                string json = FlowCanonicalJson.Write(value.Node);
                draft.Parent.activeChild.header.sharedCheckpointJson = json;
                V2RememberObject(json, value); draft.SharedValues = null;
            }
            if (draft.OutputValues != null)
            {
                var value = FlowJsonValue.Object(draft.OutputValues);
                string json = FlowCanonicalJson.Write(value.Node);
                draft.Record.pendingOutputsJson = json;
                V2RememberObject(json, value); draft.OutputValues = null;
            }
        }
        private FlowStepContext V2ObjectContext(FlowActionBindingResult preparing = null)
        {
            string runId = V2Child.header.runId;
            if (_v2ObjectCase == null || _v2ObjectCase.RunId != runId)
            {
                _v2ObjectValues.Clear(); _v2ObjectCharacters = 0; _v2ObjectScannedCursor = 0;
                var selection = _v2Plan.Suite.Selection.Single(item => item.SelectionId == V2Child.control.selectionId);
                _v2ObjectCase = new FlowCaseContext(runId, selection.SelectionId, V2Child.control.caseActivationId,
                    _v2Plan.Cases.Single(item => item.CaseId == selection.CaseId), V2Object(selection.InputsJson),
                    new FlowCaseState(() => V2ReadObjectShared(runId), (key, value) => V2WriteObjectShared(runId, key, value)));
            }
            // Reconstruct prior views after Reload from accepted frozen inputs, never resolve outputs again.
            for (; _v2ObjectScannedCursor <= V2Child.header.cursor; _v2ObjectScannedCursor++)
            {
                int index = _v2ObjectScannedCursor;
                var occurrence = V2Child.occurrences.Single(item => item.recordIndex == index);
                var record = V2Child.header.steps[index];
                if (_v2ObjectCase.Steps.ContainsKey(record.instanceId)) continue;
                bool current = index == V2Child.header.cursor;
                if (!record.inputsFrozen && !(current && preparing != null)) continue;
                VerifyFrozenInputEvidence(record);
                var action = (FlowAction)V2FindNode(occurrence.nodeId);
                string instanceId = record.instanceId;
                var context = new FlowStepContext(_v2ObjectCase, instanceId, occurrence.nodeId,
                    V2EffectiveArguments(action, current && preparing != null ? preparing.InputsJson : record.boundInputsJson),
                    () => V2Object(V2ObjectRecord(runId, index).checkpointJson),
                    () => { V2RequireObjectCase(runId); var accepted = V2Child.header.steps[index];
                        return accepted.outputsCommitted ? V2Object(accepted.outputsJson) : FlowJsonValue.EmptyObject; },
                    value => { var scope = V2RequireWritable(runId, instanceId);
                        if (value.Kind != "object") throw new FormatException("Checkpoint must be an object.");
                        scope.Record.checkpointJson = value.ToJson(); scope.Changed = true; },
                    (key, value) => V2PublishObject(runId, instanceId, key, value));
                _v2ObjectCase.Add(context);
            }
            if (!_v2ObjectCase.Steps.TryGetValue(V2Record.instanceId, out var active))
                throw new InvalidOperationException("FLOW_OBJECT_ARGUMENTS_NOT_FROZEN");
            return active;
        }
    }
}
