using System.Linq;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowManagementWindow
    {
        private Vector2 _responsibilityScroll;

        private static int DiagnosticFaultCount(FlowExecutionService.CurrentSnapshot snapshot) =>
            KnownSnapshot(snapshot) ? snapshot.responsibility?.faults?.Length ?? 0 : 0;

        private static string DiagnosticCenterLabel(FlowExecutionService.CurrentSnapshot snapshot)
        {
            int faults = DiagnosticFaultCount(snapshot);
            return faults > 0 ? "诊断中心（" + faults + "）" : "诊断中心";
        }

        private void ToggleDiagnosticCenter()
        {
            if (ShowingResponsibility) ShowDetailPane();
            else ShowRightPane(RightPaneMode.Responsibility);
            Repaint();
        }

        internal static bool IsIdleExecutorFault(FlowExecutionService.CurrentSnapshot current) =>
            CanHardReset(current) && !current.busy && !current.requestPending
            && (current.responsibility?.executionBlocked == true
                || !string.IsNullOrEmpty(current.error) && current.error != "STEP_SERVICE_INITIALIZING");

        private static string ResetGuidance(FlowExecutionService.CurrentSnapshot current) => CanHardReset(current)
            ? "如需重置，请使用左上角“" + (IsIdleExecutorFault(current) ? "重置执行器" : "停止") + "”并确认。"
            : "";

        private void ShowHardResetMenu(Rect anchor, FlowExecutionService.CurrentSnapshot current, bool resetOnly)
        {
            var menu = new GenericMenu();
            AddHardResetMenuItem(menu, current, resetOnly);
            ShowToolbarMenu(menu, anchor);
        }

        private void AddHardResetMenuItem(GenericMenu menu, FlowExecutionService.CurrentSnapshot current, bool resetOnly)
        {
            // Freeze eligibility and the expected run identity before the menu is shown.
            if (!CanHardReset(current))
            {
                menu.AddDisabledItem(new GUIContent("确认重置全部 Flow（当前没有可重置的 Flow）"));
                return;
            }
            menu.AddDisabledItem(new GUIContent(resetOnly ? "重置本项目 Flow，保留已结束批次的报告"
                : "本项目全部 Flow 将停止，不执行 Finally 或 Cleanup"));
            string key = RunSessionKey(current);
            var eligible = FlowExecutionService.CaptureResetEligibility();
            menu.AddItem(new GUIContent("确认重置全部 Flow"), false, () => {
                if (this == null || !eligible()) return;
                try
                {
                    var fresh = ReadCurrent();
                    if (CanHardReset(fresh) && RunSessionKey(fresh) == key) HardResetFlows();
                }
                catch (System.Exception error) { FlowExecutionService.ReportFlowPresentationFailure("FlowRunner", "核对待重置的执行器", error); }
            });
        }

        private void DrawResponsibility(FlowExecutionService.CurrentSnapshot current)
        {
            using var scroll = new EditorGUILayout.ScrollViewScope(_responsibilityScroll);
            _responsibilityScroll = scroll.scrollPosition;
            var snapshot = current?.responsibility;
            if (snapshot == null) { EditorGUILayout.HelpBox("诊断中心暂不可用。", MessageType.Info); return; }
            foreach (var owner in new[] { snapshot.batch, snapshot.suite, snapshot.@case, snapshot.executor }.Where(item => item != null))
                EditorGUILayout.SelectableLabel(owner.scope + " ownerId=" + owner.ownerId + " status=" + owner.status
                    + " terminal=" + owner.terminal + " deadlineUtcMs=" + owner.deadlineUtcMs,
                    EditorStyles.wordWrappedMiniLabel, GUILayout.Height(32));
            foreach (var fault in snapshot.faults)
                EditorGUILayout.SelectableLabel("归属=" + fault.ownerScope + " ownerId=" + fault.ownerId + " code=" + fault.code
                    + " blocksExecutor=" + fault.blocksExecutor + "\n" + fault.message,
                    EditorStyles.wordWrappedMiniLabel, GUILayout.Height(40));
            if (GUILayout.Button("复制完整诊断 JSON")) EditorGUIUtility.systemCopyBuffer = JsonUtility.ToJson(snapshot, true);
        }
    }
}
