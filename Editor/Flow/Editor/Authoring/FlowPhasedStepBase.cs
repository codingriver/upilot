using System;
using CodingRiver.UPilot.Flow;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Explicit proposals on the original executor; a request receipt is never effect permission.</summary>
    public abstract partial class FlowPhasedStepBase : FlowStepBase, IFlowPhasedStep, IFlowStepPresentation
    {
        protected static bool AcceptedExecution => FlowStepServices.Current.IsAcceptedCallback;
        protected static FlowPhaseRequestReceipt ProposePhase(string runId, string instanceId, string key,
            string operation, string payloadJson = "{}", FlowPhasePurpose purpose = FlowPhasePurpose.Business,
            string predecessorTicketId = "") => FlowStepServices.Current.RequestPhase(runId, instanceId,
                new FlowPhaseRequest(key, operation, payloadJson, purpose, predecessorTicketId));
        protected static FlowResourceRequestReceipt ProposeResource(string runId, string instanceId, FlowNativeResourceKind kind,
            string key, string payloadJson) => FlowStepServices.Current.RequestResource(runId, instanceId, kind, key, payloadJson);
        /// <summary>Propose a UTF-8 artifact. Success requires later terminal, verified resource observation.</summary>
        protected static FlowResourceRequestReceipt ProposeTextArtifact(string runId, string instanceId, string key,
            string kind, string path, string content)
        {
            if (string.IsNullOrWhiteSpace(kind) || string.IsNullOrWhiteSpace(path) || content == null)
                throw new ArgumentException("FLOW_ARTIFACT_ARGUMENT_INVALID");
            // Reject malformed Unicode before making a resource proposal.
            new System.Text.UTF8Encoding(false, true).GetByteCount(content);
            var payload = FlowStepJsonCodec.ParseObject("{}");
            foreach (var field in new[] { ("kind", kind), ("path", path), ("content", content) })
                payload.Add(new System.Xml.Linq.XElement(field.Item1,
                    new System.Xml.Linq.XAttribute("type", "string"), field.Item2));
            return ProposeResource(runId, instanceId, FlowNativeResourceKind.Artifact, key, FlowStepJsonCodec.WriteJson(payload));
        }
        /// <summary>Validate one raw JSON value and propose its exact bytes; this does not write or register a file.</summary>
        protected static FlowResourceRequestReceipt ProposeJsonArtifact(string runId, string instanceId, string key,
            string kind, string path, string rawJson)
        {
            FlowStepJsonCodec.ValidateArtifactJson(rawJson);
            return ProposeTextArtifact(runId, instanceId, key, kind, path, rawJson);
        }
        protected static FlowResourceRequestReceipt ProposeResourceOperation(string runId, string instanceId, string resourceId,
            FlowNativeResourceOperation operation) => FlowStepServices.Current.RequestResourceOperation(runId, instanceId, resourceId, operation);
        protected static FlowNativeResourceObservation ObserveResource(string runId, string instanceId, string resourceId) =>
            FlowStepServices.Current.ObserveResource(runId, instanceId, resourceId);
        protected static void RequirePhase(FlowCommittedPhase phase, string operation, FlowPhasePurpose purpose = FlowPhasePurpose.Business)
        {
            if (phase == null || !AcceptedExecution || phase.Operation != operation || phase.Purpose != purpose)
                throw new InvalidOperationException("FLOW_COMMITTED_PHASE_MISMATCH");
        }
        protected static void RequireOriginalNativeContinuation(FlowCommittedPhase phase, string serviceLifetime)
        {
            RequirePhase(phase, phase.Operation, phase.Purpose);
            FlowStepServices.Current.RequireOriginalNativeContinuation(phase, serviceLifetime);
        }
        public abstract void ExecuteCommittedPhase(FlowCommittedPhase phase);
    }
}
