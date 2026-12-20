using System;
using System.Linq;
using CodingRiver.UPilot.Flow;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>One committed, exact-fixture read-only observation. Absence is a boolean result, not an assertion.</summary>
    [FlowStep("upilot.flow.ui.probe_exists", Subtitle = "探测 UI Toolkit 元素是否存在", PollIntervalSeconds = 0,
        Description = "在已接受的原始 Flow UI 根上只读判断 exists／not_exists，并通过声明的布尔输出 /exists 返回结果。")]
    public sealed class FlowUiExistsProbeStep : FlowPhasedStepBase, IFlowStepMetadataProvider, IFlowReadOnlyStep
    {
        private const string Operation = "flow.ui.probe.exists";
        private string _runId, _instanceId, _arguments, _lifetime, _token;
        private FlowUiSelector _selector;
        private FlowUiRootBinding _root;
        private bool _requireVisible, _observed;
        [Serializable] private sealed class Intent { public string bindingToken, serviceLifetime; }
        [Serializable] private sealed class Receipt
        {
            public string contract = "upilot.flow.ui.exists-observation/1", bindingToken, observationTicketId, childRunId, instanceId, operationId;
            public bool exists, requireVisible;
            public int matchedCount;
        }
        public FlowStepMetadata DescribeMetadata() => new() {
            argumentEncoding = "json", recoverySupport = "unsupported",
            argumentSchema = "{\"type\":\"object\",\"properties\":{\"contract\":{\"type\":\"string\"},\"probeKey\":{\"type\":\"string\"},\"selector\":{\"type\":\"string\"},\"requireVisible\":{\"type\":\"boolean\"}},\"required\":[\"contract\",\"probeKey\",\"selector\",\"requireVisible\"],\"additionalProperties\":false}",
            outputSchema = "{\"type\":\"object\",\"properties\":{\"exists\":{\"type\":\"boolean\"}},\"required\":[\"exists\"],\"additionalProperties\":false}"
        };
        private static (FlowUiSelector Selector, bool RequireVisible) Parse(string arguments)
        {
            var envelope = FlowCapabilityJson.Object(arguments, "contract", "probeKey", "selector", "requireVisible");
            if (FlowCapabilityJson.String(envelope, "contract", required: true) != "upilot.flow.ui-probe/1"
                || FlowCapabilityJson.String(envelope, "probeKey", required: true) != "flow.ui.probe/exists"
                || envelope.Element("requireVisible") == null)
                throw new FormatException("FLOW_UI_EXISTS_PROBE_CONTRACT_INVALID");
            return (new FlowUiSelector(FlowCapabilityJson.String(envelope, "selector", required: true)),
                FlowCapabilityJson.Boolean(envelope, "requireVisible"));
        }
        public override string Validate(string runId, string instanceId, string contextJson, string arguments)
        {
            try { Parse(arguments); return ValidationOk(); }
            catch (Exception error) { return ValidationError("FLOW_UI_EXISTS_PROBE_ARGUMENT_INVALID", "Invalid explicit exists probe contract.", error); }
        }
        public override void Execute(string runId, string instanceId, string contextJson, string arguments)
        {
            if (!AcceptedExecution) throw new InvalidOperationException("FLOW_UI_PHASE_ONE_EXECUTION_REQUIRED");
            FlowStepServices.Current.RequireMainThread();
            var request = Parse(arguments); _selector = request.Selector; _requireVisible = request.RequireVisible;
            _runId = runId; _instanceId = instanceId; _arguments = arguments;
            _lifetime = UPilotMcpServerManager.Instance.LifecycleSnapshot.ServiceLifetime; _token = Guid.NewGuid().ToString("N");
            _root = new FlowUiRootBinding(FlowStepServices.Current.ResolveReadyFlowUiRoot(runId, instanceId, contextJson));
            ProposePhase(runId, instanceId, "observe-exists", Operation, JsonUtility.ToJson(new Intent { bindingToken = _token, serviceLifetime = _lifetime }));
        }
        public override void ExecuteCommittedPhase(FlowCommittedPhase phase)
        {
            RequirePhase(phase, Operation); FlowStepServices.Current.RequireMainThread();
            if (_observed || phase.RunId != _runId || phase.InstanceId != _instanceId || phase.Arguments != _arguments)
                throw new InvalidOperationException("FLOW_UI_EXISTS_PROBE_REPLAY_OR_BINDING_CHANGED");
            var intent = JsonUtility.FromJson<Intent>(phase.PayloadJson);
            if (intent?.bindingToken != _token || intent.serviceLifetime != _lifetime) throw new InvalidOperationException("FLOW_UI_EXISTS_PROBE_INTENT_STALE");
            _observed = true;
            void Guard() { RequireOriginalNativeContinuation(phase, _lifetime);
                _root.RequireCurrent(FlowStepServices.Current.ResolveReadyFlowUiRoot(phase.RunId, phase.InstanceId, phase.ContextJson)); }
            Guard(); var matches = _selector.Find(_root);
            bool exists = _requireVisible ? matches.Any(ElementVisibilityEvaluator.IsVisible) : matches.Count > 0;
            if (matches.Count == 1 && CanPreviewTarget) PreviewElement(matches[0], true);
            Guard(); SaveCheckpoint(phase.RunId, phase.InstanceId, JsonUtility.ToJson(new Receipt {
                bindingToken = _token, observationTicketId = phase.TicketId, childRunId = phase.RunId, instanceId = phase.InstanceId,
                operationId = phase.OperationId, exists = exists, requireVisible = _requireVisible, matchedCount = matches.Count }));
            PublishOutput(phase.RunId, phase.InstanceId, "exists", exists ? "true" : "false"); Guard(); Succeed();
        }
    }
}
