using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowManagementWindow
    {
        private FlowRunnerResultOverview _results, _guiResults;
        private bool _resultFailuresOnly;
        private Vector2 _resultScroll;
        private (string key, long finished, int nodes, int records, string report) _resultEvidence;
        private CancellationTokenSource _resultRead;
        private Task _resultLoad = Task.CompletedTask;
        internal Func<FlowRunListSession, CancellationToken, Task<FlowRunnerResultOverview>> ReadResultOverview =
            (session, token) => Task.Run(() => FlowRunnerResultOverview.Build(session, token), token);

        internal static bool IsFailedResult(string status) => ResultIcon(status) == ProgressIcon.Failed;
        // Only a known idle executor may use its current or restored last session. Neither history nor a child can win over a live owner.
        internal static bool IsResultSession(FlowExecutionService.CurrentSnapshot snapshot, FlowRunListSession session, string cleared)
        {
            if ((!KnownSnapshot(snapshot) && !HasConfirmedTerminalBatch(snapshot)) || snapshot.busy || snapshot.requestPending || snapshot.sourceBatch?.terminal == false
                || snapshot.suite?.terminal == false || snapshot.run?.terminal == false || session?.terminal != true || session.cleared
                || string.IsNullOrEmpty(session.key) || session.key == cleared) return false;
            string current = RunSessionKey(snapshot);
            return current == session.key || current == null && snapshot.sourceBatch == null && snapshot.suite == null && snapshot.run == null;
        }
        internal bool CanViewResults(FlowExecutionService.CurrentSnapshot snapshot) => !_catalogRunPreparing && _results != null
            && _results.Key == _runSession?.key && IsResultSession(snapshot, _runSession, _clearedRunSessionKey);
        private void ResetResultOverview()
        {
            var read = _resultRead; _resultRead = null; read?.Cancel();
            _resultEvidence = default; _results = null; _resultLoad = Task.CompletedTask;
            _resultFailuresOnly = false; _resultScroll = Vector2.zero;
            if (ShowingResults) ShowDetailPane();
        }
        internal Task RefreshResultOverviewAsync(FlowExecutionService.CurrentSnapshot snapshot)
        {
            if (_catalogRunPreparing || !IsResultSession(snapshot, _runSession, _clearedRunSessionKey))
            {
                bool followNewRun = ShowingResults && HasPriorityExecution(snapshot);
                ResetResultOverview();
                if (followNewRun) InspectCurrentExecution();
                return Task.CompletedTask;
            }
            var session = _runSession;
            var evidence = (session.key, session.finishedAtUtcMs, session.nodes.Length, session.records.Length, session.batch?.reportOutcome);
            if (evidence == _resultEvidence) return _resultLoad;
            ResetResultOverview(); _resultEvidence = evidence;
            _resultRead = new CancellationTokenSource();
            return _resultLoad = LoadResultOverviewAsync(session, _resultRead);
        }
        private async Task LoadResultOverviewAsync(FlowRunListSession session, CancellationTokenSource read)
        {
            try
            {
                var result = await ReadResultOverview(session, read.Token);
                if (this != null && _resultRead == read && result?.Key == session.key) _results = result;
            }
            catch (OperationCanceledException) when (read.IsCancellationRequested) { }
            catch (Exception error) { FlowExecutionService.ReportFlowPresentationFailure("FlowRunner.Results", "读取本次运行结果：" + session.key, error); }
            finally
            {
                if (_resultRead == read) { _resultRead = null; if (this != null) Repaint(); }
                read.Dispose();
            }
        }
        internal bool CanOpenBatchOverview(FlowExecutionService.CurrentSnapshot snapshot) =>
            CanViewResults(snapshot) || _guiBatchTiming.batch != null;

        private void OpenBatchOverview()
        {
            // Recheck the existing owner before switching the right pane; a live batch uses the same surface as a sealed result.
            Refresh(EditorApplication.timeSinceStartup);
            if (CanViewResults(Latest))
            {
                _runViewGeneration++;
                ShowRightPane(RightPaneMode.Results);
            }
            else if (_guiBatchTiming.batch != null) ShowRightPane(RightPaneMode.Batch);
            else return;
            Repaint();
        }

        private void OpenResultOverview() => OpenBatchOverview();

        private void DrawResultOverview(FlowRunnerResultOverview result)
        {
            var batch = result.Batch;
            var summaryParts = new List<string>();
            var detailParts = new List<string>();
            string summary;
            if (batch != null)
            {
                var progress = FlowProgressProjection.Batch(batch);
                summaryParts.Add("批次" + OutcomeText(batch.status));
                summaryParts.Add(progress.finished + "/" + progress.total);
                summaryParts.Add("成功 " + progress.succeeded);
                summaryParts.Add("失败 " + progress.failed);
                if (progress.skipped > 0) summaryParts.Add("跳过 " + progress.skipped);
                if (progress.canceled > 0) summaryParts.Add("取消 " + progress.canceled);
                string verification = BatchVerificationOverview(batch);
                if (!string.IsNullOrEmpty(verification)) summaryParts.Add(verification);
                int cases = result.Rows.Count(row => !row.sourceOnly);
                if (cases > 0) summaryParts.Add("测试项 " + cases);
                summary = string.Join(" · ", summaryParts);

                detailParts.Add(SourceBatchSummary(batch));
                string verificationDetail = SourceBatchVerificationSummary(batch);
                if (!string.IsNullOrEmpty(verificationDetail)) detailParts.Add(verificationDetail);
                if (!string.IsNullOrEmpty(batch.errorCode)) detailParts.Add(batch.errorCode);
                if (batch.reportOutcome == "Unverified") detailParts.Add("批次报告写入未确认；各已执行用例的报告仍可分别查看。");
                detailParts.Add(result.Summary);
            }
            else
            {
                summary = result.Summary;
                detailParts.Add(result.Summary);
            }
            using (new EditorGUILayout.HorizontalScope())
            {
                var summaryContent = new GUIContent(summary, string.Join("\n", detailParts));
                GUILayout.Label(summaryContent, EditorStyles.miniLabel, GUILayout.MinWidth(0), GUILayout.ExpandWidth(true));
                Rect summaryRect = GUILayoutUtility.GetLastRect();
                bool filter = GUILayout.Toggle(_resultFailuresOnly, new GUIContent("仅失败", "只看失败、超时和中止；来源说明不计入测试项。"), EditorStyles.miniButton, GUILayout.ExpandWidth(false));
                if (filter != _resultFailuresOnly) { _resultFailuresOnly = filter; _resultScroll = Vector2.zero; }
                ObserveAt("结果摘要", summary, summaryRect);
                ObserveAt("结果汇总", result.Summary, summaryRect);
                ObserveAt("结果仅失败", filter.ToString(), GUILayoutUtility.GetLastRect());
            }

            string elapsed = result.Started > 0 && result.Finished >= result.Started
                ? FlowCurrentStepView.FormatElapsed((result.Finished - result.Started) / 1000) : "—";
            string timeLine = "耗时 " + elapsed + " · 开始 " + TimestampText(result.Started);
            if (result.Finished > 0) timeLine += " · 结束 " + TimestampText(result.Finished);
            var timeContent = new GUIContent(timeLine,
                "开始：" + TimestampText(result.Started) + "\n结束："
                + (result.Finished > 0 ? TimestampText(result.Finished) : "未结束") + "\n耗时：" + elapsed);
            GUILayout.Label(timeContent, EditorStyles.miniLabel);
            Observe("结果时间", timeLine);

            if (batch != null && !string.IsNullOrEmpty(batch.errorCode))
                EditorGUILayout.HelpBox(batch.errorCode, MessageType.Warning);
            if (batch != null && batch.reportOutcome == "Unverified")
                EditorGUILayout.HelpBox("批次报告写入未确认；各已执行用例的报告仍可分别查看。", MessageType.Error);
            DrawSourceCompileDiagnostics(result.Batch);
            var rows = _resultFailuresOnly ? result.Failures : result.Rows;
            const float height = 23f;
            var header = EditorGUILayout.GetControlRect(false, height);
            var body = GUILayoutUtility.GetRect(0, 10000, 0, 10000, GUILayout.ExpandWidth(true), GUILayout.ExpandHeight(true));
            float width = Mathf.Max(0, body.width - 16);
            void Cells(Rect rect, string title, string outcome, string time, string reason, string origin, GUIStyle style)
            {
                float name = width * .34f, state = Mathf.Min(120f, width * .24f), elapsed = Mathf.Min(70f, width * .15f);
                void Cell(float x, float column, string text, string tip) => GUI.Label(new Rect(rect.x + x + 2, rect.y, Mathf.Max(0, column - 4), rect.height),
                    new GUIContent(text, tip), style);
                Cell(0, name, title, string.IsNullOrEmpty(origin) ? title : title + "\n来源：" + origin);
                Cell(name, state, outcome, outcome); Cell(name + state, elapsed, time, time);
                int line = reason?.IndexOfAny(LineBreaks) ?? -1;
                Cell(name + state + elapsed, width - name - state - elapsed, line < 0 ? reason : reason.Substring(0, line), reason);
            }
            Cells(header, "测试项", "结果", "耗时", "原因摘要", null, EditorStyles.miniBoldLabel);
            if (rows.Length == 0) { GUI.Label(body, "本次运行没有失败的测试项。", EditorStyles.centeredGreyMiniLabel); return; }
            _resultScroll = GUI.BeginScrollView(body, _resultScroll, new Rect(0, 0, width, rows.Length * height));
            int from = Mathf.Max(0, Mathf.FloorToInt(_resultScroll.y / height)), to = Mathf.Min(rows.Length, Mathf.CeilToInt((_resultScroll.y + body.height) / height));
            for (int i = from; i < to; i++)
            {
                var row = rows[i]; var rect = new Rect(0, i * height, width, height);
                Cells(rect, row.title, row.Outcome, row.Elapsed, string.IsNullOrEmpty(row.detail) ? "—" : row.detail, row.source, EditorStyles.label);
                ObserveAt("测试项结果", row.title + " · " + row.Outcome, rect);
            }
            GUI.EndScrollView();
        }
        private static readonly char[] LineBreaks = { '\r', '\n' };
    }
}
