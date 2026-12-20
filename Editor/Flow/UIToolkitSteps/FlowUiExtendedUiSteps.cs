using System;
using System.Collections.Generic;
using System.Linq;
using CodingRiver.UPilot.Flow;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>All planning/dispatch/polling stays on the original FlowStepExecutor.</summary>
    public abstract class FlowUiExtendedUiStepBase : FlowPhasedStepBase, IFlowPhaseContinuationStep, IFlowStepMetadataProvider
    {
        private const string Prefix = "flow.ui.extended.";
        private readonly string _action;
        private string _runId, _instanceId, _arguments, _lifetime, _token;
        private FlowUiExtendedActionRequest _request;
        private FlowUiRootBinding _root;
        private FlowUiExtendedActionBinding _binding;
        private IFlowNativeActionBinding<UnityEngine.UIElements.VisualElement> _native;
        private bool WantsNative => _request.Get("driver", "uitoolkit-synthetic") != "uitoolkit-synthetic";
        private string NextKind => _native?.NextKind ?? _binding?.NextKind ?? "bind";
        private bool _frozen;
        [Serializable] private sealed class Intent { public string bindingToken, serviceLifetime; }
        [Serializable] private sealed class Receipt
        {
            public string contract = "upilot.flow.extended-ui/1", action, bindingToken, operationId, ticketId, readbackScope, driver, nativeReceiptJson, pointerPlanJson;
            public int nativeCallsCompleted, focusRecoveryAttempts, replayedInputEvents;
            public bool nativeEffectDispatched, readbackVerified, mutationUnverified;
        }
        protected FlowUiExtendedUiStepBase(string action) { _action = action; }
        public FlowStepMetadata DescribeMetadata() => new() {
            argumentEncoding = "json", recoverySupport = "unsupported",
            argumentSchema = "{\"type\":\"object\",\"properties\":{\"contract\":{\"type\":\"string\"},\"actionKey\":{\"type\":\"string\"},\"displayName\":{\"type\":\"string\"},\"parameters\":{\"type\":\"object\"}},\"required\":[\"contract\",\"actionKey\",\"displayName\",\"parameters\"],\"additionalProperties\":false}"
        };
        private FlowUiExtendedActionRequest Parse(string arguments)
        {
            var envelope = FlowCapabilityJson.Object(arguments, "contract", "actionKey", "displayName", "parameters");
            if (FlowCapabilityJson.String(envelope, "contract", required: true) != "upilot.flow.ui-action/1"
                || FlowCapabilityJson.String(envelope, "actionKey", required: true) != "flow.ui.action/" + _action)
                throw new FormatException("FLOW_UI_ACTION_CONTRACT_MISMATCH");
            FlowStepJsonCodec.RequiredString(envelope, "displayName", false);
            var parameters = envelope.Element("parameters");
            FlowCapabilityJson.Fields(parameters, FlowUiExtendedActionRequest.Fields(_action));
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var field in parameters.Elements()) { FlowStepJsonCodec.RequireType(field, "string"); values.Add(field.Name.LocalName, field.Value); }
            return new FlowUiExtendedActionRequest(_action, values);
        }
        public override string Validate(string runId, string instanceId, string contextJson, string arguments)
        {
            try { Parse(arguments); return ValidationOk(); }
            catch (Exception error) { return ValidationError("FLOW_UI_EXTENDED_ARGUMENT_INVALID", "Invalid explicit UI action grammar.", error); }
        }
        public override void Execute(string runId, string instanceId, string contextJson, string arguments)
        {
            if (!AcceptedExecution) throw new InvalidOperationException("FLOW_UI_PHASE_ONE_EXECUTION_REQUIRED");
            FlowStepServices.Current.RequireMainThread();
            _request = Parse(arguments); _runId = runId; _instanceId = instanceId; _arguments = arguments;
            _lifetime = UPilotMcpServerManager.Instance.LifecycleSnapshot.ServiceLifetime; _token = Guid.NewGuid().ToString("N");
            _root = new FlowUiRootBinding(FlowStepServices.Current.ResolveReadyFlowUiRoot(runId, instanceId, contextJson));
            Propose(runId, instanceId, "initial", "");
        }
        private void RequireScope(string runId, string instanceId, string contextJson)
        {
            if (_runId != runId || _instanceId != instanceId || _root == null) throw new InvalidOperationException("FLOW_UI_ORIGINAL_BINDING_MISSING");
            _root.RequireCurrent(FlowStepServices.Current.ResolveReadyFlowUiRoot(runId, instanceId, contextJson));
        }
        private void Propose(string runId, string instanceId, string key, string predecessor) => ProposePhase(runId, instanceId, key,
            Prefix + NextKind, JsonUtility.ToJson(new Intent { bindingToken = _token, serviceLifetime = _lifetime }), predecessorTicketId: predecessor);
        public override void ExecuteCommittedPhase(FlowCommittedPhase phase)
        {
            RequirePhase(phase, phase.Operation); FlowStepServices.Current.RequireMainThread();
            if (_frozen) throw new InvalidOperationException("FLOW_UI_EXTENDED_CONTINUATION_FROZEN");
            var intent = JsonUtility.FromJson<Intent>(phase.PayloadJson);
            if (phase.Arguments != _arguments || intent?.bindingToken != _token || intent.serviceLifetime != _lifetime)
                throw new InvalidOperationException("FLOW_UI_EXTENDED_PHASE_BINDING_STALE");
            void Guard() { RequireOriginalNativeContinuation(phase, _lifetime); RequireScope(phase.RunId, phase.InstanceId, phase.ContextJson); }
            try
            {
                Guard(); string kind = NextKind;
                if (WantsNative)
                {
                    if (phase.Operation != Prefix + kind) throw new InvalidOperationException("FLOW_UI_NATIVE_PHASE_ORDER_CHANGED");
                    if (_native == null)
                    {
                        var found = _request.FindStart(_root);
                        if (found.Count == 0) return;
                        var target = FlowUiSelector.Unique(found);
                        if (!ElementVisibilityEvaluator.IsVisible(target)) return;
                        PreviewElement(target);
                        if (RejectUnsupportedTextTarget(target)) return;
                        _native = FlowStepServices.Current.BindReadyFlowUiAction(phase.RunId, phase.InstanceId,
                            phase.ContextJson, _action, _arguments, Guard);
                    }
                    else if (kind == "observe")
                    {
                        if (!_native.Observe(Guard)) throw new InvalidOperationException("FLOW_UI_NATIVE_READBACK_MISMATCH");
                        Guard(); Succeed();
                    }
                    else _native.DispatchOnce(kind, phase.TicketId, Guard);
                    Guard();
                    SaveCheckpoint(phase.RunId, phase.InstanceId, JsonUtility.ToJson(new Receipt { action = _action, bindingToken = _token,
                        operationId = phase.OperationId, ticketId = phase.TicketId, driver = _native.DriverName,
                        nativeCallsCompleted = _native.CompletedCalls, nativeEffectDispatched = _native.Dispatched,
                        readbackVerified = _native.ReadbackVerified, mutationUnverified = _native.MutationUnverified,
                        readbackScope = _action == "type_text" ? "text-buffer-selection-focus" : "delivered-native-event-edges",
                        nativeReceiptJson = _native.ReceiptJson }));
                    return;
                }
                if (phase.Operation != Prefix + kind) throw new InvalidOperationException("FLOW_UI_EXTENDED_PHASE_ORDER_CHANGED");
                if (_binding == null)
                {
                    var found = _request.FindStart(_root);
                    if (found.Count == 0) return; // Original owner polls, under its unchanged action deadline.
                    var target = FlowUiSelector.Unique(found);
                    if (!ElementVisibilityEvaluator.IsVisible(target)) return;
                    PreviewElement(target);
                    if (RejectUnsupportedTextTarget(target)) return;
                    _binding = new FlowUiExtendedActionBinding(_root, target, _request); Guard();
                }
                else if (kind == "observe")
                {
                    if (!_binding.Observe(Guard)) throw new InvalidOperationException("FLOW_UI_EXTENDED_READBACK_MISMATCH");
                    Guard(); Succeed();
                }
                else _binding.DispatchOnce(kind, phase.TicketId, Guard);
                Guard();
                SaveCheckpoint(phase.RunId, phase.InstanceId, JsonUtility.ToJson(new Receipt { action = _action, bindingToken = _token,
                    operationId = phase.OperationId, ticketId = phase.TicketId, driver = "uitoolkit-synthetic", pointerPlanJson = _binding.PointerPlanJson, nativeCallsCompleted = _binding.CompletedCalls, replayedInputEvents = _binding.ReplayedInputEvents, focusRecoveryAttempts = _binding.FocusRecoveryAttempts,
                    readbackScope = _action switch { "type_text" => "text-buffer-selection-focus", "press_key_combination" => "delivered-key-edges",
                        "drag" or "drag_scroller" => "delivered-pointer-edges", "hover" => "delivered-pointer-move",
                        "scroll" when _request.Get("mode", "wheel") == "wheel" => "delivered-wheel-event",
                        "navigate_breadcrumb" => "delivered-click-event", "sort_column" => "sort-configuration", _ => "typed-target-state" },
                    nativeEffectDispatched = _binding.Dispatched, readbackVerified = _binding.ReadbackVerified, mutationUnverified = _binding.MutationUnverified }));
            }
            catch { _frozen = true; throw; }
        }
        private bool RejectUnsupportedTextTarget(UnityEngine.UIElements.VisualElement target)
        {
            if (_action != "type_text" || target.GetType() == typeof(UnityEngine.UIElements.TextField)) return false;
            // This is a verified pre-dispatch rejection, not an uncertain native effect.
            // Return a failed business result while retaining the observed phase receipt.
            Fail("FLOW_UI_TEXT_BUILTIN_TEXT_FIELD_REQUIRED", "Text input requires a built-in TextField; no input was dispatched.");
            return true;
        }
        public void PlanNextPhase(FlowPhaseContinuation continuation)
        {
            if (!IsRunning || _frozen) return;
            var prior = continuation?.PreviousPhase;
            if (prior == null || prior.RunId != _runId || prior.InstanceId != _instanceId || !prior.Operation.StartsWith(Prefix, StringComparison.Ordinal))
                throw new InvalidOperationException("FLOW_UI_EXTENDED_PHASE_PREDECESSOR_CHANGED");
            if (_binding != null && !_binding.ReadyForNext || _native != null && !_native.ReadyForNext) return; // No timer/update subscription or new budget.
            Propose(_runId, _instanceId, "next" + continuation.ObservationRevision, prior.TicketId);
        }
        public override string Cleanup(string runId, string instanceId, string contextJson, string arguments)
        {
            if (_binding?.MutationUnverified != true && _native?.MutationUnverified != true) return base.Cleanup(runId, instanceId, contextJson, arguments);
            return CleanupFailure("FLOW_UI_EXTENDED_EFFECT_UNVERIFIED",
                "[UPilot Flow] UI action has partial/unverified effects; no retry, input release, model compensation or host replacement is dispatched by cleanup.");
        }
    }
    [FlowStep("upilot.flow.ui.type_text", Subtitle = "输入 UI Toolkit 文本", PollIntervalSeconds = 0, Description = "在冻结的 TextField 文本选择范围内显式派发合成文本按键事件，每次事件都验证缓冲区、选择范围和焦点；延迟提交字段仅证明缓冲区变化，不隐式提交。")]
    public sealed class FlowUiTypeTextStep : FlowUiExtendedUiStepBase { public FlowUiTypeTextStep() : base("type_text") { } }
    [FlowStep("upilot.flow.ui.press_key_combination", Subtitle = "发送 UI Toolkit 组合键", PollIntervalSeconds = 0, Description = "显式派发一个主按键的合成组合键，分别提交修饰键的按下与释放事件，不追加命令。")]
    public sealed class FlowUiPressKeyCombinationStep : FlowUiExtendedUiStepBase { public FlowUiPressKeyCombinationStep() : base("press_key_combination") { } }
    [FlowStep("upilot.flow.ui.hover", Subtitle = "悬停 UI Toolkit 元素", PollIntervalSeconds = 0, Description = "显式移动指针一次，并由归属方轮询保持时间，不隐式获取焦点。")]
    public sealed class FlowUiHoverStep : FlowUiExtendedUiStepBase { public FlowUiHoverStep() : base("hover") { } }
    [FlowStep("upilot.flow.ui.scroll", Subtitle = "滚动 UI Toolkit 视图", PollIntervalSeconds = 0, Description = "显式选择滚轮输入或相对滚动偏移赋值，两者互斥。")]
    public sealed class FlowUiScrollStep : FlowUiExtendedUiStepBase { public FlowUiScrollStep() : base("scroll") { } }
    [FlowStep("upilot.flow.ui.drag", Subtitle = "拖拽 UI Toolkit 元素", PollIntervalSeconds = 0, Description = "在精确归属的面板上按选择器或坐标拖拽指针，分别提交每次按下、移动和释放事件，不回退为语义尺寸修改。")]
    public sealed class FlowUiDragStep : FlowUiExtendedUiStepBase { public FlowUiDragStep() : base("drag") { } }
    [FlowStep("upilot.flow.ui.drag_scroller", Subtitle = "拖动 UI Toolkit 滚动条", PollIntervalSeconds = 0, Description = "对精确 Scroller 的滑块或轨道执行指针拖拽，显式指定帧数并由归属方轮询持续时间，不用属性赋值补偿结果。")]
    public sealed class FlowUiDragScrollerStep : FlowUiExtendedUiStepBase { public FlowUiDragScrollerStep() : base("drag_scroller") { } }
    [FlowStep("upilot.flow.ui.select_list_item", Subtitle = "选择 UI Toolkit 列表项", Description = "对 ListView／MultiColumnListView 执行强类型选择，显式指定单个或多个索引，并保持数据源稳定。")]
    public sealed class FlowUiSelectListItemStep : FlowUiExtendedUiStepBase { public FlowUiSelectListItemStep() : base("select_list_item") { } }
    [FlowStep("upilot.flow.ui.drag_reorder", Subtitle = "调整 UI Toolkit 列表顺序", Description = "通过显式语义操作分别执行列表移除、插入和刷新，并精确回读数据源；不代表真实指针拖拽覆盖。")]
    public sealed class FlowUiDragReorderStep : FlowUiExtendedUiStepBase { public FlowUiDragReorderStep() : base("drag_reorder") { } }
    [FlowStep("upilot.flow.ui.select_tree_item", Subtitle = "选择 UI Toolkit 树节点", Description = "通过 TreeView 的稳定条目 ID、索引或字符串模型标签执行强类型选择，并精确回读。")]
    public sealed class FlowUiSelectTreeItemStep : FlowUiExtendedUiStepBase { public FlowUiSelectTreeItemStep() : base("select_tree_item") { } }
    [FlowStep("upilot.flow.ui.select_tab", Subtitle = "切换 UI Toolkit 页签", Description = "通过 Unity 6 的强类型 TabView.activeTab 选择页签并回读。")]
    public sealed class FlowUiSelectTabStep : FlowUiExtendedUiStepBase { public FlowUiSelectTabStep() : base("select_tab") { } }
    [FlowStep("upilot.flow.ui.close_tab", Subtitle = "关闭 UI Toolkit 页签", Description = "对 Unity 6 精确页签的原生关闭按钮派发输入并保留关闭否决行为；不直接调用 Remove 或回退调用回调。")]
    public sealed class FlowUiCloseTabStep : FlowUiExtendedUiStepBase { public FlowUiCloseTabStep() : base("close_tab") { } }
    [FlowStep("upilot.flow.ui.navigate_breadcrumb", Subtitle = "点击 UI Toolkit 面包屑", PollIntervalSeconds = 0, Description = "向精确面包屑按钮派发一次合成点击，并要求事件回执，不通过反射回退调用委托。")]
    public sealed class FlowUiNavigateBreadcrumbStep : FlowUiExtendedUiStepBase { public FlowUiNavigateBreadcrumbStep() : base("navigate_breadcrumb") { } }
    [FlowStep("upilot.flow.ui.sort_column", Subtitle = "设置 UI Toolkit 列排序", Description = "分别执行强类型排序模式设置、清除和描述配置阶段；不调用私有自定义回调，也不据此断言模型顺序。")]
    public sealed class FlowUiSortColumnStep : FlowUiExtendedUiStepBase { public FlowUiSortColumnStep() : base("sort_column") { } }
    [FlowStep("upilot.flow.ui.click_popup_item", Subtitle = "选择 UI Toolkit 下拉项", Description = "显式替换 Dropdown 选项、确保 Mask 选项已选中，或执行语义赋值；不代表真实弹出菜单输入。")]
    public sealed class FlowUiClickPopupItemStep : FlowUiExtendedUiStepBase { public FlowUiClickPopupItemStep() : base("click_popup_item") { } }
}
