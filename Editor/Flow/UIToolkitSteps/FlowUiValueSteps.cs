using System;
using System.Collections.Generic;
using System.Linq;
using CodingRiver.UPilot.Flow;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Typed setters on the original owner's committed native and separate readback phases.</summary>
    public abstract class FlowUiValueStepBase : FlowPhasedStepBase, IFlowPhaseContinuationStep, IFlowStepMetadataProvider
    {
        private const string ObserveOperation = "flow.ui.value.observe";
        private const string SetOperation = "flow.ui.value.set";
        private readonly string _action;
        private string _runId, _instanceId, _arguments, _serviceLifetime, _bindingToken;
        private FlowUiSelector _selector;
        private FlowUiRootBinding _root;
        private VisualElement _target;
        private FlowUiValueBinding _value;
        private IReadOnlyDictionary<string, string> _parameters;
        private bool _frozen, _readbackVerified;
        [Serializable] private sealed class Intent { public string bindingToken, serviceLifetime; }
        [Serializable] private sealed class Receipt { public string bindingToken; public bool typedSetterDispatched; }
        protected FlowUiValueStepBase(string action) { _action = action; }
        public FlowStepMetadata DescribeMetadata() => new() {
            argumentEncoding = "json", recoverySupport = "unsupported",
            argumentSchema = "{\"type\":\"object\",\"properties\":{\"contract\":{\"type\":\"string\"},\"actionKey\":{\"type\":\"string\"},\"displayName\":{\"type\":\"string\"},\"parameters\":{\"type\":\"object\"}},\"required\":[\"contract\",\"actionKey\",\"displayName\",\"parameters\"],\"additionalProperties\":false}",
        };
        private (FlowUiSelector Selector, IReadOnlyDictionary<string, string> Parameters) Parse(string arguments)
        {
            var envelope = FlowCapabilityJson.Object(arguments, "contract", "actionKey", "displayName", "parameters");
            if (FlowCapabilityJson.String(envelope, "contract", required: true) != "upilot.flow.ui-action/1"
                || FlowCapabilityJson.String(envelope, "actionKey", required: true) != "flow.ui.action/" + _action)
                throw new FormatException("FLOW_UI_VALUE_CONTRACT_MISMATCH");
            FlowStepJsonCodec.RequiredString(envelope, "displayName", false);
            var parameters = envelope.Element("parameters");
            string[] fields = _action == "assert_value" ? new[] { "selector", "expected", "timeout" }
                : _action == "toggle_foldout" ? new[] { "selector", "expand", "timeout" }
                : _action == "set_slider" ? new[] { "selector", "value", "min_value", "max_value", "timeout" }
                : new[] { "selector", "value", "timeout" };
            FlowCapabilityJson.Fields(parameters, fields);
            foreach (var field in parameters.Elements()) FlowStepJsonCodec.RequireType(field, "string");
            string selector = FlowStepJsonCodec.RequiredString(parameters, "selector");
            if (_action == "assert_value") FlowStepJsonCodec.RequiredString(parameters, "expected", false);
            else if (_action == "set_value" || _action == "type_text_fast") FlowStepJsonCodec.RequiredString(parameters, "value", false);
            else if (_action == "set_slider")
            {
                bool value = !string.IsNullOrWhiteSpace(parameters.Element("value")?.Value);
                bool min = parameters.Element("min_value") != null, max = parameters.Element("max_value") != null;
                if (value && (min || max) || !value && (!min || !max))
                    throw new FormatException("FLOW_UI_SLIDER_VALUE_OR_MIN_MAX_REQUIRED");
            }
            // Accepted plans retain caller arguments. Added receipts and diagnostics omit value text.
            return (new FlowUiSelector(selector), parameters.Elements().ToDictionary(e => e.Name.LocalName, e => e.Value, StringComparer.Ordinal));
        }
        public override string Validate(string runId, string instanceId, string contextJson, string arguments)
        {
            try { Parse(arguments); return ValidationOk(); }
            catch (Exception error)
            {
                return ValidationError("FLOW_UI_VALUE_ARGUMENT_UNSUPPORTED", "Typed value arguments are unsupported.", error);
            }
        }
        public override void Execute(string runId, string instanceId, string contextJson, string arguments)
        {
            if (!AcceptedExecution) throw new InvalidOperationException("FLOW_UI_PHASE_ONE_EXECUTION_REQUIRED");
            var parsed = Parse(arguments); _selector = parsed.Selector; _parameters = parsed.Parameters;
            _runId = runId; _instanceId = instanceId; _arguments = arguments;
            _serviceLifetime = UPilotMcpServerManager.Instance.LifecycleSnapshot.ServiceLifetime;
            _bindingToken = Guid.NewGuid().ToString("N");
            _root = new FlowUiRootBinding(FlowStepServices.Current.ResolveReadyFlowUiRoot(runId, instanceId, contextJson));
            Observe(runId, instanceId, contextJson);
            if (IsRunning) Propose(runId, instanceId, "prepare0", "");
        }
        private void RequireBinding(string runId, string instanceId, string contextJson)
        {
            if (_root == null || _selector == null || _runId != runId || _instanceId != instanceId)
                throw new InvalidOperationException("FLOW_UI_ORIGINAL_VALUE_BINDING_MISSING");
            _root.RequireCurrent(FlowStepServices.Current.ResolveReadyFlowUiRoot(runId, instanceId, contextJson));
            if (_target != null) _root.RequireTarget(_target);
        }
        private void Observe(string runId, string instanceId, string contextJson, Action originalOwner = null)
        {
            RequireBinding(runId, instanceId, contextJson);
            if (_target == null)
            {
                var candidate = FlowUiSelector.Unique(_selector.Find(_root));
                if (!ElementVisibilityEvaluator.IsVisible(candidate)) return;
                PreviewElement(candidate, _action == "assert_value");
                _root.RequireTarget(candidate);
                _value = FlowUiValueBinding.Freeze(candidate, _action, _parameters); _target = candidate;
            }
            if (_action != "assert_value" && !_value.Dispatched) return;
            originalOwner?.Invoke(); bool matched = _value.MatchesExpected(); originalOwner?.Invoke();
            if (matched) { _readbackVerified = true; Succeed(); }
            else
            {
                _frozen = true;
                Fail("FLOW_UI_TYPED_VALUE_MISMATCH", "The exact target's typed value did not match the frozen expected value; values are omitted.", "[UPilot Flow] Typed value assertion/readback failed; values are omitted.");
            }
        }
        private string IntentJson() => JsonUtility.ToJson(new Intent { bindingToken = _bindingToken, serviceLifetime = _serviceLifetime });
        private void Propose(string runId, string instanceId, string key, string predecessor)
        {
            string operation = _action != "assert_value" && _value != null && !_value.Dispatched ? SetOperation : ObserveOperation;
            ProposePhase(runId, instanceId, key, operation, IntentJson(), predecessorTicketId: predecessor);
        }
        public override void ExecuteCommittedPhase(FlowCommittedPhase phase)
        {
            if (phase == null) throw new ArgumentNullException(nameof(phase));
            RequirePhase(phase, phase.Operation);
            if (_frozen) throw new InvalidOperationException("FLOW_UI_VALUE_CONTINUATION_FROZEN");
            try
            {
                var intent = JsonUtility.FromJson<Intent>(phase.PayloadJson);
                if (phase.Arguments != _arguments || intent?.bindingToken != _bindingToken || intent.serviceLifetime != _serviceLifetime)
                    throw new InvalidOperationException("FLOW_UI_VALUE_PHASE_BINDING_STALE");
                void Guard() { RequireOriginalNativeContinuation(phase, _serviceLifetime);
                    RequireBinding(phase.RunId, phase.InstanceId, phase.ContextJson); }
                Guard();
                if (phase.Operation == ObserveOperation) { Observe(phase.RunId, phase.InstanceId, phase.ContextJson, Guard); return; }
                RequirePhase(phase, SetOperation);
                if (_action == "assert_value" || _value == null || _target == null || _value.Dispatched)
                    throw new InvalidOperationException("FLOW_UI_TYPED_VALUE_REPLAY_FORBIDDEN");
                if (!ElementVisibilityEvaluator.IsVisible(_target)) throw new InvalidOperationException("FLOW_UI_VALUE_TARGET_HIDDEN");
                _value.ApplyOnce(Guard);
                SaveCheckpoint(phase.RunId, phase.InstanceId, JsonUtility.ToJson(new Receipt { bindingToken = _bindingToken, typedSetterDispatched = true }));
            }
            catch { _frozen = true; throw; }
        }
        public void PlanNextPhase(FlowPhaseContinuation continuation)
        {
            if (!IsRunning || _frozen) return;
            var previous = continuation?.PreviousPhase;
            if (previous == null || previous.RunId != _runId || previous.InstanceId != _instanceId || continuation.Arguments != _arguments
                || previous.Operation != ObserveOperation && previous.Operation != SetOperation)
                throw new InvalidOperationException("FLOW_UI_VALUE_PHASE_PREDECESSOR_MISMATCH");
            Propose(previous.RunId, previous.InstanceId, "observe" + continuation.ObservationRevision, previous.TicketId);
        }
        public override string Cleanup(string runId, string instanceId, string contextJson, string arguments)
        {
            if (_value?.Dispatched != true || !_frozen && _readbackVerified) return base.Cleanup(runId, instanceId, contextJson, arguments);
            return CleanupFailure("FLOW_UI_TYPED_VALUE_READBACK_UNVERIFIED",
                "[UPilot Flow] Typed value assignment remains unverified; cleanup performs no setter, restore, fallback target or Host operation.");
        }
        public override string Poll(string runId, string instanceId, string contextJson, string arguments) => base.Poll(runId, instanceId, contextJson, arguments);
    }
    [FlowStep("upilot.flow.ui.type_text_fast", Subtitle = "直接赋值 UI Toolkit 文本", Description = "对精确的内置 Flow UI 控件直接进行强类型赋值，不派发按键输入。")]
    public sealed class FlowUiTypeTextFastStep : FlowUiValueStepBase
    { public FlowUiTypeTextFastStep() : base("type_text_fast") { } }
    [FlowStep("upilot.flow.ui.set_value", Subtitle = "设置 UI Toolkit 控件值", Description = "提交一次强类型值赋值，并在独立阶段回读。")]
    public sealed class FlowUiSetValueStep : FlowUiValueStepBase
    { public FlowUiSetValueStep() : base("set_value") { } }
    [FlowStep("upilot.flow.ui.set_slider", Subtitle = "设置 UI Toolkit 滑块值", Description = "按冻结且经过范围约束的值进行强类型滑块赋值，并在独立阶段回读。")]
    public sealed class FlowUiSetSliderStep : FlowUiValueStepBase
    { public FlowUiSetSliderStep() : base("set_slider") { } }
    [FlowStep("upilot.flow.ui.toggle_foldout", Subtitle = "切换 UI Toolkit 折叠状态", Description = "按冻结的相对切换或显式值，对 Foldout 执行一次赋值。")]
    public sealed class FlowUiToggleFoldoutStep : FlowUiValueStepBase
    { public FlowUiToggleFoldoutStep() : base("toggle_foldout") { } }
    [FlowStep("upilot.flow.ui.assert_value", Subtitle = "验证 UI Toolkit 控件值", Description = "验证经过审查的强类型控件值，不支持任意 getter。")]
    public sealed class FlowUiAssertValueStep : FlowUiValueStepBase
    { public FlowUiAssertValueStep() : base("assert_value") { } }
}
