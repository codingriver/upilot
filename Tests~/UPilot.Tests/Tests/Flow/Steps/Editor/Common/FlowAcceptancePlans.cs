#if UNITY_EDITOR && UPILOT
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CodingRiver.UPilot.Flow;
using UnityEngine;
using Newtonsoft.Json.Linq;
namespace CodingRiver.UPilot.Acceptance
{
    internal static class FlowAcceptancePlans
    {
        // Authoring helpers for this project's fixtures. No v1 wire document is accepted.
        internal static string Arguments(string step, string value)
        {
            if (step == "acceptance.thin_wait_input_idle") return "{}";
            if (step.StartsWith("acceptance.", StringComparison.Ordinal)
                && !step.StartsWith("acceptance.runtime_input_reload_policy_", StringComparison.Ordinal))
                return new JValue(value ?? "").ToString(Newtonsoft.Json.Formatting.None);
            if (step == "upilot.open_scene" || step == "upilot.enter_play_mode" || step == "upilot.enter_edit_mode")
                return string.IsNullOrEmpty(value) ? "{}" : new JObject { ["scenePath"] = value }.ToString(Newtonsoft.Json.Formatting.None);
            if (step == "upilot.wait_seconds")
                return new JObject { ["seconds"] = double.Parse(value, System.Globalization.CultureInfo.InvariantCulture) }.ToString(Newtonsoft.Json.Formatting.None);
            if (step == "upilot.console_capture_start") return "{}";
            return value;
        }
        internal static string Build(FlowStepPlan definition)
        {
            JObject Action(FlowStepItem step)
            {
                var node = new JObject { ["kind"] = "Action", ["nodeId"] = step.instanceId,
                    ["stepId"] = step.stepId, ["arguments"] = JToken.Parse(step.arguments),
                    ["cleanupTimeoutMs"] = (long)Math.Ceiling(step.cleanupTimeoutSeconds * 1000), ["allowSkipped"] = step.allowSkipped };
                if (step.timeoutSeconds >= 0) node["timeoutMs"] = (long)Math.Ceiling(step.timeoutSeconds * 1000);
                if (step.pollIntervalSeconds >= 0) node["pollIntervalMs"] = Math.Max(1L, (long)Math.Ceiling(step.pollIntervalSeconds * 1000));
                return node;
            }
            JObject Sequence(string name, string phase) => new JObject { ["kind"] = "Sequence", ["nodeId"] = name,
                ["children"] = new JArray(definition.steps.Where(item => item.phase == phase).Select(Action)) };
            var entry = new JObject { ["caseId"] = "case", ["normal"] = Sequence("normal", "Normal"), ["finally"] = Sequence("finally", "Finally") };
            if (definition.logPolicy?.Length > 0) entry["logPolicy"] = JArray.Parse("[" + string.Join(",", definition.logPolicy.Select(rule => JsonUtility.ToJson(rule))) + "]");
            return new JObject { ["format"] = "upilot.flow", ["schemaVersion"] = 2, ["name"] = "UPilot acceptance",
                ["budget"] = new JObject { ["totalMs"] = 3600000 }, ["caseDefinitions"] = new JArray(entry),
                ["selection"] = new JArray(new JObject { ["selectionId"] = "case/default", ["caseId"] = "case", ["inputs"] = new JObject() }) }
                .ToString(Newtonsoft.Json.Formatting.None);
        }
        [Serializable] internal sealed class Occurrence { public string nodeId, instanceId; public int recordIndex; }
        [Serializable] internal sealed class Occurrences { public string contract, runId, operationId; public Occurrence[] entries; }
        internal static string Instance(string run, string operation, string node, bool allowUndispatched = false)
        {
            var snapshot = JsonUtility.FromJson<Occurrences>(FlowExecutionService.CurrentCaseOccurrencesJson(run, operation));
            if (snapshot?.contract != "upilot.flow.case-occurrences/1" || snapshot.runId != run || snapshot.operationId != operation)
                throw new InvalidOperationException("ACCEPTANCE_OCCURRENCE_IDENTITY_UNVERIFIED");
            var matches = snapshot.entries.Where(x => x.nodeId == node || x.instanceId == node).ToArray();
            if (matches.Length == 0 && allowUndispatched) return null;
            if (matches.Length != 1) throw new InvalidOperationException("ACCEPTANCE_OCCURRENCE_AMBIGUOUS");
            return matches[0].instanceId;
        }
    }
    /// <summary>Fixture Step authoring only. The native owner commits phases, resources and results.</summary>
    public abstract class AcceptanceCommittedStepBase : FlowPhasedStepBase, IFlowPhaseContinuationStep, IFlowStepMetadataProvider
    {
        public virtual FlowStepMetadata DescribeMetadata() => new() { argumentEncoding = "json", argumentSchema = "{\"type\":\"string\"}" };
        protected virtual string ReadArgument(string json) => JToken.Parse(json).Value<string>();
        protected virtual string ValidateArgument(string runId, string instanceId, string contextJson, string argument) => ValidationOk();
        public sealed override string Validate(string runId, string instanceId, string contextJson, string arguments) =>
            ValidateArgument(runId, instanceId, contextJson, ReadArgument(arguments));
        private readonly List<string> _artifacts = new();
        private bool _applied;
        private int _observation;
        public sealed override void Execute(string runId, string instanceId, string contextJson, string arguments) =>
            ProposePhase(runId, instanceId, "fixture-apply", "acceptance.fixture.apply");
        public sealed override void ExecuteCommittedPhase(FlowCommittedPhase phase)
        {
            if (phase.Operation == "acceptance.fixture.apply")
            {
                RequirePhase(phase, "acceptance.fixture.apply"); _applied = true;
                Apply(phase.RunId, phase.InstanceId, phase.ContextJson, ReadArgument(phase.Arguments));
            }
            else
            {
                RequirePhase(phase, "acceptance.fixture.observe");
                ApplyObservation(phase.RunId, phase.InstanceId, phase.ContextJson, ReadArgument(phase.Arguments));
            }
        }
        protected abstract void Apply(string runId, string instanceId, string contextJson, string arguments);
        protected virtual bool ObservationReady(string runId, string instanceId, string contextJson, string arguments) => false;
        protected virtual void ApplyObservation(string runId, string instanceId, string contextJson, string arguments) =>
            throw new InvalidOperationException("ACCEPTANCE_OBSERVATION_NOT_IMPLEMENTED");
        public void PlanNextPhase(FlowPhaseContinuation continuation)
        {
            var previous = continuation.PreviousPhase;
            if (!_applied || !IsRunning || !ObservationReady(previous.RunId, previous.InstanceId, continuation.ContextJson, ReadArgument(continuation.Arguments))) return;
            ProposePhase(previous.RunId, previous.InstanceId, "fixture-observation-" + ++_observation,
                "acceptance.fixture.observe", predecessorTicketId: previous.TicketId);
        }
        // Returns a proposed destination only. Poll reports success after verified native resource adoption.
        protected new string WriteJsonArtifact(string runId, string instanceId, string kind, string fileName, string content)
        {
            if (string.IsNullOrWhiteSpace(fileName) || Path.GetFileName(fileName) != fileName || fileName == "." || fileName == "..")
                throw new ArgumentException("ACCEPTANCE_ARTIFACT_FILE_NAME_INVALID");
            string path = UPilotOutputPaths.AcceptanceReports + "/Flow/" + runId + "/" + instanceId + "/" + fileName;
            var receipt = ProposeJsonArtifact(runId, instanceId, "artifact-" + _artifacts.Count, kind, path, content);
            _artifacts.Add(receipt.ResourceId); return path;
        }
        public sealed override string Poll(string runId, string instanceId, string contextJson, string arguments)
        {
            foreach (string id in _artifacts)
            {
                var observation = ObserveResource(runId, instanceId, id);
                if (!string.IsNullOrEmpty(observation.ErrorCode)) return ResultJson("Failed", observation.ErrorCode);
                if (!observation.Terminal || !observation.Verified) return ResultJson("Running");
            }
            return base.Poll(runId, instanceId, contextJson, arguments);
        }
    }
}
#endif
