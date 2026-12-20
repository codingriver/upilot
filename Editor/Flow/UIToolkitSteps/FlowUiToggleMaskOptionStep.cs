using System;
using System.Globalization;
using CodingRiver.UPilot.Flow;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    [FlowStep("upilot.flow.ui.toggle_mask_option", Subtitle = "切换 UI Toolkit 掩码选项", PollIntervalSeconds = 0, Description = "对精确 MaskField 的默认位执行语义异或，遵守原生 Everything 归一化规则并独立回读；不打开弹出菜单或派发输入。")]
    public sealed class FlowUiToggleMaskOptionStep : FlowPhasedStepBase, IFlowPhaseContinuationStep, IFlowStepMetadataProvider
    {
        private const string SetOperation = "flow.ui.mask.toggle", ObserveOperation = "flow.ui.mask.observe";
        private string _runId, _instanceId, _arguments, _serviceLifetime, _bindingToken, _setterTicket;
        private FlowUiRootBinding _root;
        private FlowUiSelector _selector;
        private FlowUiMaskToggleRequest _request;
        private FlowUiMaskToggleBinding _binding;
        private bool _frozen;
        private VisualElement _target;
        [Serializable] private sealed class Intent { public string bindingToken, serviceLifetime; }
        [Serializable] private sealed class Receipt
        {
            public string contract, bindingToken, childRunId, instanceId, operationId, setterTicketId, observationTicketId;
            public bool typedSetterDispatched, expectedValueChange, readbackMatched, mutationUnverified;
            public int bitIndex, beforeValue, requestedXorValue, expectedValue;
        }
        public FlowStepMetadata DescribeMetadata() => new() {
            argumentEncoding = "json", recoverySupport = "unsupported",
            argumentSchema = "{\"type\":\"object\",\"properties\":{\"contract\":{\"type\":\"string\"},\"actionKey\":{\"type\":\"string\"},\"displayName\":{\"type\":\"string\"},\"parameters\":{\"type\":\"object\"}},\"required\":[\"contract\",\"actionKey\",\"displayName\",\"parameters\"],\"additionalProperties\":false}"
        };
        private static (FlowUiSelector Selector, FlowUiMaskToggleRequest Request) Parse(string arguments)
        {
            FlowUiMaskToggleBinding.RequireAuditedVersion();
            var envelope = FlowCapabilityJson.Object(arguments, "contract", "actionKey", "displayName", "parameters");
            if (FlowCapabilityJson.String(envelope, "contract", required: true) != "upilot.flow.ui-action/1"
                || FlowCapabilityJson.String(envelope, "actionKey", required: true) != "flow.ui.action/toggle_mask_option")
                throw new FormatException("FLOW_UI_ACTION_CONTRACT_MISMATCH");
            FlowStepJsonCodec.RequiredString(envelope, "displayName", false);
            var parameters = envelope.Element("parameters");
            FlowCapabilityJson.Fields(parameters, "selector", "value", "index", "timeout");
            foreach (var field in parameters.Elements()) FlowStepJsonCodec.RequireType(field, "string");
            return (new FlowUiSelector(FlowCapabilityJson.String(parameters, "selector", required: true)),
                FlowUiMaskToggleRequest.Parse(FlowCapabilityJson.String(parameters, "value", fallback: null), FlowCapabilityJson.String(parameters, "index", fallback: null)));
        }
        public override string Validate(string runId, string instanceId, string contextJson, string arguments)
        {
            try { Parse(arguments); return ValidationOk(); }
            catch (Exception error)
            {
                return ValidationError("FLOW_UI_MASK_ARGUMENT_UNSUPPORTED", "Mask toggle arguments or audited Unity line are unsupported.", error);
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
            Prepare(runId, instanceId, contextJson); Propose(runId, instanceId, "mask0", "");
        }
        private void RequireBinding(string runId, string instanceId, string contextJson)
        {
            if (_root == null || _selector == null || _runId != runId || _instanceId != instanceId)
                throw new InvalidOperationException("FLOW_UI_ORIGINAL_MASK_BINDING_MISSING");
            _root.RequireCurrent(FlowStepServices.Current.ResolveReadyFlowUiRoot(runId, instanceId, contextJson));
            if (_target != null) _root.RequireTarget(_target);
        }
        private void Prepare(string runId, string instanceId, string contextJson)
        {
            RequireBinding(runId, instanceId, contextJson);
            if (_binding != null) return;
            var target = _target ?? FlowUiSelector.Unique(_selector.Find(_root));
            if (target == null) return;
            _target ??= target;
            _root.RequireTarget(target);
            if (!ElementVisibilityEvaluator.IsVisible(target)) return;
            PreviewElement(target);
            _binding = FlowUiMaskToggleBinding.Freeze(_root, target, _request);
        }
        private void Propose(string runId, string instanceId, string key, string predecessor) => ProposePhase(runId, instanceId, key,
            _binding != null && !_binding.Dispatched ? SetOperation : ObserveOperation,
            JsonUtility.ToJson(new Intent { bindingToken = _bindingToken, serviceLifetime = _serviceLifetime }), predecessorTicketId: predecessor);
        private void SaveReceipt(FlowCommittedPhase phase, bool matched) => SaveCheckpoint(phase.RunId, phase.InstanceId, JsonUtility.ToJson(new Receipt {
            contract = "upilot.flow.ui.mask-semantic-toggle/1", bindingToken = _bindingToken, childRunId = phase.RunId, instanceId = phase.InstanceId,
            operationId = phase.OperationId, setterTicketId = _setterTicket, observationTicketId = phase.Operation == ObserveOperation ? phase.TicketId : "",
            typedSetterDispatched = _binding.Dispatched, expectedValueChange = _binding.BeforeValue != _binding.ExpectedValue, readbackMatched = matched, mutationUnverified = _binding.MutationUnverified,
            bitIndex = _binding.Index, beforeValue = _binding.BeforeValue, requestedXorValue = _binding.RequestedXorValue, expectedValue = _binding.ExpectedValue }));
        public override void ExecuteCommittedPhase(FlowCommittedPhase phase)
        {
            if (phase == null) throw new ArgumentNullException(nameof(phase));
            RequirePhase(phase, phase.Operation); FlowStepServices.Current.RequireMainThread();
            if (_frozen) throw new InvalidOperationException("FLOW_UI_MASK_CONTINUATION_FROZEN");
            try
            {
                var intent = JsonUtility.FromJson<Intent>(phase.PayloadJson);
                if (phase.Arguments != _arguments || intent?.bindingToken != _bindingToken || intent.serviceLifetime != _serviceLifetime)
                    throw new InvalidOperationException("FLOW_UI_MASK_PHASE_BINDING_STALE");
                void Guard() { if (_frozen) throw new InvalidOperationException("FLOW_UI_MASK_CONTINUATION_FROZEN"); RequireOriginalNativeContinuation(phase, _serviceLifetime); RequireBinding(phase.RunId, phase.InstanceId, phase.ContextJson); }
                Guard();
                if (phase.Operation == ObserveOperation)
                {
                    if (_binding == null) { Prepare(phase.RunId, phase.InstanceId, phase.ContextJson); return; }
                    if (!_binding.Dispatched || string.IsNullOrEmpty(_setterTicket) || phase.TicketId == _setterTicket) throw new InvalidOperationException("FLOW_UI_MASK_SET_RECEIPT_REQUIRED");
                    bool matched = _binding.Readback(Guard); Guard(); SaveReceipt(phase, matched);
                    if (matched) Succeed();
                    else { _frozen = true; Fail("FLOW_UI_MASK_READBACK_MISMATCH", "Exact original MaskField numeric readback did not match."); }
                    return;
                }
                RequirePhase(phase, SetOperation);
                if (_binding == null || _binding.Dispatched || !string.IsNullOrEmpty(_setterTicket)) throw new InvalidOperationException("FLOW_UI_MASK_REPLAY_FORBIDDEN");
                _setterTicket = phase.TicketId; _binding.ApplyOnce(Guard); Guard(); SaveReceipt(phase, false);
            }
            catch { _frozen = true; throw; } // Never retry, replace the original target or compensate.
        }
        public void PlanNextPhase(FlowPhaseContinuation continuation)
        {
            if (!IsRunning || _frozen) return;
            var previous = continuation?.PreviousPhase;
            if (previous == null || previous.RunId != _runId || previous.InstanceId != _instanceId || continuation.Arguments != _arguments
                || previous.Operation != SetOperation && previous.Operation != ObserveOperation)
                throw new InvalidOperationException("FLOW_UI_MASK_PHASE_PREDECESSOR_MISMATCH");
            Propose(previous.RunId, previous.InstanceId, "mask" + continuation.ObservationRevision.ToString(CultureInfo.InvariantCulture), previous.TicketId);
        }
        public override string Cleanup(string runId, string instanceId, string contextJson, string arguments)
        {
            if (!_frozen && _binding?.MutationUnverified != true && _binding?.ContinuationFaulted != true) return base.Cleanup(runId, instanceId, contextJson, arguments);
            return CleanupFailure("FLOW_UI_MASK_READBACK_UNVERIFIED",
                "[UPilot Flow] Mask toggle assignment/continuation remains unverified; cleanup performs no setter, restoration, replacement target, popup, input or Host operation.");
        }
    }
}
