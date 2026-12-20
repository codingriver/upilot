using System;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    [FlowStep("upilot.ensure_focus", Subtitle = "获取并验证交互焦点", Description = "为精确且已存在的编辑器宿主窗口或控件获取并验证所请求的焦点层级，三个焦点开关默认均为 true；与输入步骤共享该 Case 接收方的有界恢复预算，不重放输入。",
        ArgumentsExample = "{\"target\":{\"windowType\":\"Project.Editor.LoginWindow\",\"elementName\":\"username\"}}")]
    public sealed class EnsureFocusStep : FlowPhasedStepBase, IFlowStepMetadataProvider
    {
        private sealed class Arguments
        {
            internal EditorAutomationTarget target;
            internal bool os, view, control;
        }
        [Serializable] private sealed class Intent { public string token, lifetime; }
        [Serializable] private sealed class Receipt
        {
            public string windowHandle, elementName, inputPath = "explicit-focus-only";
            public bool requireOsForeground, requireUnityViewFocus, requireControlFocus, verified;
            public int recoveryAttempts;
        }
        private UPilotEditorAutomationService.PreparedTarget _target;
        private Arguments _arguments;
        private string _json, _lifetime;
        public FlowStepMetadata DescribeMetadata() => new() {
            allowedModes = new[] { "edit", "play", "pause" }, requirements = new[] { "authoritativeEditor", "writeAccess" },
            resourceClaims = new[] { "editorInput" }, completionKind = "verifiedFocus", recoverySupport = "unsupported",
            argumentSchema = "{\"type\":\"object\",\"properties\":{\"target\":{\"type\":\"object\",\"properties\":{\"windowType\":{\"type\":\"string\",\"minLength\":1},\"windowTitle\":{\"type\":\"string\"},\"windowHandle\":{\"type\":\"string\",\"minLength\":1},\"elementName\":{\"type\":\"string\",\"minLength\":1}},\"required\":[\"windowType\"],\"additionalProperties\":false},\"requireOsForeground\":{\"type\":\"boolean\",\"default\":true},\"requireUnityViewFocus\":{\"type\":\"boolean\",\"default\":true},\"requireControlFocus\":{\"type\":\"boolean\",\"default\":true}},\"required\":[\"target\"],\"additionalProperties\":false}"
        };
        private static Arguments Parse(string json)
        {
            var root = FlowCapabilityJson.Object(json, "target", "requireOsForeground", "requireUnityViewFocus", "requireControlFocus");
            var value = new Arguments {
                os = FlowCapabilityJson.Boolean(root, "requireOsForeground", true),
                view = FlowCapabilityJson.Boolean(root, "requireUnityViewFocus", true),
                control = FlowCapabilityJson.Boolean(root, "requireControlFocus", true)
            };
            if (!value.os && !value.view && !value.control) throw new FormatException("All layers are false; omit ensure_focus.");
            if (value.os && !value.view) throw new FormatException("Exact OS host verification requires Unity view focus in this driver.");
            var target = root.Element("target");
            if (target == null) throw new FormatException("An exact existing Editor target is required.");
            FlowCapabilityJson.Fields(target, "windowType", "windowTitle", "windowHandle", "elementName");
            value.target = new EditorAutomationTarget {
                windowType = FlowCapabilityJson.String(target, "windowType", required: true),
                windowTitle = FlowCapabilityJson.String(target, "windowTitle"),
                windowHandle = FlowCapabilityJson.String(target, "windowHandle"),
                elementName = FlowCapabilityJson.String(target, "elementName", required: value.control)
            };
            if (target.Element("windowHandle") != null && string.IsNullOrWhiteSpace(value.target.windowHandle)) throw new FormatException("windowHandle must be nonempty.");
            if (target.Element("elementName") != null && string.IsNullOrWhiteSpace(value.target.elementName)) throw new FormatException("elementName must be nonempty.");
            return value;
        }
        public override string Validate(string runId, string instanceId, string contextJson, string arguments)
        {
            try { Parse(arguments); return ValidationOk(); }
            catch (FormatException error) { return ValidationError("FLOW_FOCUS_ARGUMENT_INVALID", error.Message); }
        }
        public override void Execute(string runId, string instanceId, string contextJson, string arguments)
        {
            if (!AcceptedExecution) throw new InvalidOperationException("FLOW_FOCUS_COMMITTED_PHASE_REQUIRED");
            _arguments = Parse(arguments); _json = arguments;
            _target = UPilotEditorAutomationService.PrepareBoundTarget(_arguments.target, false);
            UPilotEditorAutomationService.ValidateFocusPrepared(_target, _arguments.os, _arguments.view, _arguments.control);
            if (CanPreviewTarget)
                PreviewTargets(false, EditorTargetPreview.Create(_target.window, _target.element, _target.imgui, _arguments.target.elementName, PreviewLabel));
            _lifetime = UPilotMcpServerManager.Instance.LifecycleSnapshot.ServiceLifetime;
            ProposePhase(runId, instanceId, "focus", "focus.ensure", JsonUtility.ToJson(new Intent { token = _target.token, lifetime = _lifetime }));
        }
        public override void ExecuteCommittedPhase(FlowCommittedPhase phase)
        {
            RequirePhase(phase, "focus.ensure");
            var intent = JsonUtility.FromJson<Intent>(phase.PayloadJson);
            if (_target == null || phase.Arguments != _json || intent?.token != _target.token || intent.lifetime != _lifetime)
                throw new InvalidOperationException("FLOW_FOCUS_ORIGINAL_BINDING_MISSING");
            var budget = new FlowFocusBudget(UPilotFocusController.TargetKey(_target.window, _target.element, _target.target.elementName));
            UPilotEditorAutomationService.EnsureFocusPrepared(_target, _arguments.os, _arguments.view, _arguments.control,
                budget, () => RequireOriginalNativeContinuation(phase, _lifetime));
            SaveCheckpoint(phase.RunId, phase.InstanceId, JsonUtility.ToJson(new Receipt {
                windowHandle = _target.handle, elementName = _target.target.elementName,
                requireOsForeground = _arguments.os, requireUnityViewFocus = _arguments.view,
                requireControlFocus = _arguments.control, verified = true, recoveryAttempts = budget.RecoveryAttempts }));
            Succeed();
        }
    }
}
