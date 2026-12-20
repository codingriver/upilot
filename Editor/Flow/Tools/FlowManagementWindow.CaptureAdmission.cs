using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowManagementWindow
    {
        internal sealed class RunnerAdmissionRefused : Exception { internal RunnerAdmissionRefused(string reason) : base(reason) { } }

        private static Task RunnerCaptureAdmissionAsync(FlowSourceBatchCheckpoint batch, CancellationToken token) =>
            RunnerCaptureAdmissionAsync(batch, token, (text, current) => FlowCaptureConflictWindow.Open(text, current).Decision);

        internal static async Task RunnerCaptureAdmissionAsync(FlowSourceBatchCheckpoint batch, CancellationToken token, Func<string, Func<bool>, Task<bool>> confirm)
        {
            var eligible = FlowExecutionService.CaptureResetEligibility();
            string project = UPilotProjectConfig.ProjectRoot;
            bool Current() => !token.IsCancellationRequested && eligible() && project == UPilotProjectConfig.ProjectRoot
                && FlowExecutionService.ClockNow < batch.deadlineUtcMs - batch.reportTimeoutMs;
            void Check()
            {
                token.ThrowIfCancellationRequested(); FlowExecutionService.RequireResetEligibility(eligible);
                if (project != UPilotProjectConfig.ProjectRoot || FlowExecutionService.ClockNow >= batch.deadlineUtcMs - batch.reportTimeoutMs)
                    throw new RunnerAdmissionRefused("启动请求已过期或项目已改变；未提交新批次。");
            }
            var selection = await FlowExecutionService.FindRunnerCaptureConflictAsync(batch, UPilotConsoleCaptureService.ObserveRunnerCapture, token);
            Check();
            await AdmitCaptureAsync(selection, UPilotConsoleCaptureService.ObserveRunnerCapture,
                m => confirm(DescribeCapture(m, selection, FlowExecutionService.GetCurrentSnapshot()), Current),
                async m => {
                    // Compare and stop inside the native service too. No GUI approval crosses sessions.
                    var stop = await UPilotConsoleCaptureService.AwaitFlowStop(UPilotConsoleCaptureService.StopFromRunner(project, m.sessionId, batch.operationId, Label(selection)));
                    Check();
                    if (stop?.ok != true || stop.session?.sessionId != m.sessionId || !stop.session.ManuallyPreempted
                        || stop.session.stopOperationId != batch.operationId || stop.session.active)
                        throw new InvalidOperationException("FLOW_CAPTURE_PREEMPT_STOP_UNVERIFIED: " + stop?.error);
                    var verified = await UPilotConsoleCaptureApi.VerifyStoppedAsync(m.sessionId, token, stop.session);
                    if (!verified.stopped || !verified.artifactsVerified || verified.sha256 != stop.session.sha256)
                        throw new InvalidOperationException("FLOW_CAPTURE_PREEMPT_ARTIFACTS_UNVERIFIED: " + verified.errorCode + " " + verified.errorMessage);
                    FlowUnityNativeResources.ForgetVerifiedRunnerStop(stop.session);
                    FlowJournal.Record(batch.operationId, "capture.manuallyStopped", "已保留采集：" + m.sessionId, source: "Runner");
                }, Check, () => {
                    var snapshot = FlowExecutionService.GetRunnerAdmissionSnapshot(batch.operationId);
                    string reason = RunSelectionBlockedReason(snapshot, false, false, 1);
                    return reason.Length == 0 ? "" : reason + " 原任务：" + (snapshot.run?.runId ?? snapshot.sourceBatch?.batchId ?? snapshot.suite?.suiteRunId ?? "未知");
                });
        }

        internal static async Task AdmitCaptureAsync(string selection, Func<ConsoleCaptureManifest> observe,
            Func<ConsoleCaptureManifest, Task<bool>> confirm, Func<ConsoleCaptureManifest, Task> stopVerified,
            Action check, Func<string> blocked)
        {
            bool stopped = false;
            while (selection != null)
            {
                check(); var shown = observe();
                if (shown == null) break;
                if (!shown.active || string.IsNullOrWhiteSpace(shown.sessionId))
                    throw new RunnerAdmissionRefused("无法核实活动采集身份，请检查 Console Capture 状态；未停止采集，未运行。");
                bool approved = await confirm(shown); check();
                if (!approved) throw new RunnerAdmissionRefused("已保留当前采集，未提交新批次。");
                var live = observe();
                if (live == null) break;
                if (shown.sessionId != live.sessionId || shown.startedAtUtcMs != live.startedAtUtcMs) continue;
                try { await stopVerified(shown); stopped = true; }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { throw new InvalidOperationException("未启动新批次。请检查采集 " + shown.sessionId + " 的状态和已有文件，不要重复强停：" + ex.Message, ex); }
            }
            check(); string reason = blocked();
            if (!string.IsNullOrEmpty(reason)) throw new RunnerAdmissionRefused((stopped ? "已停止采集并保留文件；" : "") + reason + " 未提交新批次。");
        }

        private static string Label(string value) => string.IsNullOrWhiteSpace(value) ? "未知" :
            value.Substring(0, Math.Min(value.Length, 256)).Replace('\r', ' ').Replace('\n', ' ');

        internal static string DescribeCapture(ConsoleCaptureManifest m, string selection, FlowExecutionService.CurrentSnapshot state)
        {
            var run = state?.run;
            bool liveFlow = run?.terminal == false && run.runId == m.ownerId && run.captureSessionId == m.sessionId;
            var row = liveFlow ? state.suite?.caseRuns?.FirstOrDefault(item => item.runId == run.runId) : null;
            string owner = liveFlow || m.captureSource == "Flow" ? "Flow" : Label(m.captureSource);
            return "本次用例需要独占 Console Capture：" + Label(selection) + "\n\n来源：" + owner + "　所有者 ID：" + Label(m.ownerId)
                + (liveFlow ? "\n正在运行的 Flow：" + Label(state.suite?.suiteRunId) + " / Case：" + Label(row?.caseId) + " / " + Label(run.stage) : "")
                + "\n会话：" + m.sessionId + "\n标题：" + Label(m.title) + "\n开始时间："
                + (m.startedAtUtcMs > 0 && m.startedAtUtcMs <= 253402300799999L ? DateTimeOffset.FromUnixTimeMilliseconds(m.startedAtUtcMs).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz") : "未知")
                + "　记录：" + m.totalCount + "\n\n强停只结束此采集，保留已采日志并记录人工终止，不清空 Unity Console。原任务不会被停止，但之后的日志不再采集，其验收证据可能不完整。执行器仍忙时不会启动新批次。";
        }
    }
}
