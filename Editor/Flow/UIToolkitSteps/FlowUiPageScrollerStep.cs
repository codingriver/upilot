using System;
using System.Globalization;
using CodingRiver.UPilot.Flow;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    [FlowStep("upilot.flow.ui.page_scroller", Subtitle = "翻页 UI Toolkit 滚动条", Description = "对内置 Scroller 提交一次强类型翻页赋值，并使用精确的原始票据回读；不派发滚轮或拖拽输入。")]
    public sealed class FlowUiPageScrollerStep : FlowPhasedStepBase, IFlowPhaseContinuationStep, IFlowStepMetadataProvider
    {
        private const string SetOperation = "flow.ui.scroller.page.set", ObserveOperation = "flow.ui.scroller.page.observe";
        private string _runId, _instanceId, _arguments, _serviceLifetime, _bindingToken, _setterTicket;
        private FlowUiRootBinding _root;
        private FlowUiSelector _selector;
        private FlowUiPageScrollerRequest _request;
        private FlowUiPageScrollerBinding _binding;
        private VisualElement _target;
        private bool _frozen;
        [Serializable] private sealed class Intent { public string bindingToken, serviceLifetime; }
        [Serializable] private sealed class Receipt
        {
            public string contract, bindingToken, childRunId, instanceId, operationId, setterTicketId, observationTicketId;
            public bool typedSetterDispatched, readbackMatched, mutationUnverified;
            public float beforeValue, expectedValue;
        }
        public FlowStepMetadata DescribeMetadata() => new() {
            argumentEncoding = "json", recoverySupport = "unsupported",
            argumentSchema = "{\"type\":\"object\",\"properties\":{\"contract\":{\"type\":\"string\"},\"actionKey\":{\"type\":\"string\"},\"displayName\":{\"type\":\"string\"},\"parameters\":{\"type\":\"object\"}},\"required\":[\"contract\",\"actionKey\",\"displayName\",\"parameters\"],\"additionalProperties\":false}"
        };
        private static (FlowUiSelector Selector, FlowUiPageScrollerRequest Request) Parse(string arguments)
        {
            var envelope = FlowCapabilityJson.Object(arguments, "contract", "actionKey", "displayName", "parameters");
            if (FlowCapabilityJson.String(envelope, "contract", required: true) != "upilot.flow.ui-action/1"
                || FlowCapabilityJson.String(envelope, "actionKey", required: true) != "flow.ui.action/page_scroller")
                throw new FormatException("FLOW_UI_ACTION_CONTRACT_MISMATCH");
            FlowStepJsonCodec.RequiredString(envelope, "displayName", false);
            var parameters = envelope.Element("parameters");
            FlowCapabilityJson.Fields(parameters, "selector", "direction", "pages", "page_size", "timeout");
            foreach (var field in parameters.Elements()) FlowStepJsonCodec.RequireType(field, "string");
            return (new FlowUiSelector(FlowCapabilityJson.String(parameters, "selector", required: true)),
                FlowUiPageScrollerRequest.Parse(FlowCapabilityJson.String(parameters, "direction", required: true),
                    FlowCapabilityJson.String(parameters, "pages"), FlowCapabilityJson.String(parameters, "page_size")));
        }
        public override string Validate(string runId, string instanceId, string contextJson, string arguments)
        {
            try { Parse(arguments); return ValidationOk(); }
            catch (Exception error)
            {
                return ValidationError("FLOW_UI_SCROLLER_ARGUMENT_UNSUPPORTED", "Scroller page literals or selector are unsupported.", error);
            }
        }
        public override void Execute(string runId, string instanceId, string contextJson, string arguments)
        {
            if (!AcceptedExecution) throw new InvalidOperationException("FLOW_UI_PHASE_ONE_EXECUTION_REQUIRED");
            FlowStepServices.Current.RequireMainThread();
            var parsed = Parse(arguments); _selector = parsed.Selector; _request = parsed.Request;
            _runId = runId; _instanceId = instanceId; _arguments = arguments;
            _serviceLifetime = UPilotMcpServerManager.Instance.LifecycleSnapshot.ServiceLifetime; _bindingToken = Guid.NewGuid().ToString("N");
            _root = new FlowUiRootBinding(FlowStepServices.Current.ResolveReadyFlowUiRoot(runId, instanceId, contextJson));
            Prepare(runId, instanceId, contextJson); Propose(runId, instanceId, "page0", "");
        }
        private void RequireBinding(string runId, string instanceId, string contextJson)
        {
            if (_root == null || _selector == null || _runId != runId || _instanceId != instanceId)
                throw new InvalidOperationException("FLOW_UI_ORIGINAL_SCROLLER_BINDING_MISSING");
            _root.RequireCurrent(FlowStepServices.Current.ResolveReadyFlowUiRoot(runId, instanceId, contextJson));
            if (_target != null) _root.RequireTarget(_target);
        }
        private void Prepare(string runId, string instanceId, string contextJson)
        {
            RequireBinding(runId, instanceId, contextJson);
            if (_binding != null) return;
            var target = FlowUiSelector.Unique(_selector.Find(_root));
            if (!ElementVisibilityEvaluator.IsVisible(target)) return;
            PreviewElement(target);
            _root.RequireTarget(target); _binding = FlowUiPageScrollerBinding.Freeze(target, _request); _target = target;
        }
        private void Propose(string runId, string instanceId, string key, string predecessor) => ProposePhase(runId, instanceId, key,
            _binding != null && !_binding.Dispatched ? SetOperation : ObserveOperation,
            JsonUtility.ToJson(new Intent { bindingToken = _bindingToken, serviceLifetime = _serviceLifetime }), predecessorTicketId: predecessor);
        private void SaveReceipt(FlowCommittedPhase phase, bool matched) => SaveCheckpoint(phase.RunId, phase.InstanceId, JsonUtility.ToJson(new Receipt {
            contract = "upilot.flow.ui.page-scroller/1", bindingToken = _bindingToken, childRunId = phase.RunId, instanceId = phase.InstanceId,
            operationId = phase.OperationId, setterTicketId = _setterTicket, observationTicketId = phase.Operation == ObserveOperation ? phase.TicketId : "",
            typedSetterDispatched = _binding.Dispatched, readbackMatched = matched, mutationUnverified = _binding.MutationUnverified,
            beforeValue = _binding.BeforeValue, expectedValue = _binding.ExpectedValue }));
        public override void ExecuteCommittedPhase(FlowCommittedPhase phase)
        {
            if (phase == null) throw new ArgumentNullException(nameof(phase));
            RequirePhase(phase, phase.Operation); FlowStepServices.Current.RequireMainThread();
            if (_frozen) throw new InvalidOperationException("FLOW_UI_SCROLLER_CONTINUATION_FROZEN");
            try
            {
                var intent = JsonUtility.FromJson<Intent>(phase.PayloadJson);
                if (phase.Arguments != _arguments || intent?.bindingToken != _bindingToken || intent.serviceLifetime != _serviceLifetime)
                    throw new InvalidOperationException("FLOW_UI_SCROLLER_PHASE_BINDING_STALE");
                void Guard() { RequireOriginalNativeContinuation(phase, _serviceLifetime); RequireBinding(phase.RunId, phase.InstanceId, phase.ContextJson); }
                Guard();
                if (phase.Operation == ObserveOperation)
                {
                    if (_binding == null) { Prepare(phase.RunId, phase.InstanceId, phase.ContextJson); return; }
                    if (!_binding.Dispatched || string.IsNullOrEmpty(_setterTicket) || phase.TicketId == _setterTicket)
                        throw new InvalidOperationException("FLOW_UI_SCROLLER_SET_RECEIPT_REQUIRED");
                    bool matched = _binding.Readback(Guard); Guard(); SaveReceipt(phase, matched);
                    if (matched) Succeed();
                    else { _frozen = true; Fail("FLOW_UI_SCROLLER_READBACK_MISMATCH", "The exact original Scroller page readback did not match."); }
                    return;
                }
                RequirePhase(phase, SetOperation);
                if (_binding == null || _target == null || _binding.Dispatched || !string.IsNullOrEmpty(_setterTicket))
                    throw new InvalidOperationException("FLOW_UI_SCROLLER_REPLAY_FORBIDDEN");
                if (!ElementVisibilityEvaluator.IsVisible(_target)) throw new InvalidOperationException("FLOW_UI_SCROLLER_TARGET_HIDDEN");
                _setterTicket = phase.TicketId; _binding.ApplyOnce(Guard); Guard(); SaveReceipt(phase, false);
            }
            catch { _frozen = true; throw; } // Keep the original mutation unverified; no retry or compensation.
        }
        public void PlanNextPhase(FlowPhaseContinuation continuation)
        {
            if (!IsRunning || _frozen) return;
            var previous = continuation?.PreviousPhase;
            if (previous == null || previous.RunId != _runId || previous.InstanceId != _instanceId || continuation.Arguments != _arguments
                || previous.Operation != SetOperation && previous.Operation != ObserveOperation)
                throw new InvalidOperationException("FLOW_UI_SCROLLER_PHASE_PREDECESSOR_MISMATCH");
            Propose(previous.RunId, previous.InstanceId, "page" + continuation.ObservationRevision.ToString(CultureInfo.InvariantCulture), previous.TicketId);
        }
        public override string Cleanup(string runId, string instanceId, string contextJson, string arguments)
        {
            if (_binding?.Dispatched != true || !_frozen && !_binding.MutationUnverified) return base.Cleanup(runId, instanceId, contextJson, arguments);
            return CleanupFailure("FLOW_UI_SCROLLER_READBACK_UNVERIFIED",
                "[UPilot Flow] Scroller page assignment remains unverified; cleanup performs no setter, restore, fallback target or Host operation.");
        }
    }
}
