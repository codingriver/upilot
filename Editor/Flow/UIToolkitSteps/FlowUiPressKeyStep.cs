using System;
using System.Globalization;
using CodingRiver.UPilot.Flow;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>One explicit requested keyboard driver, bound to the original retained provider; no fallback.</summary>
    [FlowStep("upilot.flow.ui.press_key", Subtitle = "发送 UI Toolkit 按键", PollIntervalSeconds = 0,
        Description = "通过显式驱动执行 press_key；合成驱动保留 F1／F2 等命名按键，原生驱动使用原始已提交的事件阶段和实际驱动回执。")]
    public sealed class FlowUiPressKeyStep : FlowPhasedStepBase, IFlowPhaseContinuationStep, IFlowStepMetadataProvider
    {
        private const string Prefix = "flow.ui.key.";
        private string _runId, _instanceId, _arguments, _serviceLifetime, _bindingToken;
        private FlowUiRootBinding _root;
        private FlowUiSelector _selector;
        private VisualElement _target;
        private FlowUiKeyboardBinding _binding;
        private IFlowNativeActionBinding<VisualElement> _native;
        private string _driver;
        private bool Native => _driver != "uitoolkit-synthetic";
        private KeyCode _key;
        [Serializable] private sealed class Intent { public string bindingToken, serviceLifetime, driver; }
        [Serializable] private sealed class Receipt
        {
            public string contract, bindingToken, childRunId, instanceId, operationId, driver, key;
            public string focusTicketId, downTicketId, upTicketId, observationTicketId;
            public bool focusAttempted, downAttempted, upAttempted, sequenceUnverified, pairObserved;
            public int downRootReceipts, downTargetReceipts, upRootReceipts, upTargetReceipts, focusRecoveryAttempts;
        }
        public FlowStepMetadata DescribeMetadata() => new() {
            argumentEncoding = "json", recoverySupport = "unsupported",
            argumentSchema = "{\"type\":\"object\",\"properties\":{\"contract\":{\"type\":\"string\"},\"actionKey\":{\"type\":\"string\"},\"displayName\":{\"type\":\"string\"},\"parameters\":{\"type\":\"object\",\"properties\":{\"selector\":{\"type\":\"string\"},\"key\":{\"type\":\"string\"},\"driver\":{\"type\":\"string\",\"enum\":[\"uitoolkit-synthetic\",\"uitoolkit-official-6.3\",\"uitoolkit-official-6.4\",\"input-system\"]},\"timeout\":{\"type\":\"string\"}},\"required\":[\"selector\",\"key\",\"driver\"],\"additionalProperties\":false}},\"required\":[\"contract\",\"actionKey\",\"displayName\",\"parameters\"],\"additionalProperties\":false}"
        };
        private static (FlowUiSelector Selector, KeyCode Key, string Driver) Parse(string arguments)
        {
            var envelope = FlowCapabilityJson.Object(arguments, "contract", "actionKey", "displayName", "parameters");
            if (FlowCapabilityJson.String(envelope, "contract", required: true) != "upilot.flow.ui-action/1"
                || FlowCapabilityJson.String(envelope, "actionKey", required: true) != "flow.ui.action/press_key")
                throw new FormatException("FLOW_UI_KEY_CONTRACT_MISMATCH");
            FlowStepJsonCodec.RequiredString(envelope, "displayName", false);
            var fields = envelope.Element("parameters");
            FlowCapabilityJson.Fields(fields, "selector", "key", "driver", "timeout");
            foreach (var field in fields.Elements()) FlowStepJsonCodec.RequireType(field, "string");
            string driver = FlowCapabilityJson.String(fields, "driver", required: true);
            if (driver != "uitoolkit-synthetic" && FlowOfficialUiToolkit.DriverSdk(driver) == null && driver != "input-system")
                throw new NotSupportedException("FLOW_UI_KEY_DRIVER_UNSUPPORTED");
            var selector = new FlowUiSelector(FlowCapabilityJson.String(fields, "selector", required: true));
            string name = FlowCapabilityJson.String(fields, "key", required: true);
            KeyCode key;
            if (driver == "uitoolkit-synthetic") key = FlowUiKeyboardBinding.ParseKey(name);
            else if (!Enum.TryParse(name, true, out key) || !Enum.IsDefined(typeof(KeyCode), key) || key == KeyCode.None)
                throw new FormatException("FLOW_UI_KEY_INVALID");
            return (selector, key, driver);
        }
        public override string Validate(string runId, string instanceId, string contextJson, string arguments)
        {
            try { Parse(arguments); return ValidationOk(); }
            catch (Exception error)
            {
                return ValidationError("FLOW_UI_KEY_ARGUMENT_UNSUPPORTED", "press_key requires an explicit supported driver and named key.", error);
            }
        }
        public override void Execute(string runId, string instanceId, string contextJson, string arguments)
        {
            if (!AcceptedExecution) throw new InvalidOperationException("FLOW_UI_PHASE_ONE_EXECUTION_REQUIRED");
            var parsed = Parse(arguments); _selector = parsed.Selector; _key = parsed.Key; _driver = parsed.Driver;
            _runId = runId; _instanceId = instanceId; _arguments = arguments;
            _serviceLifetime = UPilotMcpServerManager.Instance.LifecycleSnapshot.ServiceLifetime; _bindingToken = Guid.NewGuid().ToString("N");
            // The existing native port selects the original provider/lease. Unknown/unsupported providers fail there; no fallback root exists.
            _root = new FlowUiRootBinding(FlowStepServices.Current.ResolveReadyFlowUiRoot(runId, instanceId, contextJson));
            if (!Native) Prepare(runId, instanceId, contextJson); Propose(runId, instanceId, "prepare0", "");
        }
        private void RequireBinding(string runId, string instanceId, string contextJson)
        {
            if (_root == null || _runId != runId || _instanceId != instanceId) throw new InvalidOperationException("FLOW_UI_KEY_ORIGINAL_BINDING_MISSING");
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
            _root.RequireTarget(target); _binding = new FlowUiKeyboardBinding(_root, target, _key); _target = target;
        }
        private void Propose(string runId, string instanceId, string key, string predecessor) => ProposePhase(runId, instanceId, key,
            Prefix + (Native ? _native?.NextKind ?? "bind" : _binding?.NextKind ?? "observe"), JsonUtility.ToJson(new Intent {
                bindingToken = _bindingToken, serviceLifetime = _serviceLifetime, driver = _driver }), predecessorTicketId: predecessor);
        private void SaveReceipt(FlowCommittedPhase phase, bool observed) => SaveCheckpoint(phase.RunId, phase.InstanceId, JsonUtility.ToJson(new Receipt {
            contract = "upilot.flow.ui.synthetic-non-text-key/1", bindingToken = _bindingToken, childRunId = phase.RunId, instanceId = phase.InstanceId,
            operationId = phase.OperationId, driver = "uitoolkit-synthetic", key = _key.ToString(), focusTicketId = _binding?.FocusTicketId,
            downTicketId = _binding?.DownTicketId, upTicketId = _binding?.UpTicketId, observationTicketId = phase.Operation == Prefix + "observe" ? phase.TicketId : "",
            focusAttempted = _binding?.FocusAttempted == true, downAttempted = _binding?.DownAttempted == true, upAttempted = _binding?.UpAttempted == true,
            sequenceUnverified = _binding?.SequenceUnverified == true, pairObserved = observed,
            downRootReceipts = _binding?.DownRootReceipts ?? 0, downTargetReceipts = _binding?.DownTargetReceipts ?? 0,
            upRootReceipts = _binding?.UpRootReceipts ?? 0, upTargetReceipts = _binding?.UpTargetReceipts ?? 0,
            focusRecoveryAttempts = _binding?.FocusRecoveryAttempts ?? 0 }));
        public override void ExecuteCommittedPhase(FlowCommittedPhase phase)
        {
            if (phase == null) throw new ArgumentNullException(nameof(phase));
            RequirePhase(phase, phase.Operation); FlowStepServices.Current.RequireMainThread();
            var intent = JsonUtility.FromJson<Intent>(phase.PayloadJson);
            if (phase.Arguments != _arguments || intent?.bindingToken != _bindingToken || intent.serviceLifetime != _serviceLifetime || intent.driver != _driver)
                throw new InvalidOperationException("FLOW_UI_KEY_PHASE_BINDING_STALE");
            void Guard() { RequireOriginalNativeContinuation(phase, _serviceLifetime); RequireBinding(phase.RunId, phase.InstanceId, phase.ContextJson); }
            Guard();
            if (Native)
            {
                string kind = _native?.NextKind ?? "bind";
                if (phase.Operation != Prefix + kind) throw new InvalidOperationException("FLOW_UI_NATIVE_KEY_PHASE_ORDER_CHANGED");
                if (_native == null)
                {
                    var target = FlowUiSelector.Unique(_selector.Find(_root));
                    if (!ElementVisibilityEvaluator.IsVisible(target)) return;
                    PreviewElement(target);
                    _native = FlowStepServices.Current.BindReadyFlowUiAction(phase.RunId, phase.InstanceId,
                        phase.ContextJson, "press_key", _arguments, Guard);
                }
                else if (kind == "observe")
                {
                    if (!_native.Observe(Guard)) throw new InvalidOperationException("FLOW_UI_NATIVE_KEY_READBACK_UNVERIFIED");
                    Guard(); Succeed();
                }
                else _native.DispatchOnce(kind, phase.TicketId, Guard);
                Guard(); SaveCheckpoint(phase.RunId, phase.InstanceId, FlowNativeUiCheckpoint.Write(_native, phase, _bindingToken)); return;
            }
            if (phase.Operation == Prefix + "observe")
            {
                if (_binding == null) { Prepare(phase.RunId, phase.InstanceId, phase.ContextJson); return; }
                if (!_binding.ObserveComplete(Guard)) throw new InvalidOperationException("FLOW_UI_KEY_PAIR_UNVERIFIED");
                Guard(); SaveReceipt(phase, true); Succeed(); return;
            }
            if (_binding == null || phase.Operation != Prefix + _binding.NextKind || _binding.NextKind == "observe")
                throw new InvalidOperationException("FLOW_UI_KEY_PHASE_ORDER_MISMATCH");
            if (_binding.NextKind == "focus") _binding.FocusOnce(phase.TicketId, Guard);
            else _binding.DispatchOnce(_binding.NextKind, phase.TicketId, Guard);
            SaveReceipt(phase, false);
        }
        public void PlanNextPhase(FlowPhaseContinuation continuation)
        {
            if (!IsRunning) return;
            var previous = continuation?.PreviousPhase;
            if (Native)
            {
                if (previous == null || previous.RunId != _runId || previous.InstanceId != _instanceId || continuation.Arguments != _arguments
                    || !previous.Operation.StartsWith(Prefix, StringComparison.Ordinal))
                    throw new InvalidOperationException("FLOW_UI_NATIVE_KEY_PREDECESSOR_CHANGED");
                if (_native == null || _native.ReadyForNext) Propose(previous.RunId, previous.InstanceId, "native-key" + continuation.ObservationRevision, previous.TicketId);
                return;
            }
            if (previous == null || previous.RunId != _runId || previous.InstanceId != _instanceId || continuation.Arguments != _arguments
                || previous.Operation != Prefix + "observe" && previous.Operation != Prefix + "focus" && previous.Operation != Prefix + "down" && previous.Operation != Prefix + "up")
                throw new InvalidOperationException("FLOW_UI_KEY_PHASE_PREDECESSOR_MISMATCH");
            Propose(previous.RunId, previous.InstanceId, "key" + continuation.ObservationRevision.ToString(CultureInfo.InvariantCulture), previous.TicketId);
        }
        public override string Cleanup(string runId, string instanceId, string contextJson, string arguments)
        {
            if (_native?.MutationUnverified == true)
            {
                return CleanupFailure("FLOW_UI_NATIVE_KEY_EFFECT_UNVERIFIED",
                "[UPilot Flow] Native key effects remain unverified; cleanup sends no remaining input edge or Host operation.");
            }
            if (_binding?.SequenceUnverified != true) return base.Cleanup(runId, instanceId, contextJson, arguments);
            return CleanupFailure("FLOW_UI_KEY_SEQUENCE_UNVERIFIED",
                "[UPilot Flow] Synthetic UI key sequence remains unverified; cleanup dispatches no key-up or Host operation. This is not physical device release evidence.");
        }
    }
}
