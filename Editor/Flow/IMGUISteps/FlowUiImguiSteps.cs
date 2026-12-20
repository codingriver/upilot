using System;
using CodingRiver.UPilot.Flow;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>IMGUI actions use the original Flow executor, phase tickets, cancellation and cleanup budget.</summary>
    public abstract class FlowUiImguiStepBase : FlowPhasedStepBase, IFlowPhaseContinuationStep, IFlowStepMetadataProvider
    {
        private const string Prefix = "flow.imgui.native.";
        private readonly string _action;
        private string _run, _instance, _arguments, _lifetime, _token;
        private EditorWindow _window;
        private VisualElement _root;
        private FlowImguiActionBinding _binding;
        [Serializable] private sealed class Intent { public string bindingToken, serviceLifetime, action; }
        protected FlowUiImguiStepBase(string action) { _action = action; }
        public FlowStepMetadata DescribeMetadata() => new() {
            argumentEncoding = "json", recoverySupport = "unsupported",
            outputSchema = "{\"type\":\"object\",\"properties\":{\"value\":{\"type\":\"string\"}},\"additionalProperties\":false}",
            argumentSchema = "{\"type\":\"object\",\"properties\":{\"contract\":{\"type\":\"string\"},\"actionKey\":{\"type\":\"string\"},\"displayName\":{\"type\":\"string\"},\"parameters\":{\"type\":\"object\"}},\"required\":[\"contract\",\"actionKey\",\"displayName\",\"parameters\"],\"additionalProperties\":false}"
        };
        public override string Validate(string runId, string instanceId, string contextJson, string arguments)
        {
            try { FlowImguiActionRequest.Parse(_action, arguments); return ValidationOk(); }
            catch (Exception error)
            {
                return ValidationError("FLOW_IMGUI_ARGUMENT_UNSUPPORTED", "The explicit native IMGUI action contract is unsupported.", error);
            }
        }
        public override void Execute(string runId, string instanceId, string contextJson, string arguments)
        {
            if (!AcceptedExecution) throw new InvalidOperationException("FLOW_IMGUI_ACCEPTED_EXECUTION_REQUIRED");
            FlowImguiActionRequest.Parse(_action, arguments);
            _run = runId; _instance = instanceId; _arguments = arguments;
            _lifetime = UPilotMcpServerManager.Instance.LifecycleSnapshot.ServiceLifetime; _token = Guid.NewGuid().ToString("N");
            _root = FlowStepServices.Current.ResolveReadyFlowUiRoot(runId, instanceId, contextJson);
            _window = FlowStepServices.Current.ResolveReadyFlowUiHost(runId, instanceId, contextJson);
            void Credentials() => RequireCredentials(runId, instanceId, contextJson);
            _binding = FlowImguiActionBinding.Create(_window, _root, _action, arguments, Credentials);
            Propose(runId, instanceId, "prepare0", "");
        }
        private void RequireCredentials(string runId, string instanceId, string contextJson)
        {
            if (runId != _run || instanceId != _instance || _window == null || _root == null
                || !ReferenceEquals(_root, FlowStepServices.Current.ResolveReadyFlowUiRoot(runId, instanceId, contextJson))
                || !ReferenceEquals(_window, FlowStepServices.Current.ResolveReadyFlowUiHost(runId, instanceId, contextJson)))
                throw new InvalidOperationException("FLOW_IMGUI_ORIGINAL_CREDENTIALS_CHANGED");
        }
        private void Propose(string runId, string instanceId, string key, string predecessor)
        {
            string payload = JsonUtility.ToJson(new Intent { bindingToken = _token, serviceLifetime = _lifetime, action = _action });
            ProposePhase(runId, instanceId, key, Prefix + _binding.NextKind, payload, predecessorTicketId: predecessor);
        }
        public override void ExecuteCommittedPhase(FlowCommittedPhase phase)
        {
            if (phase == null) throw new ArgumentNullException(nameof(phase));
            RequirePhase(phase, phase.Operation);
            var intent = JsonUtility.FromJson<Intent>(phase.PayloadJson);
            if (phase.Arguments != _arguments || phase.RunId != _run || phase.InstanceId != _instance
                || intent?.bindingToken != _token || intent.serviceLifetime != _lifetime || intent.action != _action || _binding == null)
                throw new InvalidOperationException("FLOW_IMGUI_ORIGINAL_PHASE_BINDING_CHANGED");
            void Guard() { RequireOriginalNativeContinuation(phase, _lifetime); RequireCredentials(phase.RunId, phase.InstanceId, phase.ContextJson); }
            Guard();
            if (phase.Operation != Prefix + _binding.NextKind) throw new InvalidOperationException("FLOW_IMGUI_PHASE_SEQUENCE_CHANGED");
            try
            {
                if (_binding.NextKind == "observe")
                {
                    bool finished = _binding.Observe(Guard);
                    if (CanPreviewTarget && _binding.ReadTargetRect().HasValue)
                        PreviewWindowRect(_window, _binding.ReadTargetRect, _action.StartsWith("imgui_assert", StringComparison.Ordinal) ||
                            _action == "imgui_read_value" || _action == "imgui_wait");
                    if (finished)
                    {
                        if (_binding.PublishesValue)
                        {
                            string value = Quote(_binding.ObservedValue);
                            SaveSharedValue(_run, _instance, _binding.BagKey, value);
                            PublishOutput(_run, _instance, "value", value);
                        }
                        Succeed();
                    }
                }
                else _binding.DispatchOnce(_binding.NextKind, phase.TicketId, Guard, phase.DeadlineUtcMs);
            }
            catch
            {
                TrySaveFailureReceipt(_instance, "IMGUI failure receipt persistence also failed.",
                    () => SaveCheckpoint(_run, _instance, _binding.ReceiptJson));
                throw;
            }
            SaveCheckpoint(_run, _instance, _binding.ReceiptJson);
        }
        private static string Quote(string value)
        {
            var holder = new System.Xml.Linq.XElement("root", new System.Xml.Linq.XAttribute("type", "string"), value ?? "");
            return CodingRiver.UPilot.Flow.Core.FlowCanonicalJson.Write(holder);
        }
        public void PlanNextPhase(FlowPhaseContinuation continuation)
        {
            if (!IsRunning) return;
            var previous = continuation?.PreviousPhase;
            if (previous == null || previous.RunId != _run || previous.InstanceId != _instance || !previous.Operation.StartsWith(Prefix, StringComparison.Ordinal))
                throw new InvalidOperationException("FLOW_IMGUI_ORIGINAL_PREDECESSOR_CHANGED");
            Propose(_run, _instance, "native" + continuation.ObservationRevision, previous.TicketId);
        }
        public override string Cleanup(string runId, string instanceId, string contextJson, string arguments)
        {
            if (_binding == null) return base.Cleanup(runId, instanceId, contextJson, arguments);
            try { _binding.ReleaseCapture(() => FlowStepServices.Current.RequireOriginalFlowCleanup(_run, _instance, _lifetime)); }
            catch (Exception error)
            {
                var receiptError = RecordCleanupReceipt();
                if (receiptError != null) FlowStepDiagnostics.Capture(instanceId).Exception(receiptError, "Flow IMGUI cleanup receipt persistence also failed.");
                return CleanupFailure("FLOW_IMGUI_CAPTURE_RELEASE_UNVERIFIED", "Owned IMGUI technical capture hooks could not be verified released.", error);
            }
            var evidenceError = RecordCleanupReceipt();
            if (evidenceError != null)
                return CleanupFailure("FLOW_IMGUI_CLEANUP_EVIDENCE_UNVERIFIED", "Flow IMGUI cleanup receipt persistence failed.", evidenceError);
            if (!_binding.CaptureReleaseVerified || _binding.MutationUnverified)
            {
                return CleanupFailure(!_binding.CaptureReleaseVerified ? "FLOW_IMGUI_CAPTURE_RELEASE_UNVERIFIED" : "FLOW_IMGUI_MUTATION_UNVERIFIED",
                "[UPilot Flow] IMGUI mutation/readback or owned technical capture release remains unverified; cleanup sends no business event or restoration.");
            }
            return base.Cleanup(runId, instanceId, contextJson, arguments);
        }
        private Exception RecordCleanupReceipt()
        {
            try { SaveCheckpoint(_run, _instance, _binding.ReceiptJson); return null; }
            catch (Exception error) { return error; }
        }
    }
    [FlowStep("upilot.flow.ui.imgui_click", Subtitle = "点击 IMGUI 控件", PollIntervalSeconds = 0, Description = "在精确租用的宿主窗口中分别派发原生鼠标按下与释放事件，并验证真实 GUI 激活和回读结果。")]
    public sealed class FlowImguiClickStep : FlowUiImguiStepBase { public FlowImguiClickStep() : base("imgui_click") { } }
    [FlowStep("upilot.flow.ui.imgui_double_click", Subtitle = "双击 IMGUI 控件", PollIntervalSeconds = 0, Description = "在精确宿主窗口中分别提交四次原生鼠标事件，第二次点击的 clickCount 为 2，并验证真实激活。")]
    public sealed class FlowImguiDoubleClickStep : FlowUiImguiStepBase { public FlowImguiDoubleClickStep() : base("imgui_double_click") { } }
    [FlowStep("upilot.flow.ui.imgui_right_click", Subtitle = "右键点击 IMGUI 控件", PollIntervalSeconds = 0, Description = "在精确宿主窗口中派发右键按下与释放事件，并验证原生事件确实被消费。")]
    public sealed class FlowImguiRightClickStep : FlowUiImguiStepBase { public FlowImguiRightClickStep() : base("imgui_right_click") { } }
    [FlowStep("upilot.flow.ui.imgui_hover", Subtitle = "悬停 IMGUI 控件", PollIntervalSeconds = 0, Description = "向精确宿主窗口提交一次 MouseMove，并要求实际匹配的 OnGUI 回执。")]
    public sealed class FlowImguiHoverStep : FlowUiImguiStepBase { public FlowImguiHoverStep() : base("imgui_hover") { } }
    [FlowStep("upilot.flow.ui.imgui_type", Subtitle = "输入 IMGUI 文本", PollIntervalSeconds = 0, Description = "向真实文本控件输入文本，默认追加；replace=true 时显式清空原内容，并精确回读原生字符串值。")]
    public sealed class FlowImguiTypeStep : FlowUiImguiStepBase { public FlowImguiTypeStep() : base("imgui_type") { } }
    [FlowStep("upilot.flow.ui.imgui_focus", Subtitle = "聚焦 IMGUI 控件", PollIntervalSeconds = 0, Description = "在精确宿主窗口中，验证捕获目标对应的真实原生 keyboardControl 身份。")]
    public sealed class FlowImguiFocusStep : FlowUiImguiStepBase { public FlowImguiFocusStep() : base("imgui_focus") { } }
    [FlowStep("upilot.flow.ui.imgui_scroll", Subtitle = "滚动 IMGUI 控件", PollIntervalSeconds = 0, Description = "向精确选中的矩形区域派发一次 ScrollWheel，并验证 OnGUI 确实消费该事件。")]
    public sealed class FlowImguiScrollStep : FlowUiImguiStepBase { public FlowImguiScrollStep() : base("imgui_scroll") { } }
    [FlowStep("upilot.flow.ui.imgui_select_option", Subtitle = "选择 IMGUI 选项", PollIntervalSeconds = 0, Description = "回读真实 Popup 的选项和索引；可显式指定精确宿主窗口的 int 字段，不将无法解析的文本回退为索引 0。")]
    public sealed class FlowImguiSelectOptionStep : FlowUiImguiStepBase { public FlowImguiSelectOptionStep() : base("imgui_select_option") { } }
    [FlowStep("upilot.flow.ui.imgui_press_key", Subtitle = "发送 IMGUI 按键", PollIntervalSeconds = 0, Description = "在精确宿主窗口中分别派发原生按键按下与释放事件，并验证事件确实被消费。")]
    public sealed class FlowImguiPressKeyStep : FlowUiImguiStepBase { public FlowImguiPressKeyStep() : base("imgui_press_key") { } }
    [FlowStep("upilot.flow.ui.imgui_press_key_combination", Subtitle = "发送 IMGUI 组合键", PollIntervalSeconds = 0, Description = "在精确宿主窗口中显式指定修饰键，分别派发按键事件，保留原始票据并验证原生事件消费。")]
    public sealed class FlowImguiPressKeyCombinationStep : FlowUiImguiStepBase { public FlowImguiPressKeyCombinationStep() : base("imgui_press_key_combination") { } }
    [FlowStep("upilot.flow.ui.imgui_read_value", Subtitle = "读取 IMGUI 控件值", PollIntervalSeconds = 0, Description = "将实际成功的 OnGUI 调用所产生的强类型值写入原归属方的共享状态或输出，不推断未知值。")]
    public sealed class FlowImguiReadValueStep : FlowUiImguiStepBase { public FlowImguiReadValueStep() : base("imgui_read_value") { } }
    [FlowStep("upilot.flow.ui.imgui_assert_text", Subtitle = "验证 IMGUI 文本", PollIntervalSeconds = 0, Description = "验证实际原生控件调用中观察到的精确文本。")]
    public sealed class FlowImguiAssertTextStep : FlowUiImguiStepBase { public FlowImguiAssertTextStep() : base("imgui_assert_text") { } }
    [FlowStep("upilot.flow.ui.imgui_assert_visible", Subtitle = "验证 IMGUI 控件可见", PollIntervalSeconds = 0, Description = "要求在精确宿主窗口的新鲜 Repaint 回调中观察到一个具有有效正尺寸的控件。")]
    public sealed class FlowImguiAssertVisibleStep : FlowUiImguiStepBase { public FlowImguiAssertVisibleStep() : base("imgui_assert_visible") { } }
    [FlowStep("upilot.flow.ui.imgui_assert_value", Subtitle = "验证 IMGUI 控件值", PollIntervalSeconds = 0, Description = "验证实际 bool、string、索引或 float 值，不根据样式名称推断控件值。")]
    public sealed class FlowImguiAssertValueStep : FlowUiImguiStepBase { public FlowImguiAssertValueStep() : base("imgui_assert_value") { } }
    [FlowStep("upilot.flow.ui.imgui_wait", Subtitle = "等待 IMGUI 控件状态", PollIntervalSeconds = 0, Description = "在原归属方的截止时间内观察精确宿主窗口的新鲜原生快照，不使用私有计时器。")]
    public sealed class FlowImguiWaitStep : FlowUiImguiStepBase { public FlowImguiWaitStep() : base("imgui_wait") { } }
}
