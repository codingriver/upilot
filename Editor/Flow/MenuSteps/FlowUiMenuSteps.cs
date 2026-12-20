using System;
using CodingRiver.UPilot.Flow;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Thin phase client of the sole original FlowStepExecutor and retained SDK resource provider.</summary>
    public abstract class FlowUiMenuStepBase : FlowPhasedStepBase, IFlowPhaseContinuationStep, IFlowStepMetadataProvider
    {
        private const string Prefix = "flow.menu.";
        private readonly string _action;
        private string _runId, _instanceId, _arguments, _lifetime, _token;
        private FlowMenuActionRequest _request;
        private FlowUiRootBinding _root;
        private IFlowNativeActionBinding<UnityEngine.UIElements.VisualElement> _binding;
        private bool _frozen;
        private string NextKind => _binding?.NextKind ?? "bind";
        [Serializable] private sealed class Intent { public string bindingToken, serviceLifetime; }
        [Serializable] private sealed class Receipt
        {
            public string contract = "upilot.flow.menu-step/1", action, bindingToken, operationId, ticketId, driver, nativeReceiptJson;
            public int callsCompleted;
            public bool effectDispatched, readbackVerified, mutationUnverified;
        }
        protected FlowUiMenuStepBase(string action) { _action = action; }
        public FlowStepMetadata DescribeMetadata() => new() {
            argumentEncoding = "json", recoverySupport = "unsupported",
            argumentSchema = "{\"type\":\"object\",\"properties\":{\"contract\":{\"type\":\"string\"},\"actionKey\":{\"type\":\"string\"},\"displayName\":{\"type\":\"string\"},\"parameters\":{\"type\":\"object\"}},\"required\":[\"contract\",\"actionKey\",\"displayName\",\"parameters\"],\"additionalProperties\":false}"
        };
        public override string Validate(string runId, string instanceId, string contextJson, string arguments)
        {
            try { FlowMenuActionRequest.Parse(_action, arguments); return ValidationOk(); }
            catch (Exception error) { return ValidationError("FLOW_UI_MENU_ARGUMENT_INVALID", "Invalid explicit menu grammar.", error); }
        }
        public override void Execute(string runId, string instanceId, string contextJson, string arguments)
        {
            if (!AcceptedExecution) throw new InvalidOperationException("FLOW_UI_MENU_ONE_EXECUTION_REQUIRED");
            FlowStepServices.Current.RequireMainThread();
            _request = FlowMenuActionRequest.Parse(_action, arguments); _runId = runId; _instanceId = instanceId; _arguments = arguments;
            _lifetime = UPilotMcpServerManager.Instance.LifecycleSnapshot.ServiceLifetime; _token = Guid.NewGuid().ToString("N");
            _root = new FlowUiRootBinding(FlowStepServices.Current.ResolveReadyFlowUiRoot(runId, instanceId, contextJson));
            Propose("initial", "");
        }
        private void Propose(string key, string predecessor) => ProposePhase(_runId, _instanceId, key, Prefix + NextKind,
            JsonUtility.ToJson(new Intent { bindingToken = _token, serviceLifetime = _lifetime }), predecessorTicketId: predecessor);
        public override void ExecuteCommittedPhase(FlowCommittedPhase phase)
        {
            RequirePhase(phase, phase.Operation); FlowStepServices.Current.RequireMainThread();
            if (_frozen) throw new InvalidOperationException("FLOW_UI_MENU_CONTINUATION_FROZEN");
            var intent = JsonUtility.FromJson<Intent>(phase.PayloadJson);
            if (phase.RunId != _runId || phase.InstanceId != _instanceId || phase.Arguments != _arguments
                || intent?.bindingToken != _token || intent.serviceLifetime != _lifetime || phase.Operation != Prefix + NextKind)
                throw new InvalidOperationException("FLOW_UI_MENU_ORIGINAL_PHASE_BINDING_CHANGED");
            void Guard()
            {
                RequireOriginalNativeContinuation(phase, _lifetime);
                _root.RequireCurrent(FlowStepServices.Current.ResolveReadyFlowUiRoot(phase.RunId, phase.InstanceId, phase.ContextJson));
            }
            try
            {
                Guard();
                if (_binding == null)
                {
                    if (_request.Selector != null)
                    {
                        var found = _request.Selector.Find(_root); if (found.Count == 0) return;
                        var target = FlowUiSelector.Unique(found);
                        if (!ElementVisibilityEvaluator.IsVisible(target)) return;
                        PreviewElement(target, _action.StartsWith("assert_", StringComparison.Ordinal));
                    }
                    _binding = FlowStepServices.Current.BindReadyFlowUiAction(phase.RunId, phase.InstanceId,
                        phase.ContextJson, _action, _arguments, Guard);
                }
                else if (NextKind == "observe")
                {
                    if (!_binding.Observe(Guard)) return;
                    Guard(); Succeed();
                }
                else _binding.DispatchOnce(NextKind, phase.TicketId, Guard);
                Guard();
                SaveReceipt(phase);
            }
            catch
            {
                _frozen = true;
                TrySaveFailureReceipt(phase.InstanceId, "FLOW_UI_MENU_PARTIAL_RECEIPT_FAILED: Unable to persist partial native menu evidence.",
                    () => SaveReceipt(phase));
                throw;
            }
        }
        private void SaveReceipt(FlowCommittedPhase phase)
        {
            if (_binding == null) return;
            SaveCheckpoint(phase.RunId, phase.InstanceId, JsonUtility.ToJson(new Receipt { action = _action, bindingToken = _token,
                    operationId = phase.OperationId, ticketId = phase.TicketId, driver = _binding.DriverName,
                    callsCompleted = _binding.CompletedCalls, effectDispatched = _binding.Dispatched, readbackVerified = _binding.ReadbackVerified,
                    mutationUnverified = _binding.MutationUnverified, nativeReceiptJson = _binding.ReceiptJson }));
        }
        public void PlanNextPhase(FlowPhaseContinuation continuation)
        {
            if (!IsRunning || _frozen) return;
            var previous = continuation?.PreviousPhase;
            if (previous == null || previous.RunId != _runId || previous.InstanceId != _instanceId
                || !previous.Operation.StartsWith(Prefix, StringComparison.Ordinal)) throw new InvalidOperationException("FLOW_UI_MENU_ORIGINAL_PREDECESSOR_CHANGED");
            if (_binding != null && !_binding.ReadyForNext) return;
            Propose("next" + continuation.ObservationRevision, previous.TicketId);
        }
        public override string Cleanup(string runId, string instanceId, string contextJson, string arguments)
        {
            if (_binding?.MutationUnverified != true) return base.Cleanup(runId, instanceId, contextJson, arguments);
            return CleanupFailure("FLOW_UI_MENU_EFFECT_UNVERIFIED",
                "[UPilot Flow] Menu has partial or unverified effects. Its original fixture resource owner retains release; Step cleanup cannot retry selection, send Escape or replace a fixture.");
        }
    }
    [FlowStep("upilot.flow.ui.open_context_menu", Subtitle = "打开右键菜单", PollIntervalSeconds = 0, Description = "通过分别提交的 SDK 指针事件打开精确归属的右键菜单，并回读实际显示的菜单。")]
    public sealed class FlowUiOpenContextMenuStep : FlowUiMenuStepBase { public FlowUiOpenContextMenuStep() : base("open_context_menu") { } }
    [FlowStep("upilot.flow.ui.select_context_menu_item", Subtitle = "选择右键菜单项", PollIntervalSeconds = 0, Description = "从原先显示的右键菜单中选择唯一且启用的菜单项，随后显式丢弃该自有菜单。")]
    public sealed class FlowUiSelectContextMenuItemStep : FlowUiMenuStepBase { public FlowUiSelectContextMenuItemStep() : base("select_context_menu_item") { } }
    [FlowStep("upilot.flow.ui.open_popup_menu", Subtitle = "打开弹出菜单", PollIntervalSeconds = 0, Description = "通过分别提交的 SDK 指针事件打开精确归属的弹出菜单，并回读实际显示的菜单。")]
    public sealed class FlowUiOpenPopupMenuStep : FlowUiMenuStepBase { public FlowUiOpenPopupMenuStep() : base("open_popup_menu") { } }
    [FlowStep("upilot.flow.ui.select_popup_menu_item", Subtitle = "选择弹出菜单项", PollIntervalSeconds = 0, Description = "从原先显示的弹出菜单中选择唯一且启用的菜单项，随后显式丢弃该自有菜单。")]
    public sealed class FlowUiSelectPopupMenuItemStep : FlowUiMenuStepBase { public FlowUiSelectPopupMenuItemStep() : base("select_popup_menu_item") { } }
    [FlowStep("upilot.flow.ui.assert_menu_item", Subtitle = "验证菜单项可用", Description = "验证一个精确显示且自有的菜单中存在唯一、可见且启用的菜单项；不延迟准备、不打开菜单、不调用状态回调。")]
    public sealed class FlowUiAssertMenuItemStep : FlowUiMenuStepBase { public FlowUiAssertMenuItemStep() : base("assert_menu_item") { } }
    [FlowStep("upilot.flow.ui.assert_menu_item_disabled", Subtitle = "验证菜单项禁用", Description = "读取一个精确显示且自有菜单的状态标志，验证菜单项唯一、可见且禁用。")]
    public sealed class FlowUiAssertMenuItemDisabledStep : FlowUiMenuStepBase { public FlowUiAssertMenuItemDisabledStep() : base("assert_menu_item_disabled") { } }
    [FlowStep("upilot.flow.ui.menu_item", Subtitle = "操作或验证菜单项", PollIntervalSeconds = 0, Description = "可选地显式打开菜单，然后在同一个自有原生菜单中选择菜单项，或验证菜单项启用与禁用状态。")]
    public sealed class FlowUiMenuItemStep : FlowUiMenuStepBase { public FlowUiMenuItemStep() : base("menu_item") { } }
}
