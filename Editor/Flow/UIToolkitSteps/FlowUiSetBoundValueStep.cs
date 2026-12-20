using System;
using System.Globalization;
using CodingRiver.UPilot.Flow;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    [FlowStep("upilot.flow.ui.set_bound_value", Subtitle = "设置 UI Toolkit 绑定值", PollIntervalSeconds = 0,
        Description = "为唯一且精确绑定的内置字段赋值，并使用原始票据独立回读；不推断绑定、不使用反射或自定义 setter，也不回退到首个匹配项。")]
    public sealed class FlowUiSetBoundValueStep : FlowPhasedStepBase, IFlowPhaseContinuationStep, IFlowStepMetadataProvider
    {
        private const string SetOperation = "flow.ui.bound-value.set", ObserveOperation = "flow.ui.bound-value.observe";
        private string _runId, _instanceId, _arguments, _serviceLifetime, _bindingToken, _property, _value, _infer, _setterTicket;
        private FlowUiSelector _selector;
        private FlowUiRootBinding _root;
        private VisualElement _scope;
        private FlowUiBoundValueMutation _binding;
        private bool _frozen;
        [Serializable] private sealed class Intent { public string bindingToken, serviceLifetime; }
        [Serializable] private sealed class Receipt
        {
            public string contract, bindingToken, childRunId, instanceId, operationId, propertyPath, setterTicketId, observationTicketId;
            public bool typedSetterDispatched, readbackMatched, mutationUnverified;
        }
        public FlowStepMetadata DescribeMetadata() => new() {
            argumentEncoding = "json", recoverySupport = "unsupported",
            argumentSchema = "{\"type\":\"object\",\"properties\":{\"contract\":{\"type\":\"string\"},\"actionKey\":{\"type\":\"string\"},\"displayName\":{\"type\":\"string\"},\"parameters\":{\"type\":\"object\"}},\"required\":[\"contract\",\"actionKey\",\"displayName\",\"parameters\"],\"additionalProperties\":false}"
        };
        private static (FlowUiSelector Selector, string Property, string Value, string Infer) Parse(string arguments)
        {
            var envelope = FlowCapabilityJson.Object(arguments, "contract", "actionKey", "displayName", "parameters");
            if (FlowCapabilityJson.String(envelope, "contract", required: true) != "upilot.flow.ui-action/1"
                || FlowCapabilityJson.String(envelope, "actionKey", required: true) != "flow.ui.action/set_bound_value")
                throw new FormatException("FLOW_UI_ACTION_CONTRACT_MISMATCH");
            FlowStepJsonCodec.RequiredString(envelope, "displayName", false);
            var parameters = envelope.Element("parameters");
            FlowCapabilityJson.Fields(parameters, "selector", "property", "value", "infer", "timeout");
            foreach (var field in parameters.Elements()) FlowStepJsonCodec.RequireType(field, "string");
            string property = FlowCapabilityJson.String(parameters, "property");
            string infer = FlowCapabilityJson.String(parameters, "infer", fallback: null);
            FlowUiBoundValueAssertion.ValidatePolicy(property, infer);
            return (new FlowUiSelector(FlowCapabilityJson.String(parameters, "selector", required: true)), property,
                FlowStepJsonCodec.RequiredString(parameters, "value", false), infer);
        }
        public override string Validate(string runId, string instanceId, string contextJson, string arguments)
        {
            try { Parse(arguments); return ValidationOk(); }
            catch (Exception error)
            {
                return ValidationError("FLOW_UI_BOUND_SET_ARGUMENT_UNSUPPORTED", "Exact bound-field assignment arguments or migration policy are unsupported.", error);
            }
        }
        public override void Execute(string runId, string instanceId, string contextJson, string arguments)
        {
            if (!AcceptedExecution) throw new InvalidOperationException("FLOW_UI_PHASE_ONE_EXECUTION_REQUIRED");
            FlowStepServices.Current.RequireMainThread();
            var parsed = Parse(arguments); _selector = parsed.Selector; _property = parsed.Property; _value = parsed.Value; _infer = parsed.Infer;
            _runId = runId; _instanceId = instanceId; _arguments = arguments;
            _serviceLifetime = UPilotMcpServerManager.Instance.LifecycleSnapshot.ServiceLifetime; _bindingToken = Guid.NewGuid().ToString("N");
            _root = new FlowUiRootBinding(FlowStepServices.Current.ResolveReadyFlowUiRoot(runId, instanceId, contextJson));
            Prepare(runId, instanceId, contextJson); Propose(runId, instanceId, "bound-set0", "");
        }
        private void RequireBinding(string runId, string instanceId, string contextJson)
        {
            if (_root == null || _selector == null || _runId != runId || _instanceId != instanceId)
                throw new InvalidOperationException("FLOW_UI_ORIGINAL_BOUND_SET_BINDING_MISSING");
            _root.RequireCurrent(FlowStepServices.Current.ResolveReadyFlowUiRoot(runId, instanceId, contextJson));
            if (_scope != null) _root.RequireTarget(_scope);
        }
        private void Prepare(string runId, string instanceId, string contextJson)
        {
            RequireBinding(runId, instanceId, contextJson); if (_binding != null) return;
            var scope = FlowUiSelector.Unique(_selector.Find(_root));
            if (!ElementVisibilityEvaluator.IsVisible(scope)) return;
            PreviewElement(scope);
            _root.RequireTarget(scope);
            _binding = FlowUiBoundValueMutation.Freeze(_root, scope, _property, _value, _infer); _scope = scope;
        }
        private void Propose(string runId, string instanceId, string key, string predecessor) => ProposePhase(runId, instanceId, key,
            _binding != null && !_binding.Dispatched ? SetOperation : ObserveOperation,
            JsonUtility.ToJson(new Intent { bindingToken = _bindingToken, serviceLifetime = _serviceLifetime }), predecessorTicketId: predecessor);
        private void SaveReceipt(FlowCommittedPhase phase, bool matched) => SaveCheckpoint(phase.RunId, phase.InstanceId, JsonUtility.ToJson(new Receipt {
            contract = "upilot.flow.ui.bound-value-mutation/1", bindingToken = _bindingToken, childRunId = phase.RunId, instanceId = phase.InstanceId,
            operationId = phase.OperationId, propertyPath = _binding.PropertyPath, setterTicketId = _setterTicket,
            observationTicketId = phase.Operation == ObserveOperation ? phase.TicketId : "", typedSetterDispatched = _binding.Dispatched,
            readbackMatched = matched, mutationUnverified = _binding.MutationUnverified }));
        public override void ExecuteCommittedPhase(FlowCommittedPhase phase)
        {
            if (phase == null) throw new ArgumentNullException(nameof(phase));
            RequirePhase(phase, phase.Operation); FlowStepServices.Current.RequireMainThread();
            if (_frozen) throw new InvalidOperationException("FLOW_UI_BOUND_SET_CONTINUATION_FROZEN");
            try
            {
                var intent = JsonUtility.FromJson<Intent>(phase.PayloadJson);
                if (phase.Arguments != _arguments || intent?.bindingToken != _bindingToken || intent.serviceLifetime != _serviceLifetime)
                    throw new InvalidOperationException("FLOW_UI_BOUND_SET_PHASE_BINDING_STALE");
                void Guard() { RequireOriginalNativeContinuation(phase, _serviceLifetime); RequireBinding(phase.RunId, phase.InstanceId, phase.ContextJson); }
                Guard();
                if (phase.Operation == ObserveOperation)
                {
                    if (_binding == null) { Prepare(phase.RunId, phase.InstanceId, phase.ContextJson); return; }
                    if (!_binding.Dispatched || string.IsNullOrEmpty(_setterTicket) || phase.TicketId == _setterTicket)
                        throw new InvalidOperationException("FLOW_UI_BOUND_VALUE_SET_RECEIPT_REQUIRED");
                    bool matched = _binding.Readback(Guard); Guard(); SaveReceipt(phase, matched);
                    if (matched) Succeed();
                    else { _frozen = true; Fail("FLOW_UI_BOUND_SET_READBACK_MISMATCH", "The exact original bound field did not match the frozen expected value; values are omitted.", "[UPilot Flow] Exact bound-field readback did not match; values are omitted."); }
                    return;
                }
                RequirePhase(phase, SetOperation);
                if (_binding == null || _binding.Dispatched || !string.IsNullOrEmpty(_setterTicket))
                    throw new InvalidOperationException("FLOW_UI_BOUND_SET_REPLAY_FORBIDDEN");
                _setterTicket = phase.TicketId; _binding.ApplyOnce(Guard); Guard(); SaveReceipt(phase, false);
            }
            catch { _frozen = true; throw; } // No retry, replacement field, setter fallback or compensation is authorized.
        }
        public void PlanNextPhase(FlowPhaseContinuation continuation)
        {
            if (!IsRunning || _frozen) return;
            var previous = continuation?.PreviousPhase;
            if (previous == null || previous.RunId != _runId || previous.InstanceId != _instanceId || continuation.Arguments != _arguments
                || previous.Operation != SetOperation && previous.Operation != ObserveOperation)
                throw new InvalidOperationException("FLOW_UI_BOUND_SET_PHASE_PREDECESSOR_MISMATCH");
            Propose(previous.RunId, previous.InstanceId, "bound-set" + continuation.ObservationRevision.ToString(CultureInfo.InvariantCulture), previous.TicketId);
        }
        public override string Cleanup(string runId, string instanceId, string contextJson, string arguments)
        {
            if (_binding?.Dispatched != true || !_frozen && !_binding.MutationUnverified) return base.Cleanup(runId, instanceId, contextJson, arguments);
            return CleanupFailure("FLOW_UI_BOUND_SET_READBACK_UNVERIFIED",
                "[UPilot Flow] Bound-field assignment remains unverified; cleanup performs no setter, restore, fallback target or Host operation.");
        }
    }
}
