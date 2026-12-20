using System;
using CodingRiver.UPilot.Flow;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Explicit synthetic pointer capability, using only the original owner's committed phases.</summary>
    public abstract class FlowUiPointerStepBase : FlowPhasedStepBase, IFlowPhaseContinuationStep, IFlowStepMetadataProvider
    {
        private const string Prefix = "flow.ui.pointer.";
        private readonly string _action;
        private string _runId, _instanceId, _arguments, _serviceLifetime, _bindingToken;
        private FlowUiRootBinding _root;
        private FlowUiSelector _selector;
        private FlowUiPointerBinding _binding;
        private IFlowNativeActionBinding<VisualElement> _native;
        private string _driver;
        private bool Native => _driver != "uitoolkit-synthetic";
        private VisualElement _target;
        private int _button;
        private EventModifiers _modifiers;
        [Serializable] private sealed class Intent { public string bindingToken, serviceLifetime, driver; }
        [Serializable] private class Receipt { public string bindingToken, driver; public bool pointerReleaseUnverified; public int downReceipts, upReceipts, clickReceipts, lastClickCount; }
        [Serializable] private sealed class DoubleReceipt : Receipt
        {
            public string contract = "upilot.flow.synthetic-double-sequence/1";
            public bool sequenceFailed;
            public EdgeReceipt[] edgeReceipts;
        }
        [Serializable] private sealed class EdgeReceipt
        {
            public string kind;
            public int ordinal, targetReceiptCount, clickReceiptCount, actualClickCount;
            public long nativeEventTimestampMs;
            public bool verified;
        }
        protected FlowUiPointerStepBase(string action) { _action = action; }
        public FlowStepMetadata DescribeMetadata() => new() {
            argumentEncoding = "json", recoverySupport = "unsupported",
            argumentSchema = "{\"type\":\"object\",\"properties\":{\"contract\":{\"type\":\"string\"},\"actionKey\":{\"type\":\"string\"},\"displayName\":{\"type\":\"string\"},\"parameters\":{\"type\":\"object\"}},\"required\":[\"contract\",\"actionKey\",\"displayName\",\"parameters\"],\"additionalProperties\":false}"
        };
        private (FlowUiSelector Selector, int Button, EventModifiers Modifiers, string Driver) Parse(string arguments)
        {
            var envelope = FlowCapabilityJson.Object(arguments, "contract", "actionKey", "displayName", "parameters");
            if (FlowCapabilityJson.String(envelope, "contract", required: true) != "upilot.flow.ui-action/1"
                || FlowCapabilityJson.String(envelope, "actionKey", required: true) != "flow.ui.action/" + _action)
                throw new FormatException("FLOW_UI_ACTION_CONTRACT_MISMATCH");
            FlowStepJsonCodec.RequiredString(envelope, "displayName", false);
            var fields = envelope.Element("parameters");
            FlowCapabilityJson.Fields(fields, "selector", "timeout", "driver", "button", "modifiers");
            foreach (var field in fields.Elements()) FlowStepJsonCodec.RequireType(field, "string");
            string driver = FlowCapabilityJson.String(fields, "driver", required: true);
            if (driver != "uitoolkit-synthetic" && FlowOfficialUiToolkit.DriverSdk(driver) == null && driver != "input-system")
                throw new NotSupportedException("FLOW_UI_POINTER_DRIVER_UNSUPPORTED");
            var selector = new FlowUiSelector(FlowCapabilityJson.String(fields, "selector", required: true));
            string button = FlowCapabilityJson.String(fields, "button");
            int number = string.IsNullOrWhiteSpace(button) ? 0 : button.Trim().ToLowerInvariant() switch {
                "left" or "leftmouse" or "0" => 0,
                "right" or "rightmouse" or "1" when driver != "uitoolkit-synthetic" => 1,
                "middle" or "middlemouse" or "2" when driver != "uitoolkit-synthetic" => 2,
                "right" or "rightmouse" or "1" or "middle" or "middlemouse" or "2" => throw new NotSupportedException("FLOW_UI_POINTER_ONLY_LEFT_BUTTON_SUPPORTED"),
                _ => throw new FormatException("FLOW_UI_POINTER_BUTTON_INVALID")
            };
            EventModifiers keys = EventModifiers.None;
            foreach (string part in (FlowCapabilityJson.String(fields, "modifiers") ?? "").Split(new[] { ',', '+', '|', ' ' }, StringSplitOptions.RemoveEmptyEntries))
                keys = part.Trim().ToLowerInvariant() switch {
                    "none" => EventModifiers.None, "shift" => keys | EventModifiers.Shift,
                    "ctrl" or "control" => keys | EventModifiers.Control, "alt" => keys | EventModifiers.Alt,
                    "cmd" or "command" or "meta" => keys | EventModifiers.Command,
                    _ => throw new FormatException("FLOW_UI_POINTER_MODIFIERS_INVALID")
                };
            return (selector, number, keys, driver);
        }
        public override string Validate(string runId, string instanceId, string contextJson, string arguments)
        {
            try { Parse(arguments); return ValidationOk(); }
            catch (Exception error)
            {
                return ValidationError("FLOW_UI_POINTER_ARGUMENT_UNSUPPORTED", "The explicit synthetic pointer contract is unsupported.", error);
            }
        }
        public override void Execute(string runId, string instanceId, string contextJson, string arguments)
        {
            if (!AcceptedExecution) throw new InvalidOperationException("FLOW_UI_PHASE_ONE_EXECUTION_REQUIRED");
            var parsed = Parse(arguments); _selector = parsed.Selector; _button = parsed.Button; _modifiers = parsed.Modifiers; _driver = parsed.Driver;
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
            var target = FlowUiSelector.Unique(_selector.Find(_root));
            if (!ElementVisibilityEvaluator.IsVisible(target)) return;
            PreviewElement(target);
            _root.RequireTarget(target); _target = target;
            _binding = new FlowUiPointerBinding(target, _button, _modifiers, _action == "double_click" ? 2 : 1);
        }
        private void Propose(string runId, string instanceId, string key, string predecessor)
        {
            string kind = Native ? _native?.NextKind ?? "bind" : _action == "double_click" && _binding?.NextKind == "down"
                ? "double-sequence" : _binding?.NextKind ?? "observe";
            string payload = JsonUtility.ToJson(new Intent { bindingToken = _bindingToken, serviceLifetime = _serviceLifetime, driver = _driver });
            ProposePhase(runId, instanceId, key, Prefix + kind, payload, predecessorTicketId: predecessor);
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
                if (phase.Operation != Prefix + kind) throw new InvalidOperationException("FLOW_UI_NATIVE_POINTER_PHASE_ORDER_CHANGED");
                if (_native == null)
                {
                    var target = FlowUiSelector.Unique(_selector.Find(_root));
                    if (!ElementVisibilityEvaluator.IsVisible(target)) return;
                    PreviewElement(target);
                    _native = FlowStepServices.Current.BindReadyFlowUiAction(phase.RunId, phase.InstanceId,
                        phase.ContextJson, _action, _arguments, Guard);
                }
                else if (kind == "observe")
                {
                    if (!_native.Observe(Guard)) throw new InvalidOperationException("FLOW_UI_NATIVE_POINTER_READBACK_UNVERIFIED");
                    Guard(); Succeed();
                }
                else _native.DispatchOnce(kind, phase.TicketId, Guard);
                Guard(); SaveCheckpoint(phase.RunId, phase.InstanceId, FlowNativeUiCheckpoint.Write(_native, phase, _bindingToken)); return;
            }
            if (phase.Operation == Prefix + "observe")
            {
                if (_binding == null) Prepare(phase.RunId, phase.InstanceId, phase.ContextJson);
                else if (_binding.ObserveComplete()) Succeed();
            }
            else if (_action == "double_click" && phase.Operation == Prefix + "double-sequence")
            {
                if (_binding == null) throw new InvalidOperationException("FLOW_UI_POINTER_PHASE_ORDER_MISMATCH");
                _binding.DispatchDoubleSequence(Guard);
                Guard();
                if (!_binding.ObserveComplete()) throw new InvalidOperationException("FLOW_UI_POINTER_DOUBLE_SEQUENCE_UNVERIFIED");
                Succeed(); // All four actual edges and ClickEvent(count=2) were observed in this original phase.
            }
            else
            {
                if (_binding == null || phase.Operation != Prefix + _binding.NextKind) throw new InvalidOperationException("FLOW_UI_POINTER_PHASE_ORDER_MISMATCH");
                if (_binding.NextKind == "focus") _binding.FocusOnce(Guard);
                else _binding.DispatchOnce(_binding.NextKind, Guard);
            }
            Receipt receipt;
            if (_action == "double_click")
            {
                var edges = _binding?.EdgeReceipts;
                var frozen = new EdgeReceipt[edges?.Count ?? 0];
                for (int index = 0; index < frozen.Length; index++)
                {
                    var edge = edges[index];
                    frozen[index] = new EdgeReceipt { kind = edge.Kind, ordinal = edge.Ordinal,
                        targetReceiptCount = edge.TargetReceiptCount, clickReceiptCount = edge.ClickReceiptCount,
                        actualClickCount = edge.ActualClickCount, nativeEventTimestampMs = edge.NativeEventTimestampMs, verified = edge.Verified };
                }
                receipt = new DoubleReceipt { sequenceFailed = _binding?.DoubleSequenceFailed == true, edgeReceipts = frozen };
            }
            else receipt = new Receipt(); // Preserve the original single-click checkpoint shape.
            receipt.bindingToken = _bindingToken; receipt.driver = "uitoolkit-synthetic";
            receipt.pointerReleaseUnverified = _binding?.PointerMayBeActive == true;
            receipt.downReceipts = _binding?.PointerDownReceipts ?? 0; receipt.upReceipts = _binding?.PointerUpReceipts ?? 0;
            receipt.clickReceipts = _binding?.ClickReceipts ?? 0; receipt.lastClickCount = _binding?.LastClickCount ?? 0;
            SaveCheckpoint(phase.RunId, phase.InstanceId, JsonUtility.ToJson(receipt));
        }
        public void PlanNextPhase(FlowPhaseContinuation continuation)
        {
            if (!IsRunning) return;
            var previous = continuation?.PreviousPhase;
            if (Native)
            {
                if (previous == null || previous.RunId != _runId || previous.InstanceId != _instanceId
                    || !previous.Operation.StartsWith(Prefix, StringComparison.Ordinal))
                    throw new InvalidOperationException("FLOW_UI_NATIVE_POINTER_PREDECESSOR_CHANGED");
                if (_native == null || _native.ReadyForNext) Propose(previous.RunId, previous.InstanceId, "native-pointer" + continuation.ObservationRevision, previous.TicketId);
                return;
            }
            if (previous == null || previous.RunId != _runId || previous.InstanceId != _instanceId
                || previous.Operation != Prefix + "observe" && previous.Operation != Prefix + "focus" && previous.Operation != Prefix + "down" && previous.Operation != Prefix + "up" && previous.Operation != Prefix + "double-sequence")
                throw new InvalidOperationException("FLOW_UI_PHASE_PREDECESSOR_MISMATCH");
            Propose(previous.RunId, previous.InstanceId, "pointer" + continuation.ObservationRevision, previous.TicketId);
        }
        public override string Cleanup(string runId, string instanceId, string contextJson, string arguments)
        {
            if (_native?.MutationUnverified == true)
            {
                return CleanupFailure("FLOW_UI_NATIVE_POINTER_EFFECT_UNVERIFIED",
                "[UPilot Flow] Native pointer effects remain unverified; no remaining input edge or Host replacement is dispatched by cleanup.");
            }
            if (_binding?.DoubleSequenceFailed == true)
            {
                return CleanupFailure("FLOW_UI_POINTER_DOUBLE_SEQUENCE_UNVERIFIED",
                "[UPilot Flow] Double sequence is incomplete; no remaining pointer edge, retry, cancel or Host close is dispatched by cleanup.");
            }
            if (_binding?.PointerMayBeActive != true) return base.Cleanup(runId, instanceId, contextJson, arguments);
            return CleanupFailure("FLOW_UI_POINTER_RELEASE_UNVERIFIED",
                "[UPilot Flow] Pointer release remains unverified; no business up, cancel or Host close is dispatched by cleanup.");
        }
    }
    [FlowStep("upilot.flow.ui.click", Subtitle = "点击 UI Toolkit 元素", PollIntervalSeconds = 0, Description = "显式使用 uitoolkit-synthetic 执行点击，保留原始聚焦、按下、释放阶段，并要求真实目标与点击回执。")]
    public sealed class FlowUiClickStep : FlowUiPointerStepBase { public FlowUiClickStep() : base("click") { } }
    [FlowStep("upilot.flow.ui.double_click", Subtitle = "双击 UI Toolkit 元素", PollIntervalSeconds = 0, Description = "显式使用 uitoolkit-synthetic 执行双击，保留原始聚焦阶段和一次有界的四事件序列阶段，并要求实际双击回执。")]
    public sealed class FlowUiDoubleClickStep : FlowUiPointerStepBase { public FlowUiDoubleClickStep() : base("double_click") { } }
}
