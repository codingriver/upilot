using System;
using System.Globalization;
using CodingRiver.UPilot.Flow;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    [FlowStep("upilot.flow.ui.select_option", Subtitle = "选择 UI Toolkit 下拉选项", PollIntervalSeconds = 0, Description = "对精确 DropdownField 执行语义替换，并使用原始票据分别回读值和索引；不打开弹出菜单或派发输入。")]
    public sealed class FlowUiSelectOptionStep : FlowPhasedStepBase, IFlowPhaseContinuationStep, IFlowStepMetadataProvider
    {
        private const string SetOperation = "flow.ui.choice.replace", ObserveOperation = "flow.ui.choice.observe";
        private string _runId, _instanceId, _arguments, _serviceLifetime, _bindingToken, _setterTicket;
        private FlowUiRootBinding _root;
        private FlowUiSelector _selector;
        private FlowUiChoiceRequest _request;
        private FlowUiChoiceBinding _binding;
        private bool _frozen;
        [Serializable] private sealed class Intent { public string bindingToken, serviceLifetime; }
        [Serializable] private sealed class Receipt
        {
            public string contract, bindingToken, childRunId, instanceId, operationId, setterTicketId, observationTicketId;
            public bool typedSetterDispatched, expectedValueChange, readbackMatched, mutationUnverified;
            public int beforeIndex, expectedIndex;
        }
        public FlowStepMetadata DescribeMetadata() => new() {
            argumentEncoding = "json", recoverySupport = "unsupported",
            argumentSchema = "{\"type\":\"object\",\"properties\":{\"contract\":{\"type\":\"string\"},\"actionKey\":{\"type\":\"string\"},\"displayName\":{\"type\":\"string\"},\"parameters\":{\"type\":\"object\"}},\"required\":[\"contract\",\"actionKey\",\"displayName\",\"parameters\"],\"additionalProperties\":false}"
        };
        private static (FlowUiSelector Selector, FlowUiChoiceRequest Request) Parse(string arguments)
        {
            FlowUiChoiceBinding.RequireAuditedVersion();
            var envelope = FlowCapabilityJson.Object(arguments, "contract", "actionKey", "displayName", "parameters");
            if (FlowCapabilityJson.String(envelope, "contract", required: true) != "upilot.flow.ui-action/1"
                || FlowCapabilityJson.String(envelope, "actionKey", required: true) != "flow.ui.action/select_option")
                throw new FormatException("FLOW_UI_ACTION_CONTRACT_MISMATCH");
            FlowStepJsonCodec.RequiredString(envelope, "displayName", false);
            var parameters = envelope.Element("parameters");
            FlowCapabilityJson.Fields(parameters, "selector", "value", "index", "timeout");
            foreach (var field in parameters.Elements()) FlowStepJsonCodec.RequireType(field, "string");
            return (new FlowUiSelector(FlowCapabilityJson.String(parameters, "selector", required: true)),
                FlowUiChoiceRequest.Parse(FlowCapabilityJson.String(parameters, "value", fallback: null), FlowCapabilityJson.String(parameters, "index", fallback: null)));
        }
        public override string Validate(string runId, string instanceId, string contextJson, string arguments)
        {
            try { Parse(arguments); return ValidationOk(); }
            catch (Exception error)
            {
                return ValidationError("FLOW_UI_CHOICE_ARGUMENT_UNSUPPORTED", "Choice arguments or audited Unity line are unsupported.", error);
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
            Prepare(runId, instanceId, contextJson); Propose(runId, instanceId, "choice0", "");
        }
        private void RequireBinding(string runId, string instanceId, string contextJson)
        {
            if (_root == null || _selector == null || _runId != runId || _instanceId != instanceId)
                throw new InvalidOperationException("FLOW_UI_ORIGINAL_CHOICE_BINDING_MISSING");
            _root.RequireCurrent(FlowStepServices.Current.ResolveReadyFlowUiRoot(runId, instanceId, contextJson));
        }
        private void Prepare(string runId, string instanceId, string contextJson)
        {
            RequireBinding(runId, instanceId, contextJson);
            if (_binding != null) return;
            var target = FlowUiSelector.Unique(_selector.Find(_root));
            if (!ElementVisibilityEvaluator.IsVisible(target)) return;
            PreviewElement(target);
            _binding = FlowUiChoiceBinding.Freeze(_root, target, _request);
        }
        private void Propose(string runId, string instanceId, string key, string predecessor) => ProposePhase(runId, instanceId, key,
            _binding != null && !_binding.Dispatched ? SetOperation : ObserveOperation,
            JsonUtility.ToJson(new Intent { bindingToken = _bindingToken, serviceLifetime = _serviceLifetime }), predecessorTicketId: predecessor);
        private void SaveReceipt(FlowCommittedPhase phase, bool matched) => SaveCheckpoint(phase.RunId, phase.InstanceId, JsonUtility.ToJson(new Receipt {
            contract = "upilot.flow.ui.dropdown-semantic-replace/1", bindingToken = _bindingToken, childRunId = phase.RunId, instanceId = phase.InstanceId,
            operationId = phase.OperationId, setterTicketId = _setterTicket, observationTicketId = phase.Operation == ObserveOperation ? phase.TicketId : "",
            typedSetterDispatched = _binding.Dispatched, expectedValueChange = _binding.ExpectedValueChange, readbackMatched = matched, mutationUnverified = _binding.MutationUnverified,
            beforeIndex = _binding.BeforeIndex, expectedIndex = _binding.ExpectedIndex }));
        public override void ExecuteCommittedPhase(FlowCommittedPhase phase)
        {
            if (phase == null) throw new ArgumentNullException(nameof(phase));
            RequirePhase(phase, phase.Operation); FlowStepServices.Current.RequireMainThread();
            if (_frozen) throw new InvalidOperationException("FLOW_UI_CHOICE_CONTINUATION_FROZEN");
            try
            {
                var intent = JsonUtility.FromJson<Intent>(phase.PayloadJson);
                if (phase.Arguments != _arguments || intent?.bindingToken != _bindingToken || intent.serviceLifetime != _serviceLifetime)
                    throw new InvalidOperationException("FLOW_UI_CHOICE_PHASE_BINDING_STALE");
                void Guard() { RequireOriginalNativeContinuation(phase, _serviceLifetime); RequireBinding(phase.RunId, phase.InstanceId, phase.ContextJson); }
                Guard();
                if (phase.Operation == ObserveOperation)
                {
                    if (_binding == null) { Prepare(phase.RunId, phase.InstanceId, phase.ContextJson); return; }
                    if (!_binding.Dispatched || string.IsNullOrEmpty(_setterTicket) || phase.TicketId == _setterTicket) throw new InvalidOperationException("FLOW_UI_CHOICE_SET_RECEIPT_REQUIRED");
                    bool matched = _binding.Readback(Guard); Guard(); SaveReceipt(phase, matched);
                    if (matched) Succeed();
                    else { _frozen = true; Fail("FLOW_UI_CHOICE_READBACK_MISMATCH", "Exact original DropdownField value/index readback did not match."); }
                    return;
                }
                RequirePhase(phase, SetOperation);
                if (_binding == null || _binding.Dispatched || !string.IsNullOrEmpty(_setterTicket)) throw new InvalidOperationException("FLOW_UI_CHOICE_REPLAY_FORBIDDEN");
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
                throw new InvalidOperationException("FLOW_UI_CHOICE_PHASE_PREDECESSOR_MISMATCH");
            Propose(previous.RunId, previous.InstanceId, "choice" + continuation.ObservationRevision.ToString(CultureInfo.InvariantCulture), previous.TicketId);
        }
        public override string Cleanup(string runId, string instanceId, string contextJson, string arguments)
        {
            if (_binding?.Dispatched != true || !_frozen && !_binding.MutationUnverified) return base.Cleanup(runId, instanceId, contextJson, arguments);
            return CleanupFailure("FLOW_UI_CHOICE_READBACK_UNVERIFIED",
                "[UPilot Flow] Dropdown assignment remains unverified; cleanup performs no setter, restore, replacement target or Host operation.");
        }
    }
}
