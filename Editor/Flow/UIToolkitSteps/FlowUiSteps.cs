using System;
using System.Linq;
using CodingRiver.UPilot.Flow;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>UI action syntax on original phased callbacks; no IAction, private wait, host acquisition or separate runner.</summary>
    public abstract class FlowUiStepBase : FlowPhasedStepBase, IFlowPhaseContinuationStep, IFlowStepMetadataProvider
    {
        private const string ObserveOperation = "flow.ui.observe";
        private const string FocusOperation = "flow.ui.focus";
        private const string PropertyObserveOperation = "flow.ui.property.observe";
        private readonly string _action;
        private string _runId, _instanceId, _arguments, _expected, _serviceLifetime, _bindingToken;
        private FlowUiRootBinding _root;
        private FlowUiSelector _selector;
        private VisualElement _target;
        private bool _focusDispatched, _propertyObserved, _propertyMatched;
        private FlowUiFocusRecovery _focus;
        private FlowUiPropertyAssertion _propertyAssertion;
        [Serializable] private sealed class Intent { public string bindingToken, serviceLifetime; }
        [Serializable] private sealed class Receipt { public string bindingToken; public bool focusDispatched; public int focusRecoveryAttempts; }
        [Serializable] private sealed class PropertyReceipt { public string contract, bindingToken, observationTicketId, childRunId, instanceId, operationId; public bool propertyObserved, propertyMatched; }
        protected FlowUiStepBase(string action) { _action = action; }
        public FlowStepMetadata DescribeMetadata() => new() {
            argumentEncoding = "json", recoverySupport = "unsupported",
            argumentSchema = "{\"type\":\"object\",\"properties\":{\"contract\":{\"type\":\"string\"},\"actionKey\":{\"type\":\"string\"},\"displayName\":{\"type\":\"string\"},\"parameters\":{\"type\":\"object\"}},\"required\":[\"contract\",\"actionKey\",\"displayName\",\"parameters\"],\"additionalProperties\":false}",
        };
        private (FlowUiSelector Selector, string Expected, FlowUiPropertyAssertion Property) Parse(string arguments)
        {
            var envelope = FlowCapabilityJson.Object(arguments, "contract", "actionKey", "displayName", "parameters");
            if (FlowCapabilityJson.String(envelope, "contract", required: true) != "upilot.flow.ui-action/1"
                || FlowCapabilityJson.String(envelope, "actionKey", required: true) != "flow.ui.action/" + _action)
                throw new FormatException("FLOW_UI_ACTION_CONTRACT_MISMATCH");
            FlowStepJsonCodec.RequiredString(envelope, "displayName", false);
            var parameters = envelope.Element("parameters");
            bool text = _action == "assert_text" || _action == "assert_text_contains";
            bool property = _action == "assert_property";
            FlowCapabilityJson.Fields(parameters, property ? new[] { "selector", "property", "expected", "timeout" }
                : text ? new[] { "selector", "expected", "timeout" } : new[] { "selector", "timeout" });
            foreach (var field in parameters.Elements()) FlowStepJsonCodec.RequireType(field, "string");
            string selector = FlowCapabilityJson.String(parameters, "selector", required: true);
            string expected = property ? FlowStepJsonCodec.RequiredString(parameters, "expected", false)
                : text ? FlowCapabilityJson.String(parameters, "expected", required: true) : "";
            var assertion = property ? new FlowUiPropertyAssertion(FlowCapabilityJson.String(parameters, "property", required: true), expected) : null;
            // Already rendered UI envelope; timeout is owned by the compiled Action, not another local timer.
            return (new FlowUiSelector(selector), expected, assertion);
        }
        public override string Validate(string runId, string instanceId, string contextJson, string arguments)
        {
            try { Parse(arguments); return ValidationOk(); }
            catch (Exception error)
            {
                return ValidationError("FLOW_UI_ARGUMENT_UNSUPPORTED", "UI arguments or selector capability are unsupported.", error);
            }
        }
        public override void Execute(string runId, string instanceId, string contextJson, string arguments)
        {
            if (!AcceptedExecution) throw new InvalidOperationException("FLOW_UI_PHASE_ONE_EXECUTION_REQUIRED");
            var parsed = Parse(arguments); _selector = parsed.Selector; _expected = parsed.Expected; _propertyAssertion = parsed.Property;
            _runId = runId; _instanceId = instanceId; _arguments = arguments;
            _serviceLifetime = UPilotMcpServerManager.Instance.LifecycleSnapshot.ServiceLifetime;
            _bindingToken = Guid.NewGuid().ToString("N");
            _root = new FlowUiRootBinding(FlowStepServices.Current.ResolveReadyFlowUiRoot(runId, instanceId, contextJson));
            if (_propertyAssertion != null) PreparePropertyTarget(runId, instanceId, contextJson);
            else Observe(runId, instanceId, contextJson);
            if (IsRunning) Propose(runId, instanceId, "prepare0", "");
        }
        private void RequireBinding(string runId, string instanceId, string contextJson)
        {
            if (_root == null || _selector == null || _runId != runId || _instanceId != instanceId)
                throw new InvalidOperationException("FLOW_UI_ORIGINAL_BINDING_MISSING");
            _root.RequireCurrent(FlowStepServices.Current.ResolveReadyFlowUiRoot(runId, instanceId, contextJson));
            if (_target != null) _root.RequireTarget(_target);
        }
        private void PreparePropertyTarget(string runId, string instanceId, string contextJson)
        {
            RequireBinding(runId, instanceId, contextJson);
            var candidate = FlowUiSelector.Unique(_selector.Find(_root));
            if (!ElementVisibilityEvaluator.IsVisible(candidate)) return;
            PreviewElement(candidate, _action != "focus");
            _root.RequireTarget(candidate); _propertyAssertion.RequireTargetType(candidate); _target = candidate;
        }
        private void Observe(string runId, string instanceId, string contextJson)
        {
            RequireBinding(runId, instanceId, contextJson);
            if (_action == "focus" && _focusDispatched)
            {
                _root.RequireTarget(_target);
                if (_focus.HasFocus(_target)) Succeed();
                return;
            }
            var candidate = _target ?? FlowUiSelector.Unique(_selector.Find(_root));
            bool visible = ElementVisibilityEvaluator.IsVisible(candidate);
            if (visible) PreviewElement(candidate, _action != "focus");
            if (_action == "assert_not_visible") { if (!visible) Succeed(); return; }
            if (!visible) return;
            _root.RequireTarget(candidate);
            _target ??= candidate; // Freeze the first unique visible exact target. Never replace by a same-name object.
            switch (_action)
            {
                case "wait_for_element": case "assert_visible": Succeed(); return;
                case "assert_enabled":
                    if (!_target.enabledInHierarchy) AssertionFailed("The visible target is disabled."); else Succeed(); return;
                case "assert_disabled":
                    if (_target.enabledInHierarchy) AssertionFailed("The visible target is enabled."); else Succeed(); return;
                case "assert_text": case "assert_text_contains":
                    AssertTargetText(_target, _expected); return;
                case "assert_property":
                    _propertyMatched = _propertyAssertion.Matches(_target); _propertyObserved = true;
                    if (_propertyMatched) Succeed(); else AssertionFailed("The visible target's audited typed property does not match.");
                    return;
                case "focus":
                    if (!FlowUiSelector.IsFocusable(_target)) throw new FlowStepException("FLOW_UI_TARGET_NOT_FOCUSABLE", "The exact visible target is not focusable.");
                    return;
                default: throw new NotSupportedException("FLOW_UI_ACTION_UNSUPPORTED");
            }
        }
        private void AssertionFailed(string message)
        {
            Fail("FLOW_UI_ASSERTION_FAILED", message, "[UPilot Flow] " + _action + ": " + message);
        }
        private void AssertTargetText(VisualElement target, string expected)
        {
            string actual = FlowUiSelector.ReadText(target);
            bool matches = _action == "assert_text" ? string.Equals(actual, expected, StringComparison.Ordinal)
                : actual != null && actual.IndexOf(expected, StringComparison.Ordinal) >= 0;
            if (matches) Succeed(); else AssertionFailed("The visible target's typed text does not match.");
        }
        private string IntentJson() => JsonUtility.ToJson(new Intent { bindingToken = _bindingToken, serviceLifetime = _serviceLifetime });
        private void Propose(string runId, string instanceId, string key, string predecessor)
        {
            string operation = _propertyAssertion != null ? PropertyObserveOperation
                : _action == "focus" && _target != null && (!_focusDispatched || !_focus.HasFocus(_target)) ? FocusOperation : ObserveOperation;
            ProposePhase(runId, instanceId, key, operation, IntentJson(), predecessorTicketId: predecessor);
        }
        public override void ExecuteCommittedPhase(FlowCommittedPhase phase)
        {
            if (phase == null) throw new ArgumentNullException(nameof(phase));
            RequirePhase(phase, phase.Operation);
            var intent = JsonUtility.FromJson<Intent>(phase.PayloadJson);
            if (phase.Arguments != _arguments || intent?.bindingToken != _bindingToken || intent.serviceLifetime != _serviceLifetime)
                throw new InvalidOperationException("FLOW_UI_PHASE_BINDING_STALE");
            RequireBinding(phase.RunId, phase.InstanceId, phase.ContextJson);
            if (_propertyAssertion != null)
            {
                RequirePhase(phase, PropertyObserveOperation);
                RequireOriginalNativeContinuation(phase, _serviceLifetime);
                Observe(phase.RunId, phase.InstanceId, phase.ContextJson);
                RequireOriginalNativeContinuation(phase, _serviceLifetime);
                RequireBinding(phase.RunId, phase.InstanceId, phase.ContextJson);
                if (_propertyObserved) SaveCheckpoint(phase.RunId, phase.InstanceId, JsonUtility.ToJson(new PropertyReceipt {
                    contract = "upilot.flow.ui.property-observation/1", bindingToken = _bindingToken, observationTicketId = phase.TicketId,
                    childRunId = phase.RunId, instanceId = phase.InstanceId, operationId = phase.OperationId,
                    propertyObserved = true, propertyMatched = _propertyMatched }));
                return;
            }
            if (phase.Operation == ObserveOperation) { Observe(phase.RunId, phase.InstanceId, phase.ContextJson); return; }
            RequirePhase(phase, FocusOperation);
            if (_action != "focus" || _target == null)
                throw new InvalidOperationException("FLOW_UI_FOCUS_REPLAY_FORBIDDEN");
            if (!ElementVisibilityEvaluator.IsVisible(_target) || !FlowUiSelector.IsFocusable(_target))
                throw new InvalidOperationException("FLOW_UI_FOCUS_TARGET_CHANGED");
            RequireOriginalNativeContinuation(phase, _serviceLifetime);
            _root.RequireTarget(_target); FlowUiSelector.RequireAuditedFocusTarget(_target);
            FlowUiDispatcherGuard.RequireOpen(_target);
            _focusDispatched = true; // Each subsequent recovery has a new original-owner phase ticket.
            _focus ??= new FlowUiFocusRecovery(_root);
            _focus.Ensure(_target, () => { RequireOriginalNativeContinuation(phase, _serviceLifetime); RequireBinding(phase.RunId, phase.InstanceId, phase.ContextJson); });
            RequireOriginalNativeContinuation(phase, _serviceLifetime);
            RequireBinding(phase.RunId, phase.InstanceId, phase.ContextJson);
            FlowUiDispatcherGuard.RequireOpen(_target);
            SaveCheckpoint(phase.RunId, phase.InstanceId, JsonUtility.ToJson(new Receipt { bindingToken = _bindingToken, focusDispatched = true,
                focusRecoveryAttempts = _focus.RecoveryAttempts }));
        }
        public void PlanNextPhase(FlowPhaseContinuation continuation)
        {
            if (!IsRunning) return;
            var previous = continuation?.PreviousPhase;
            if (previous == null || previous.RunId != _runId || previous.InstanceId != _instanceId
                || previous.Operation != ObserveOperation && previous.Operation != FocusOperation && previous.Operation != PropertyObserveOperation)
                throw new InvalidOperationException("FLOW_UI_PHASE_PREDECESSOR_MISMATCH");
            Propose(previous.RunId, previous.InstanceId, "observe" + continuation.ObservationRevision, previous.TicketId);
        }
        // Poll is a cached observation only. All continuation scheduling remains inside original owner callbacks.
        public override string Poll(string runId, string instanceId, string contextJson, string arguments) => base.Poll(runId, instanceId, contextJson, arguments);
    }
    [FlowStep("upilot.flow.ui.wait_for_element", Subtitle = "等待 UI Toolkit 元素", Description = "在精确且已接受的 Flow 夹具中显式等待元素。")]
    public sealed class FlowUiWaitForElementStep : FlowUiStepBase
    { public FlowUiWaitForElementStep() : base("wait_for_element") { } }
    [FlowStep("upilot.flow.ui.assert_visible", Subtitle = "验证 UI Toolkit 元素可见", Description = "在精确且已接受的 Flow 夹具中验证元素可见。")]
    public sealed class FlowUiAssertVisibleStep : FlowUiStepBase
    { public FlowUiAssertVisibleStep() : base("assert_visible") { } }
    [FlowStep("upilot.flow.ui.assert_not_visible", Subtitle = "验证 UI Toolkit 元素不可见", Description = "在精确且已接受的 Flow 夹具中验证元素不可见。")]
    public sealed class FlowUiAssertNotVisibleStep : FlowUiStepBase
    { public FlowUiAssertNotVisibleStep() : base("assert_not_visible") { } }
    [FlowStep("upilot.flow.ui.assert_enabled", Subtitle = "验证 UI Toolkit 元素启用", Description = "在精确且已接受的 Flow 夹具中验证元素启用。")]
    public sealed class FlowUiAssertEnabledStep : FlowUiStepBase
    { public FlowUiAssertEnabledStep() : base("assert_enabled") { } }
    [FlowStep("upilot.flow.ui.assert_disabled", Subtitle = "验证 UI Toolkit 元素禁用", Description = "在精确且已接受的 Flow 夹具中验证元素禁用。")]
    public sealed class FlowUiAssertDisabledStep : FlowUiStepBase
    { public FlowUiAssertDisabledStep() : base("assert_disabled") { } }
    [FlowStep("upilot.flow.ui.assert_text", Subtitle = "验证 UI Toolkit 文本", Description = "在精确且已接受的 Flow 夹具中验证文本相等。")]
    public sealed class FlowUiAssertTextStep : FlowUiStepBase
    { public FlowUiAssertTextStep() : base("assert_text") { } }
    [FlowStep("upilot.flow.ui.assert_text_contains", Subtitle = "验证 UI Toolkit 文本包含内容", Description = "在精确且已接受的 Flow 夹具中验证文本包含指定内容。")]
    public sealed class FlowUiAssertTextContainsStep : FlowUiStepBase
    { public FlowUiAssertTextContainsStep() : base("assert_text_contains") { } }
    [FlowStep("upilot.flow.ui.assert_property", Subtitle = "验证 UI Toolkit 元素属性", Description = "在原始已提交的观察阶段验证经过审查的内置属性，不使用反射 getter 或对象格式化。")]
    public sealed class FlowUiAssertPropertyStep : FlowUiStepBase
    { public FlowUiAssertPropertyStep() : base("assert_property") { } }
    [FlowStep("upilot.flow.ui.focus", Subtitle = "聚焦 UI Toolkit 元素", Description = "在精确且已接受的 Flow 夹具中显式获取焦点。")]
    public sealed class FlowUiFocusStep : FlowUiStepBase
    { public FlowUiFocusStep() : base("focus") { } }
}
