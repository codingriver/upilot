using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    // Receipt structure is not a Session dispatch claim, current admission, or proof of native completion.
    internal static class FlowCheckpointRuntimeValidator
    {
        internal static void ValidateParent(FlowSuiteCheckpointV2 envelope, IList<string> unsupported)
        {
            Require(envelope.phaseProtocolVersion >= 0 && envelope.phaseProtocolVersion <= FlowFixtureGroup.RuntimeParentProtocolVersion, "$", "Unknown phase protocol.");
            Require(envelope.phaseProtocolVersion >= FlowFixtureGroup.ParentProtocolVersion
                ? envelope.fixtureGroups != null && envelope.fixtureGroups.Length > 0 : envelope.fixtureGroups == null,
                "fixtureGroups", "Only fixture protocol two can carry nonempty fixture checkpoint declarations.");
            if (envelope.phaseProtocolVersion == 0)
            {
                Require(envelope.pause == null && (envelope.activeChild == null || (envelope.activeChild.actionRuntime == null
                    && envelope.activeChild.phaseReceipts == null && envelope.activeChild.resourceReceipts == null && string.IsNullOrEmpty(envelope.activeChild.consolePolicyJson))), "$", "Legacy shape cannot carry new runtime fields.");
                unsupported.Add("FLOW_CHECKPOINT_PHASE_PROTOCOL_ZERO_READ_ONLY");
                return;
            }
            var pause = envelope.pause;
            Require(pause != null && OneOf(pause.mode, "Running", "PauseRequested", "Paused", "SingleStep")
                && pause.commands != null && pause.commands.Length <= 256, "pause", "An exact supported pause mode and command list are required.");
            var commands = new HashSet<string>(StringComparer.Ordinal);
            foreach (var command in pause.commands)
                Require(command != null && Present(command.commandId) && command.commandId.Length <= 128 && commands.Add(command.commandId)
                    && OneOf(command.kind, "Pause", "Resume", "SingleStep")
                    && (command.kind == "SingleStep" ? Present(command.grantId) : string.IsNullOrEmpty(command.grantId)), "pause.commands", "Control commands must retain unique identities and supported kinds.");
            if (Present(pause.grantId))
                Require(pause.commands.Count(command => command.kind == "SingleStep" && command.grantId == pause.grantId) == 1,
                    "pause", "The current permit must retain its one original SingleStep command.");
            if (pause.mode == "SingleStep") Require(Present(pause.grantId), "pause", "SingleStep requires its retained original permit.");
            if (Present(pause.grantedOccurrenceId))
                Require(Present(pause.grantId), "pause", "A granted occurrence needs its original grant identity.");
        }

        internal static void ValidateChild(FlowCheckpointBinding binding)
        {
            if (binding.Envelope.phaseProtocolVersion == 0) return;
            var child = binding.Envelope.activeChild;
            Require(child.actionRuntime != null && child.phaseReceipts != null && child.resourceReceipts != null,
                "activeChild", "Protocol one requires all explicit receipt arrays.");
            Require(child.consolePolicyJson != null, "activeChild.consolePolicyJson", "Protocol one requires its explicit console policy export bytes.");
            ValidateConsolePolicy(child);
            var records = child.header.steps;
            var runtime = new HashSet<int>();
            foreach (var item in child.actionRuntime)
            {
                Require(item != null, "activeChild.actionRuntime", "Null runtime receipt.");
                Bound(binding, item.recordIndex, item.occurrenceId, "activeChild.actionRuntime");
                Require(runtime.Add(item.recordIndex) && item.observationRevision >= 0 && item.plannedObservationRevision >= 0
                    && item.plannedObservationRevision <= item.observationRevision,
                    "activeChild.actionRuntime", "Runtime receipts must be unique and retain nonnegative observation revisions.");
                Require((!item.executeObserved || item.executeDispatched) && (!item.cancelObserved || item.cancelDispatched),
                    "activeChild.actionRuntime", "An observed callback must retain its original dispatch intent; a dispatch intent alone never proves observation.");
            }
            Require(runtime.Count == child.occurrences.Length, "activeChild.actionRuntime", "Every materialized Action retains exactly one dispatch/observation receipt.");
            var phases = new Dictionary<string, FlowPhaseCheckpoint>(StringComparer.Ordinal);
            var keys = new HashSet<string>(StringComparer.Ordinal);
            long ordinal = 0;
            foreach (var phase in child.phaseReceipts)
            {
                Require(phase != null, "activeChild.phaseReceipts", "Null phase receipt.");
                Bound(binding, phase.recordIndex, phase.occurrenceId, "activeChild.phaseReceipts");
                Require(Present(phase.ticketId) && !phases.ContainsKey(phase.ticketId) && Present(phase.phaseKey)
                    && Present(phase.operation) && phase.ordinal == ordinal++
                    && phase.ticketId == phase.occurrenceId + "/phase/" + phase.ordinal.ToString(CultureInfo.InvariantCulture)
                    && keys.Add(phase.occurrenceId.Length.ToString(CultureInfo.InvariantCulture) + ":" + phase.occurrenceId + phase.phaseKey)
                    && OneOf(phase.state, "IntentCommitted", "Observed", "Unknown")
                    && OneOf(phase.purpose, "Business", "Cancellation", "Cleanup"), "activeChild.phaseReceipts", "Phase identity, order and closed state are required.");
                var retained = binding.Occurrences[phase.occurrenceId];
                var action = (FlowAction)binding.Nodes[retained.nodeId].Node;
                var record = records[phase.recordIndex];
                long origin = phase.purpose == "Business" ? record.admissionStartedAtUtcMs : record.cleanupStartedAtUtcMs;
                long budget = phase.purpose == "Business" ? action.TimeoutMs : action.CleanupTimeoutMs;
                long cap = child.header.caseDeadlineUtcMs;
                if (binding.Case.FinallyTimeoutMs > 0)
                    cap = phase.purpose == "Business"
                        ? retained.phase == "Normal" ? FlowCaseTiming.NormalDeadline(child.header, binding.Case, binding.Selection) : FlowCaseTiming.ShutdownDeadline(child.header)
                        : child.header.finallyDeadlineUtcMs > 0 && origin >= child.header.finallyDeadlineUtcMs - FlowCaseTiming.ShutdownWindowMs(binding.Case, binding.Selection)
                            ? FlowCaseTiming.ShutdownDeadline(child.header) : child.header.caseDeadlineUtcMs;
                if (phase.purpose == "Business")
                    foreach (var coordinate in retained.loopAncestry)
                    {
                        var loop = (FlowBoundedLoop)binding.Nodes[coordinate.nodeId].Node;
                        if (!loop.TimeoutMs.HasValue) continue;
                        var timing = binding.Control.LoopTimings.SingleOrDefault(item => item.ActivationId == coordinate.activationId);
                        Require(timing != null && timing.NodeId == coordinate.nodeId && timing.StartedAtUtcMs <= origin,
                            "activeChild.phaseReceipts", "Business phase must retain its original timed-loop activation receipt.");
                        cap = Math.Min(cap, timing.DeadlineUtcMs);
                    }
                Require(origin > 0 && phase.deadlineUtcMs == Math.Min(cap, checked(origin + budget)),
                    "activeChild.phaseReceipts", "Phase deadline must equal its original occurrence execution or cleanup budget.");
                Json(phase.payloadJson, "activeChild.phaseReceipts.payloadJson");
                phases.Add(phase.ticketId, phase);
            }
            foreach (var phase in child.phaseReceipts)
            {
                if (!Present(phase.predecessorTicketId)) continue;
                Require(phases.TryGetValue(phase.predecessorTicketId, out var previous)
                    && previous.recordIndex == phase.recordIndex && previous.occurrenceId == phase.occurrenceId
                    && previous.ordinal < phase.ordinal && (previous.state == "Observed"
                        || phase.state == "Unknown" && previous.state == "Unknown"
                            && OneOf(records[phase.recordIndex].outcome.ToString(), "Failed", "Canceled", "TimedOut")),
                    "activeChild.phaseReceipts", "A continuation must follow its exact observed predecessor in the same occurrence.");
            }
            var resources = new HashSet<string>(StringComparer.Ordinal);
            foreach (var resource in child.resourceReceipts)
            {
                Require(resource != null && Present(resource.resourceId) && resources.Add(resource.resourceId)
                    && OneOf(resource.kind, "Capture", "Snapshot", "Gizmos", "Artifact", "AssetTransfer", "UnityTestRun", "Workspace", "MethodTiming", "MethodTrace")
                    && OneOf(resource.operation, "Prepare", "Acquire", "Observe", "Release", "Verify", "Import", "TestExecute", "TestCancel")
                    && OneOf(resource.state, "Prepared", "IntentCommitted", "Observed", "Unknown"),
                    "activeChild.resourceReceipts", "Owned resources must have unique identities and supported closed states.");
                Require(resource.recordIndex >= -1 && resource.recordIndex < records.Count,
                    "activeChild.resourceReceipts", "A resource must reference its original record or the Case resource scope.");
                if (resource.recordIndex >= 0)
                    Require(resource.instanceId == records[resource.recordIndex].instanceId,
                        "activeChild.resourceReceipts", "An Action resource cannot change its owning instance.");
                else
                    Require(OneOf(resource.kind, "Capture", "Gizmos", "Workspace", "MethodTiming", "MethodTrace") && Present(resource.instanceId)
                        && records.Count(record => record.instanceId == resource.instanceId) == 1,
                        "activeChild.resourceReceipts", "Case resources retain their exact creating Action and supported ownership kind.");
                string prefix = (resource.recordIndex < 0 ? child.header.runId : resource.instanceId)
                    + "/resource/" + resource.kind + "/";
                Require(resource.resourceId.StartsWith(prefix, StringComparison.Ordinal)
                    && Present(resource.resourceId.Substring(prefix.Length))
                    && resource.resourceId.Length - prefix.Length <= 128,
                    "activeChild.resourceReceipts", "Resource identity must retain its exact owner, kind and original key.");
                Require(resource.kind == "UnityTestRun"
                    ? OneOf(resource.operation, "TestExecute", "TestCancel", "Observe", "Release")
                    : !OneOf(resource.operation, "TestExecute", "TestCancel"),
                    "activeChild.resourceReceipts", "Official test operations belong only to their exact UnityTestRun resource.");
                Require(resource.operation != "Import" || resource.kind == "AssetTransfer" || resource.kind == "Workspace",
                    "activeChild.resourceReceipts", "Import is an AssetTransfer operation only.");
                Deadline(child.header, resource.deadlineUtcMs, "activeChild.resourceReceipts");
                Require(resource.state == "Prepared" || Present(resource.ticketId), "activeChild.resourceReceipts", "Committed resource work requires its retained typed ticket.");
                Json(resource.ownedFactsJson, "activeChild.resourceReceipts.ownedFactsJson");
                Json(resource.payloadJson, "activeChild.resourceReceipts.payloadJson");
                Require(!resource.verified || resource.state == "Observed" && resource.terminal, "activeChild.resourceReceipts", "Only observed terminal work can be verified.");
            }
        }

        private static void ValidateConsolePolicy(FlowRunCheckpointV2 child)
        {
            const string path = "activeChild.consolePolicyJson";
            var header = child.header;
            var summary = header.logSummary;
            bool present = child.consolePolicyJson.Length != 0;
            Require(present == (summary != null), path, "Console policy export bytes and the original log summary must be frozen together.");
            if (!present) return;
            // This is the complete captured-log export, not a compiled plan or a callback payload.
            // Keep it inside the existing checkpoint evidence budget without truncating classifications.
            var document = Json(child.consolePolicyJson, path, reportEvidence: true);
            if (child.storageFormatVersion == 3) FlowConsolePolicyStorage.Validate(child.consolePolicyJson);
            bool Text(string name, string expected)
            {
                var value = FlowJsonSchema.Property(document, name);
                return (string)value?.Attribute("type") == "string" && value.Value == expected;
            }
            bool Number(string name, long expected)
            {
                var value = FlowJsonSchema.Property(document, name);
                return (string)value?.Attribute("type") == "number"
                    && value.Value == expected.ToString(CultureInfo.InvariantCulture);
            }
            Require(Present(header.reportCommitJson) && Present(header.captureSessionId)
                && header.captureStartSequence >= 0 && header.captureEndSequence >= header.captureStartSequence
                && Number("version", child.storageFormatVersion == 3 ? 2 : 1) && Text("runId", header.runId) && Text("sessionId", header.captureSessionId)
                && Number("fromSequenceInclusive", header.captureStartSequence) && Number("toSequenceExclusive", header.captureEndSequence)
                && (string)FlowJsonSchema.Property(document, "policy")?.Attribute("type") == "object"
                && summary.sessionId == header.captureSessionId && summary.fromSequenceInclusive == header.captureStartSequence
                && summary.toSequenceExclusive == header.captureEndSequence,
                path, "Console policy evidence must retain the same ReportIntent, original run, Capture session, exact range and supported policy version.");
            if (child.storageFormatVersion == 3)
            {
                var policy = FlowJsonSchema.Property(document, "policy");
                Require(FlowEvidenceJson.Integer(policy, "totalCount") == summary.totalCount
                    && FlowEvidenceJson.Integer(policy, "allowedCount") == summary.allowedCount
                    && FlowEvidenceJson.Integer(policy, "blockedCount") == summary.blockedCount
                    && FlowEvidenceJson.Integer(policy, "ignoredCount") == summary.ignoredCount
                    && FlowEvidenceJson.Bool(policy, "policyValid") == summary.policyValid
                    && FlowEvidenceJson.Bool(policy, "passed") == summary.passed
                    && FlowEvidenceJson.Bool(policy, "evidenceComplete") == summary.evidenceComplete,
                    path, "Compact policy and frozen report counts must agree.");
            }
        }

        private static void Bound(FlowCheckpointBinding binding, int index, string occurrence, string path)
        {
            Require(index >= 0 && index < binding.Envelope.activeChild.header.steps.Count && Present(occurrence)
                && binding.Occurrences.TryGetValue(occurrence, out var retained) && retained.recordIndex == index
                && binding.Envelope.activeChild.header.steps[index].instanceId == occurrence,
                path, "Receipt coordinates must bind the sole original Action record.");
        }
        private static void Deadline(FlowStepRun header, long deadline, string path) =>
            Require(deadline > 0 && deadline <= header.caseDeadlineUtcMs, path, "Receipt deadline cannot exceed the original Case deadline.");
        private static System.Xml.Linq.XElement Json(string json, string path, bool reportEvidence = false)
        {
            try
            {
                if (reportEvidence) FlowCheckpointJsonPreflight.Validate(json);
                else FlowPlanCompiler.CheckSnapshotInput(json, FlowCompiledPlanReader.MaxCompiledBytes);
                FlowCanonicalJson.RequireUnicodeText(json);
                var document = FlowJsonCodec.ParseArtifactJson(json);
                FlowJsonCodec.RequireType(document, "object");
                FlowCanonicalJson.Write(document);
                return document;
            }
            catch (Exception exception)
            { throw new FlowCheckpointValidationException("FLOW_CHECKPOINT_RUNTIME_INVALID", path, "Receipt JSON must be a bounded valid object.", exception); }
        }
        private static bool Present(string value) => !string.IsNullOrWhiteSpace(value);
        private static bool OneOf(string value, params string[] allowed) => allowed.Contains(value, StringComparer.Ordinal);
        private static void Require(bool ok, string path, string message) => FlowCheckpointChecks.Require(ok, "FLOW_CHECKPOINT_RUNTIME_INVALID", path, message);
    }
}
