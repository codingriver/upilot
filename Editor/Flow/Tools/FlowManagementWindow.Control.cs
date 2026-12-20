using System;
using System.Globalization;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowManagementWindow
    {
        private const string FailurePausePrefix = "flow-policy/failure/";
        // A pending command receipt survives window reload; it never restores or advances a run.
        [SerializeField] private string _resumeCommandId = "", _resumeSuiteId = "", _resumeOperationId = "";
        internal Func<string, string, string, string, string> SubmitControl = FlowExecutionService.ControlFlowJson;
        internal Func<string, string, string> SubmitCancel = FlowExecutionService.CancelFlowJson;

        internal static bool CanCancelExecution(FlowExecutionService.CurrentSnapshot snapshot) =>
            HasCurrentExecution(snapshot) && snapshot.suite?.cancelRequested != true && snapshot.run?.cancelRequested != true
            && snapshot.suite?.stage != "Finalizing" && snapshot.run?.stage != "Finalizing";

        internal static bool IsExecutionPaused(FlowExecutionService.CurrentSnapshot snapshot) =>
            CanCancelExecution(snapshot) && snapshot.control != null && !snapshot.control.Terminal
            && snapshot.control.SuiteRunId == snapshot.suite?.suiteRunId
            && snapshot.control.OperationId == snapshot.suite?.operationId && snapshot.control.Mode == "Paused";

        internal static bool IsFailurePause(FlowExecutionService.CurrentSnapshot snapshot) =>
            IsExecutionPaused(snapshot) && snapshot.control.LastCommandKind == "Pause"
            && snapshot.control.LastCommandId.StartsWith(FailurePausePrefix, StringComparison.Ordinal);

        internal static string ExecutionPauseDetails(FlowExecutionService.CurrentSnapshot snapshot)
        {
            if (!IsExecutionPaused(snapshot)) return "";
            var control = snapshot.control;
            var options = snapshot.acceptedPlan?.ExecutionPolicy?.RunOptions;
            string detail = "Flow 调度已暂停；后续步骤（包括尚未执行的 Finally）等待继续或取消。Unity PlayMode 不会随之暂停。";
            if (IsFailurePause(snapshot))
            {
                string occurrence = control.LastCommandId.Substring(FailurePausePrefix.Length);
                var failed = snapshot.run?.steps?.FirstOrDefault(step => step.instanceId == occurrence);
                string nodeId = snapshot.occurrences?.FirstOrDefault(item => item.InstanceId == occurrence)?.NodeId;
                detail = "失败步骤：" + (nodeId ?? occurrence)
                    + (failed?.error == null ? "" : "\n" + failed.error.code + "：" + failed.error.message) + "\n" + detail;
                detail += options?.ContinueOnStepFailure == true
                    ? "\n继续后按本次运行策略执行后续 Normal，再进入 Finally；失败结果保留。"
                    : "\n继续执行后进入 Finally；失败结果保留。";
            }
            bool timed = options?.Unattended == true && options.PauseTimeoutMs > 0 && options.PauseTimeoutPolicy != "manual"
                && control.PauseDeadlineUtcMs > 0;
            long deadline = control.PauseDeadlineUtcMs > 0 ? control.PauseDeadlineUtcMs : control.DeadlineUtcMs;
            detail += timed ? "\n暂停到期策略：" + control.PauseTimeoutPolicy + "。" : "\n等待手动继续或取消；原用例/任务时限继续计时。";
            if (deadline > 0) detail += " 最晚至 " + DateTimeOffset.FromUnixTimeMilliseconds(deadline).ToLocalTime()
                .ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + "。";
            return detail;
        }

        internal bool ResumePending(FlowExecutionService.CurrentSnapshot snapshot) => !string.IsNullOrEmpty(_resumeCommandId)
            && snapshot?.suite?.suiteRunId == _resumeSuiteId && snapshot.suite.operationId == _resumeOperationId;

        private void ObserveResumeCommand(FlowExecutionService.CurrentSnapshot snapshot)
        {
            if (string.IsNullOrEmpty(_resumeCommandId) || !KnownSnapshot(snapshot)) return;
            if (!snapshot.busy || snapshot.suite != null && !ResumePending(snapshot)
                || ResumePending(snapshot) && (snapshot.suite.terminal || snapshot.control?.CommandIds.Contains(_resumeCommandId) == true))
                _resumeCommandId = _resumeSuiteId = _resumeOperationId = "";
        }

        private static bool SameExecution(FlowExecutionService.CurrentSnapshot expected, FlowExecutionService.CurrentSnapshot current) =>
            HasCurrentExecution(expected) && HasCurrentExecution(current)
            && (expected.suite?.suiteRunId ?? expected.run?.runId) == (current.suite?.suiteRunId ?? current.run?.runId)
            && (expected.suite?.operationId ?? expected.run?.operationId) == (current.suite?.operationId ?? current.run?.operationId);

        internal void ResumeExecution(FlowExecutionService.CurrentSnapshot expected)
        {
            try
            {
                var current = ReadCurrent();
                ObserveResumeCommand(current);
                if (!SameExecution(expected, current) || !IsExecutionPaused(expected) || !IsExecutionPaused(current)
                    || expected.control.LastCommandId != current.control.LastCommandId || ResumePending(current)) return;
                _resumeSuiteId = current.suite.suiteRunId;
                _resumeOperationId = current.suite.operationId;
                _resumeCommandId = "flow-runner/resume/" + Guid.NewGuid().ToString("N");
                // Do not report resumed from a queued reply; only the committed snapshot clears this receipt.
                SubmitControl(_resumeSuiteId, _resumeOperationId, _resumeCommandId, "Resume");
            }
            catch (Exception error) { SuiteUiFailure(error); }
            Refresh(EditorApplication.timeSinceStartup);
        }

        internal void CancelExecution(FlowExecutionService.CurrentSnapshot expected)
        {
            try
            {
                var current = ReadCurrent();
                if (!SameExecution(expected, current) || !CanCancelExecution(current)) return;
                SubmitCancel(current.suite?.suiteRunId ?? current.run.runId, current.suite?.operationId ?? current.run.operationId);
            }
            catch (Exception error) { SuiteUiFailure(error); }
            Refresh(EditorApplication.timeSinceStartup);
        }

        private void DrawExecutionControls(FlowExecutionService.CurrentSnapshot snapshot)
        {
            if (IsExecutionPaused(snapshot)) EditorGUILayout.HelpBox(ExecutionPauseDetails(snapshot), MessageType.Warning);
            if (ResumePending(snapshot)) EditorGUILayout.HelpBox("已提交继续请求，正在等待执行器确认；可刷新状态或取消并清理。", MessageType.Info);
            EditorGUILayout.BeginHorizontal();
            using (new EditorGUI.DisabledScope(!IsExecutionPaused(snapshot) || ResumePending(snapshot)))
            {
                if (GUILayout.Button(new GUIContent("继续执行", "解除当前 Flow 暂停，保留失败结果和原任务时限。不会重试失败步骤。")))
                    ResumeExecution(snapshot);
                Observe("继续执行", GUI.enabled.ToString());
            }
            using (new EditorGUI.DisabledScope(!CanCancelExecution(snapshot)))
            {
                if (GUILayout.Button(new GUIContent("取消并清理", "请求取消当前运行；执行器结束当前步骤并进入 Finally，不受失败暂停阻挡。")))
                    CancelExecution(snapshot);
                Observe("取消并清理", GUI.enabled.ToString());
            }
            EditorGUILayout.EndHorizontal();
        }
    }
}
