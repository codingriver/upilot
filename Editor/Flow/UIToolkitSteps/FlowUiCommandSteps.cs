using System;
using CodingRiver.UPilot.Flow;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>One explicit synthetic command; no official-driver fallback or root redispatch.</summary>
    public abstract class FlowUiCommandStepBase : FlowPhasedStepBase, IFlowPhaseContinuationStep, IFlowStepMetadataProvider
    {
        private const string Prefix = "flow.ui.command.";
        private readonly string _action;
        private string _runId, _instanceId, _arguments, _serviceLifetime, _bindingToken, _command;
        private FlowUiSelector _selector;
        private FlowUiRootBinding _root;
        private FlowUiCommandBinding _binding;
        private IFlowNativeActionBinding<VisualElement> _native;
        private string _driver;
        private bool Native => _driver != "uitoolkit-synthetic";
        private VisualElement _target;
        [Serializable] private sealed class Intent { public string bindingToken, serviceLifetime, driver; }
        [Serializable] private sealed class Receipt { public string bindingToken, driver; public bool dispatched, delivered, propagationStopped; public int focusRecoveryAttempts; }
        protected FlowUiCommandStepBase(string action) { _action = action; }
        public FlowStepMetadata DescribeMetadata() => new() {
            argumentEncoding = "json", recoverySupport = "unsupported",
            argumentSchema = "{\"type\":\"object\",\"properties\":{\"contract\":{\"type\":\"string\"},\"actionKey\":{\"type\":\"string\"},\"displayName\":{\"type\":\"string\"},\"parameters\":{\"type\":\"object\"}},\"required\":[\"contract\",\"actionKey\",\"displayName\",\"parameters\"],\"additionalProperties\":false}"
        };
        private (FlowUiSelector Selector, string Command, string Driver) Parse(string arguments)
        {
            var envelope = FlowCapabilityJson.Object(arguments, "contract", "actionKey", "displayName", "parameters");
            if (FlowCapabilityJson.String(envelope, "contract", required: true) != "upilot.flow.ui-action/1"
                || FlowCapabilityJson.String(envelope, "actionKey", required: true) != "flow.ui.action/" + _action)
                throw new FormatException("FLOW_UI_ACTION_CONTRACT_MISMATCH");
            FlowStepJsonCodec.RequiredString(envelope, "displayName", false);
            var fields = envelope.Element("parameters");
            FlowCapabilityJson.Fields(fields, "selector", "timeout", "driver", "command");
            foreach (var field in fields.Elements()) FlowStepJsonCodec.RequireType(field, "string");
            string driver = FlowCapabilityJson.String(fields, "driver", required: true);
            if (driver != "uitoolkit-synthetic" && FlowOfficialUiToolkit.DriverSdk(driver) == null)
                throw new NotSupportedException("FLOW_UI_COMMAND_DRIVER_UNSUPPORTED");
            string selector = FlowCapabilityJson.String(fields, "selector");
            return (string.IsNullOrWhiteSpace(selector) ? null : new FlowUiSelector(selector), FlowCapabilityJson.String(fields, "command", required: true), driver);
        }
        public override string Validate(string runId, string instanceId, string contextJson, string arguments)
        {
            try { Parse(arguments); return ValidationOk(); }
            catch (Exception error)
            {
                return ValidationError("FLOW_UI_COMMAND_ARGUMENT_UNSUPPORTED", "The explicit synthetic command contract is unsupported.", error);
            }
        }
        public override void Execute(string runId, string instanceId, string contextJson, string arguments)
        {
            if (!AcceptedExecution) throw new InvalidOperationException("FLOW_UI_PHASE_ONE_EXECUTION_REQUIRED");
            var parsed = Parse(arguments); _selector = parsed.Selector; _command = parsed.Command; _driver = parsed.Driver;
            _runId = runId; _instanceId = instanceId; _arguments = arguments;
            _serviceLifetime = UPilotMcpServerManager.Instance.LifecycleSnapshot.ServiceLifetime; _bindingToken = Guid.NewGuid().ToString("N");
            _root = new FlowUiRootBinding(FlowStepServices.Current.ResolveReadyFlowUiRoot(runId, instanceId, contextJson));
            if (!Native) Prepare(runId, instanceId, contextJson); Propose(runId, instanceId, "prepare0", "");
        }
        private void RequireBinding(string runId, string instanceId, string contextJson)
        {
            if (_root == null || _runId != runId || _instanceId != instanceId) throw new InvalidOperationException("FLOW_UI_ORIGINAL_BINDING_MISSING");
            _root.RequireCurrent(FlowStepServices.Current.ResolveReadyFlowUiRoot(runId, instanceId, contextJson));
            if (_target != null) _root.RequireTarget(_target);
        }
        private void Prepare(string runId, string instanceId, string contextJson)
        {
            RequireBinding(runId, instanceId, contextJson);
            if (_binding != null) return;
            var target = _selector != null ? FlowUiSelector.Unique(_selector.Find(_root))
                : _root.Root.panel.focusController?.focusedElement as VisualElement ?? _root.Root;
            if (!ElementVisibilityEvaluator.IsVisible(target)) return;
            PreviewElement(target);
            _root.RequireTarget(target); _target = target;
            _binding = new FlowUiCommandBinding(target, _command, _action == "validate_command");
        }
        private void Propose(string runId, string instanceId, string key, string predecessor)
        {
            string payload = JsonUtility.ToJson(new Intent { bindingToken = _bindingToken, serviceLifetime = _serviceLifetime, driver = _driver });
            ProposePhase(runId, instanceId, key, Prefix + (Native ? _native?.NextKind ?? "bind" : _binding?.NextKind ?? "observe"), payload, predecessorTicketId: predecessor);
        }
        public override void ExecuteCommittedPhase(FlowCommittedPhase phase)
        {
            if (phase == null) throw new ArgumentNullException(nameof(phase));
            RequirePhase(phase, phase.Operation);
            var intent = JsonUtility.FromJson<Intent>(phase.PayloadJson);
            if (phase.Arguments != _arguments || intent?.bindingToken != _bindingToken || intent.serviceLifetime != _serviceLifetime || intent.driver != _driver)
                throw new InvalidOperationException("FLOW_UI_PHASE_BINDING_STALE");
            RequireBinding(phase.RunId, phase.InstanceId, phase.ContextJson);
            void Guard() { RequireOriginalNativeContinuation(phase, _serviceLifetime); RequireBinding(phase.RunId, phase.InstanceId, phase.ContextJson); }
            if (Native)
            {
                Guard(); string kind = _native?.NextKind ?? "bind";
                if (phase.Operation != Prefix + kind) throw new InvalidOperationException("FLOW_UI_NATIVE_COMMAND_PHASE_ORDER_CHANGED");
                if (_native == null)
                {
                    var target = _selector != null ? FlowUiSelector.Unique(_selector.Find(_root))
                        : _root.Root.panel.focusController?.focusedElement as VisualElement ?? _root.Root;
                    if (!ElementVisibilityEvaluator.IsVisible(target)) return;
                    PreviewElement(target);
                    _native = FlowStepServices.Current.BindReadyFlowUiAction(phase.RunId, phase.InstanceId,
                        phase.ContextJson, _action, _arguments, Guard);
                }
                else if (kind == "observe")
                {
                    if (!_native.Observe(Guard)) throw new InvalidOperationException("FLOW_UI_NATIVE_COMMAND_RECEIPT_UNVERIFIED");
                    Guard(); Succeed();
                }
                else _native.DispatchOnce(kind, phase.TicketId, Guard);
                Guard(); SaveCheckpoint(phase.RunId, phase.InstanceId, FlowNativeUiCheckpoint.Write(_native, phase, _bindingToken)); return;
            }
            if (phase.Operation == Prefix + "observe")
            {
                if (_binding == null) Prepare(phase.RunId, phase.InstanceId, phase.ContextJson);
                else if (_binding.ObserveDelivered()) Succeed();
                else throw new InvalidOperationException("FLOW_UI_COMMAND_DELIVERY_UNVERIFIED");
            }
            else
            {
                if (_binding == null || phase.Operation != Prefix + _binding.NextKind) throw new InvalidOperationException("FLOW_UI_COMMAND_PHASE_ORDER_MISMATCH");
                if (_binding.NextKind == "focus") _binding.FocusOnce(Guard);
                else _binding.SendOnce(Guard);
            }
            SaveCheckpoint(phase.RunId, phase.InstanceId, JsonUtility.ToJson(new Receipt { bindingToken = _bindingToken, driver = "uitoolkit-synthetic",
                dispatched = _binding?.Dispatched == true, delivered = _binding?.Delivered == true, propagationStopped = _binding?.PropagationStopped == true,
                focusRecoveryAttempts = _binding?.FocusRecoveryAttempts ?? 0 }));
        }
        public void PlanNextPhase(FlowPhaseContinuation continuation)
        {
            if (!IsRunning) return;
            var previous = continuation?.PreviousPhase;
            if (Native)
            {
                if (previous == null || previous.RunId != _runId || previous.InstanceId != _instanceId
                    || !previous.Operation.StartsWith(Prefix, StringComparison.Ordinal))
                    throw new InvalidOperationException("FLOW_UI_NATIVE_COMMAND_PREDECESSOR_CHANGED");
                if (_native == null || _native.ReadyForNext) Propose(previous.RunId, previous.InstanceId, "native-command" + continuation.ObservationRevision, previous.TicketId);
                return;
            }
            if (previous == null || previous.RunId != _runId || previous.InstanceId != _instanceId
                || previous.Operation != Prefix + "observe" && previous.Operation != Prefix + "focus" && previous.Operation != Prefix + "send")
                throw new InvalidOperationException("FLOW_UI_PHASE_PREDECESSOR_MISMATCH");
            Propose(previous.RunId, previous.InstanceId, "command" + continuation.ObservationRevision, previous.TicketId);
        }
        public override string Cleanup(string runId, string instanceId, string contextJson, string arguments)
        {
            if (_native?.MutationUnverified != true) return base.Cleanup(runId, instanceId, contextJson, arguments);
            return CleanupFailure("FLOW_UI_NATIVE_COMMAND_EFFECT_UNVERIFIED",
                "[UPilot Flow] Native command dispatch is unverified; cleanup does not redispatch a command or replace its host.");
        }

    }
    [FlowStep("upilot.flow.ui.execute_command", Subtitle = "发送 UI Toolkit 执行命令", Description = "显式派发一次合成 ExecuteCommandEvent，要求目标回执，不在根节点重新派发。")]
    public sealed class FlowUiExecuteCommandStep : FlowUiCommandStepBase { public FlowUiExecuteCommandStep() : base("execute_command") { } }
    [FlowStep("upilot.flow.ui.validate_command", Subtitle = "发送 UI Toolkit 命令校验事件", Description = "显式派发一次合成 ValidateCommandEvent；送达事件不等于已验证命令有效。")]
    public sealed class FlowUiValidateCommandStep : FlowUiCommandStepBase { public FlowUiValidateCommandStep() : base("validate_command") { } }
}
