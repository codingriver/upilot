using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowManagementWindow
    {
        private Vector2 _batchDetailsScroll;
        private string _batchDetailsScrollKey;
        private long _batchPreparationStartedAtUtcMs;
        private BatchTimingView _guiBatchTiming;
        private GUIStyle _batchBarTextStyle, _batchBarTextShadowStyle;

        internal readonly struct BatchTimingView
        {
            internal readonly FlowSourceBatchCheckpoint batch;
            internal readonly FlowRunTiming timing;
            internal readonly bool current, preparing;

            internal BatchTimingView(FlowSourceBatchCheckpoint batch, FlowRunTiming timing, bool current, bool preparing = false)
            { this.batch = batch; this.timing = timing; this.current = current; this.preparing = preparing; }

            internal bool ShowInFooter => batch != null || preparing;
            internal string FooterText => (batch != null && !BatchTimingActive(batch) ? "耗时 " : "批次 ") + timing.Text;
            internal string Stage => preparing ? "准备中" : batch?.reportOutcome == "Pending" ? "报告收尾中"
                : batch?.terminal == true ? "" : batch?.cancelRequested == true ? "取消并清理中" : "进行中";
        }

        internal void ToggleBatchDetails()
        {
            if (BatchDetailsOpen) { CloseBatchDetails(); Repaint(); return; }
            if (_guiBatchTiming.batch == null) return;
            ShowRightPane(RightPaneMode.Batch);
            Repaint();
        }

        internal static bool BatchTimingActive(FlowSourceBatchCheckpoint batch) => batch != null
            && (!batch.terminal || batch.reportOutcome == "Pending");

        internal static FlowRunTiming BatchTiming(FlowSourceBatchCheckpoint batch, long observation, bool current)
        {
            if (batch == null) return default;
            if (!BatchTimingActive(batch))
            {
                long end = batch.reportFinalizedAtUtcMs;
                return end < batch.finishedAtUtcMs ? default : FlowRunTiming.FromTimes(batch.startedAtUtcMs, end);
            }
            var timing = FlowRunTiming.FromTimes(batch.startedAtUtcMs, 0, observation);
            return current ? timing : timing.Freeze();
        }

        internal static BatchTimingView ProjectBatchTiming(FlowExecutionService.CurrentSnapshot snapshot, FlowRunListSession retained,
            long preparationStartedAtUtcMs, string cleared)
        {
            bool known = KnownSnapshot(snapshot);
            string key = RunSessionKey(snapshot);
            var batch = snapshot?.sourceBatch;
            bool matching = batch != null && key != null && key != cleared && key == BatchSessionKey(batch);
            if (matching && BatchTimingActive(batch) && known)
                return new BatchTimingView(batch, BatchTiming(batch, snapshot.observedAtUtcMs, true), true);
            if (preparationStartedAtUtcMs > 0 && (snapshot?.busy != true || snapshot.requestPending))
            {
                long observed = System.Math.Max(preparationStartedAtUtcMs, snapshot?.observedAtUtcMs ?? 0);
                return new BatchTimingView(null, FlowRunTiming.FromTimes(preparationStartedAtUtcMs, 0, observed), true, preparing: true);
            }
            if (matching && !BatchTimingActive(batch) && !snapshot.requestPending)
                return new BatchTimingView(batch, BatchTiming(batch, 0, true), true);
            if (retained?.batch != null && !retained.cleared && retained.key != cleared
                && (!known || key == null && !snapshot.busy))
                return new BatchTimingView(retained.batch, BatchTiming(retained.batch, retained.observedAtUtcMs, false), false);
            return default;
        }

        internal static string SourceBatchItemDisplayOutcome(FlowSourceBatchItem item)
        {
            string status = item?.status ?? "";
            if (!FlowProgressProjection.IsTerminal(status) || status == "Succeeded" || status == "SucceededWithWarnings"
                || status == "Skipped") return status;
            var faults = item.faults?.Where(fault => fault != null && (fault.ownerScope == "Case" || fault.ownerScope == "Suite")
                && !string.IsNullOrEmpty(fault.code) && fault.code != "STEP_CANCELED").ToArray();
            if (faults?.Any(fault => fault.code.EndsWith("_TIMEOUT", System.StringComparison.Ordinal)) == true) return "TimedOut";
            return status == "Canceled" && faults?.Length > 0 ? "Failed" : status;
        }

        internal static string SourceBatchSummary(FlowSourceBatchCheckpoint batch, bool retained = false)
        {
            var progress = FlowProgressProjection.Batch(batch);
            var outcomes = batch.items.Select(SourceBatchItemDisplayOutcome).ToArray();
            int timedOut = outcomes.Count(status => status == "TimedOut");
            int failed = outcomes.Count(status => status == "Failed" || status == "Aborted");
            int aborted = outcomes.Count(status => status == "Aborted");
            int canceled = outcomes.Count(status => status == "Canceled");
            string result = retained && BatchTimingActive(batch) ? "状态待确认" : batch.reportOutcome == "Pending" ? "报告收尾中"
                : batch.terminal ? "已结束：" + OutcomeText(batch.status) : "进行中";
            if (batch.status == "Canceled" && (timedOut > 0 || failed > 0)) result += timedOut > 0 ? "（含超时）" : "（含失败）";
            return "本次批次 · " + result + " · 执行项已结束 " + progress.finished + "/" + progress.total
                + " · 成功 " + progress.succeeded + " · 失败 " + failed + (aborted > 0 ? "（含中止 " + aborted + "）" : "")
                + (timedOut > 0 ? " · 超时 " + timedOut : "")
                + " · 跳过 " + progress.skipped + (canceled > 0 ? " · 取消 " + canceled : "")
                + (batch.terminal || batch.cursor >= batch.items.Length ? "" : " · " + batch.items[batch.cursor].phase);
        }

        private static string VerificationText(string outcome) => outcome switch {
            "Verified" => "已核验", "Written" => "已写入", "NotRequired" => "无需",
            "Unverified" => "未核验", "Failed" => "失败", "Pending" => "待确认", _ => "未知"
        };

        internal static string SourceBatchVerificationSummary(FlowSourceBatchCheckpoint batch)
        {
            var executed = batch.items.Where(item => !string.IsNullOrEmpty(item.suiteRunId)).ToArray();
            if (executed.Length == 0) return "";
            string Summary(string label, System.Func<FlowSourceBatchItem, string> outcome, string success = "已核验")
            {
                var values = executed.Select(item => VerificationText(outcome(item))).ToArray();
                int unverified = values.Count(value => value == "未核验" || value == "失败");
                int pending = values.Count(value => value == "待确认"), unknown = values.Count(value => value == "未知");
                string detail = string.Join(" / ", new[] {
                    unverified > 0 ? "未核验 " + unverified : null,
                    pending > 0 ? "待确认 " + pending : null, unknown > 0 ? "未知 " + unknown : null
                }.Where(value => value != null));
                return label + (detail.Length == 0 ? success : detail);
            }
            return Summary("清理", item => item.cleanupOutcome) + " · " + Summary("证据", item => item.evidenceOutcome)
                + " · " + Summary("子报告", item => item.reportOutcome, "已写入");
        }

        internal static bool TryBatchCurrentItem(FlowSourceBatchCheckpoint batch, out int ordinal, out FlowSourceBatchItem item)
        {
            ordinal = 0; item = null;
            if (batch == null || batch.terminal || batch.items == null
                || batch.cursor < 0 || batch.cursor >= batch.items.Length) return false;
            var candidate = batch.items[batch.cursor];
            if (candidate == null || FlowProgressProjection.IsTerminal(candidate.status)) return false;
            ordinal = batch.cursor + 1; item = candidate;
            return true;
        }

        internal static string BatchProgressBarText(FlowSourceBatchCheckpoint batch, FlowProgressCounts progress, bool includePrefix)
        {
            if (TryBatchCurrentItem(batch, out int ordinal, out _))
                return (includePrefix ? "测试项 " : "") + ordinal + "/" + progress.total;
            return (includePrefix ? "完成 " : "") + progress.finished + "/" + progress.total;
        }

        internal static string BatchStageText(BatchTimingView view)
        {
            if (view.preparing) return "准备中";
            var batch = view.batch;
            if (batch == null) return "";
            if (batch.reportOutcome == "Pending") return "报告收尾中";
            if (batch.terminal) return "已结束";
            if (!view.current) return "状态待确认";
            return batch.cancelRequested ? "取消并清理中" : "进行中";
        }

        internal static string BatchOverviewText(BatchTimingView view)
        {
            if (view.preparing) return "批次准备中";
            var batch = view.batch;
            if (batch == null) return "";
            string elapsed = view.timing.state == FlowRunTimingState.Unknown ? "—" : view.timing.Text;
            if (view.timing.state == FlowRunTimingState.Frozen) elapsed += "*";
            string text = "批次 " + elapsed + " · " + BatchStageText(view);
            string verification = BatchVerificationOverview(batch);
            return verification.Length == 0 ? text : text + " · " + verification;
        }

        internal static string BatchOverviewTooltip(BatchTimingView view)
        {
            if (view.preparing) return "正在准备批次；尚无逐项回执。";
            var batch = view.batch;
            if (batch == null) return "";
            string hint = SourceBatchSummary(batch, retained: !view.current);
            if (TryBatchCurrentItem(batch, out int ordinal, out var current))
                hint += "\n当前测试项 " + ordinal + "/" + batch.items.Length + "：" + current.displayName;
            string verification = SourceBatchVerificationSummary(batch);
            if (!string.IsNullOrEmpty(verification)) hint += "\n" + verification;
            hint += "\n" + view.timing.Label("总耗时");
            return hint + "\n通过顶部“" + (view.batch?.terminal == true ? "结果" : "详情") + "”查看。";
        }

        private static string BatchVerificationOverview(FlowSourceBatchCheckpoint batch)
        {
            var executed = batch.items?.Where(item => !string.IsNullOrEmpty(item.suiteRunId)).ToArray()
                ?? Array.Empty<FlowSourceBatchItem>();
            if (executed.Length == 0) return "";
            int unresolved = 0, pending = 0;
            foreach (var item in executed)
            {
                var values = new[] {
                    VerificationText(item.cleanupOutcome), VerificationText(item.evidenceOutcome), VerificationText(item.reportOutcome)
                };
                if (values.Any(value => value == "未核验" || value == "失败")) unresolved++;
                else if (values.Any(value => value == "待确认" || value == "未知")) pending++;
            }
            if (unresolved > 0) return "回执：未核验 " + unresolved + (pending > 0 ? " · 待确认 " + pending : "");
            return pending > 0 ? "回执 " + pending + " 项待确认" : "回执已核验";
        }

        private static Color BatchProgressColor(BatchTimingView view)
        {
            var batch = view.batch;
            if (view.preparing || batch == null) return new Color32(128, 128, 128, 255);
            var progress = FlowProgressProjection.Batch(batch);
            if (progress.failed > 0 || batch.status == "Failed" || batch.status == "TimedOut" || batch.status == "Aborted")
                return new Color32(122, 44, 44, 255);
            if (batch.reportOutcome == "Unverified" || batch.reportOutcome == "Failed"
                || batch.status == "Canceled" || batch.cancelRequested || batch.reportOutcome == "Pending")
                return new Color32(128, 91, 32, 255);
            // Match the standard Unity progress bar color rather than tinting terminal success green.
            return new Color32(32, 70, 124, 255);
        }

        private void DrawBatchToolbar(Rect rect, BatchTimingView view)
        {
            if (!view.ShowInFooter || rect.width < 140) return;
            var batch = view.batch;
            FlowProgressCounts progress = batch == null ? default(FlowProgressCounts) : FlowProgressProjection.Batch(batch);
            const string preparingText = "批次准备中";
            string countText = view.preparing ? "" : "成功 " + progress.succeeded + " · 失败 " + progress.failed
                + " · 跳过 " + progress.skipped
                + (progress.canceled > 0 ? " · 取消 " + progress.canceled : "");
            string tooltip = BatchOverviewTooltip(view);
            var labelStyle = EditorStyles.miniBoldLabel;
            var countStyle = EditorStyles.miniLabel;
            bool showCounts = true;
            float labelWidth = view.preparing
                ? Mathf.Min(labelStyle.CalcSize(new GUIContent(preparingText)).x + 4, Mathf.Max(0, rect.width - 50))
                : 0f;
            float barWidth = batch == null ? 0 : Mathf.Clamp(rect.width * .38f, 80f, 220f);
            // Fill the toolbar height, leaving only the top/bottom background lines.
            float barHeight = Mathf.Max(8f, rect.height - 2f);
            const float gap = 8f;
            var groups = new List<(ProgressIcon Icon, int Count, string Key, string Tooltip)>();
            if (batch != null)
            {
                groups.Add((ProgressIcon.Passed, progress.succeeded, "批次成功",
                    "成功 " + progress.succeeded + "\n本次批次已成功完成的执行项。"));
                groups.Add((ProgressIcon.Failed, progress.failed, "批次失败",
                    "失败 " + progress.failed + "\n失败、超时或中止的执行项。"));
                groups.Add((ProgressIcon.Skipped, progress.skipped, "批次跳过",
                    "跳过 " + progress.skipped + "\n未执行或跳过的执行项。"));
                if (progress.canceled > 0)
                    groups.Add((ProgressIcon.Canceled, progress.canceled, "批次取消",
                        "取消 " + progress.canceled + "\n已取消的执行项。"));
            }
            float GroupWidth(int count, bool withCount)
            {
                if (!withCount) return 12f + 4f;
                float textWidth = countStyle.CalcSize(new GUIContent(count.ToString())).x + 1f;
                return 12f + 1f + textWidth + 4f;
            }
            float StatusWidth(bool withCounts) => groups.Sum(group => GroupWidth(group.Count, withCounts));
            float fixedWidth = labelWidth + (batch == null ? 0 : barWidth + gap) + 8f;
            float statusLimit = rect.width - 4 - fixedWidth;
            float statusWidth = StatusWidth(true);
            if (statusWidth > statusLimit)
            {
                // Compact mode: keep every state icon and move the counts into their tooltips.
                showCounts = false;
                fixedWidth = labelWidth + (batch == null ? 0 : barWidth + gap) + 8f;
                statusLimit = rect.width - 4 - fixedWidth;
                statusWidth = StatusWidth(false);
            }
            if (statusWidth > statusLimit && barWidth > 80f)
            {
                barWidth = Mathf.Max(80f, barWidth - (statusWidth - statusLimit));
                fixedWidth = labelWidth + barWidth + gap + 8f;
                statusLimit = rect.width - 4 - fixedWidth;
            }
            if (statusWidth > statusLimit && !showCounts && barWidth > 56f)
            {
                barWidth = Mathf.Max(56f, barWidth - (statusWidth - statusLimit));
                fixedWidth = labelWidth + barWidth + gap + 8f;
                statusLimit = rect.width - 4 - fixedWidth;
            }
            float desired = fixedWidth + statusWidth;
            float start = Mathf.Max(rect.x + 2, rect.xMax - desired - 2);
            var contentRect = new Rect(start, rect.y, Mathf.Min(desired, rect.width - 4), rect.height);
            if (Event.current.type == EventType.Repaint && contentRect.x > rect.x + 8)
                EditorGUI.DrawRect(new Rect(contentRect.x - 8, rect.y + 4, 1, rect.height - 8), EditorGUIUtility.isProSkin
                    ? new Color32(35, 35, 35, 255) : new Color32(153, 153, 153, 255));
            float x = start + 2;
            Rect labelRect = default;
            if (view.preparing)
            {
                labelRect = new Rect(x, rect.y, labelWidth, rect.height);
                GUI.Label(labelRect, new GUIContent(preparingText, tooltip), labelStyle);
                x = labelRect.xMax;
                ObserveAt("批次进度", preparingText, labelRect);
            }
            if (batch != null)
            {
                float fraction = progress.total > 0 ? (float)progress.finished / progress.total : 0;
                var barRect = new Rect(x, rect.center.y - barHeight * .5f, barWidth, barHeight);
                if (Event.current.type == EventType.Repaint)
                {
                    // Keep the heavy frame inside the toolbar height.
                    const float border = 2f;
                    var inner = new Rect(barRect.x + border, barRect.y + border,
                        Mathf.Max(0, barRect.width - border * 2), Mathf.Max(0, barRect.height - border * 2));
                    EditorGUI.DrawRect(barRect, EditorGUIUtility.isProSkin
                        ? new Color32(118, 118, 118, 255) : new Color32(96, 96, 96, 255));
                    EditorGUI.DrawRect(inner, EditorGUIUtility.isProSkin
                        ? new Color32(42, 42, 42, 255) : new Color32(174, 174, 174, 255));
                    if (fraction > 0)
                        EditorGUI.DrawRect(new Rect(inner.x, inner.y, inner.width * Mathf.Clamp01(fraction), inner.height),
                            BatchProgressColor(view));
                }
                bool hasCurrent = TryBatchCurrentItem(batch, out int currentOrdinal, out var currentItem);
                string barText = BatchProgressBarText(batch, progress, barWidth >= 72f);
                string barTooltip = hasCurrent
                    ? "当前测试项 " + currentOrdinal + "/" + progress.total + "：" + currentItem.displayName
                        + (string.IsNullOrEmpty(currentItem.phase) ? "" : "\n阶段：" + currentItem.phase)
                        + "\n批次已完成 " + progress.finished + "/" + progress.total
                    : "测试进度：已完成 " + progress.finished + "/" + progress.total
                        + (batch.terminal ? " · 已结束" : " · 等待下一项");
                DrawBatchBarText(barRect, barText, barTooltip);
                ObserveAt("批次当前项", hasCurrent
                    ? currentOrdinal + "/" + progress.total + " · " + currentItem.displayName : "", barRect);
                ObserveAt("批次进度文本", barText, barRect);
                ObserveAt("批次进度条", progress.finished + "/" + progress.total, barRect);
                ObserveAt("批次进度", progress.finished + "/" + progress.total, barRect);
                x = barRect.xMax + gap;
            }
            float statusStart = x;
            foreach (var group in groups)
            {
                var iconRect = new Rect(x, rect.center.y - 6, 12, 12);
                DrawProgressCircle(iconRect, group.Icon, 0, group.Tooltip);
                if (showCounts)
                {
                    float groupTextWidth = countStyle.CalcSize(new GUIContent(group.Count.ToString())).x + 1;
                    var countRect = new Rect(iconRect.xMax + 1, rect.y, groupTextWidth, rect.height);
                    GUI.Label(countRect, new GUIContent(group.Count.ToString(), group.Tooltip), countStyle);
                    x = countRect.xMax + 4;
                }
                else x = iconRect.xMax + 4;
                ObserveAt(group.Key, group.Count.ToString(), iconRect);
            }
            var statusRect = new Rect(statusStart, rect.y, Mathf.Max(0, x - statusStart - 4), rect.height);
            ObserveAt("批次计数", countText, statusRect);
            ObserveAt("批次阶段", BatchStageText(view), contentRect);
            ObserveAt("批次状态区", batch == null ? "不可用" : "只读", contentRect);
        }

        private void DrawBatchBarText(Rect bar, string text, string tooltip)
        {
            _batchBarTextStyle ??= new GUIStyle(EditorStyles.miniBoldLabel) {
                alignment = TextAnchor.MiddleCenter, clipping = TextClipping.Clip,
                normal = { textColor = Color.white }
            };
            _batchBarTextShadowStyle ??= new GUIStyle(_batchBarTextStyle) {
                normal = { textColor = new Color(0f, 0f, 0f, .75f) }
            };
            var content = new GUIContent(text, tooltip);
            FitLabel(content, _batchBarTextStyle, Mathf.Max(0, bar.width - 4));
            GUI.Label(new Rect(bar.x, bar.y + 1, bar.width, bar.height), content, _batchBarTextShadowStyle);
            GUI.Label(bar, content, _batchBarTextStyle);
        }

        private void DrawBatchStatus(Rect rect, BatchTimingView view)
        {
            string text = BatchOverviewText(view);
            if (text.Length == 0) return;
            var content = new GUIContent(text, BatchOverviewTooltip(view));
            FitLabel(content, EditorStyles.miniLabel, Mathf.Max(0, rect.width - 4));
            GUI.Label(rect, content, EditorStyles.miniLabel);
            ObserveAt("底栏批次概览", text, rect);
        }

        private void DrawBatchDetails(BatchTimingView view)
        {
            var batch = view.batch;
            if (batch == null) return;
            string scrollKey = batch.batchId ?? "";
            if (scrollKey != _batchDetailsScrollKey)
            {
                _batchDetailsScrollKey = scrollKey;
                _batchDetailsScroll = Vector2.zero;
            }
            Observe("批次详情区", "展开");
            using var scroll = new EditorGUILayout.ScrollViewScope(_batchDetailsScroll, false, true);
            _batchDetailsScroll = scroll.scrollPosition;
            var items = batch.items ?? Array.Empty<FlowSourceBatchItem>();
            var progress = FlowProgressProjection.Batch(batch);
            string summary = SourceBatchSummary(batch, retained: !view.current);
            EditorGUILayout.LabelField(summary, EditorStyles.wordWrappedMiniLabel);
            Observe("批次汇总", summary);
            string totalElapsed = view.timing.Label("总耗时");
            if (view.current && BatchStageText(view).Length > 0) totalElapsed += " · " + BatchStageText(view);
            EditorGUILayout.LabelField(totalElapsed, EditorStyles.miniLabel);
            Observe("批次总耗时", totalElapsed);
            string verification = SourceBatchVerificationSummary(batch);
            if (verification.Length > 0) EditorGUILayout.LabelField(verification, EditorStyles.wordWrappedMiniLabel);
            Observe("批次核验汇总", verification);
            if (batch.terminal && progress.finished < items.Length)
                EditorGUILayout.HelpBox("批次已停止调度，仍有 " + (items.Length - progress.finished)
                    + " 项结果未确认；请查看“诊断中心”中的 Executor 故障。", MessageType.Warning);
            DrawSourceCompileDiagnostics(batch);
            if (!string.IsNullOrEmpty(batch.errorCode)) EditorGUILayout.HelpBox(batch.errorCode, MessageType.Warning);
            if (batch.reportOutcome == "Unverified")
                EditorGUILayout.HelpBox("批次报告写入未确认；各已执行用例的报告仍可分别查看。", MessageType.Error);
            if (view.current && batch.reportOutcome == "Pending")
                EditorGUILayout.LabelField("正在完成批次报告，按原报告期限收尾。", EditorStyles.wordWrappedMiniLabel);
            if (view.current && !batch.terminal && batch.cursor < items.Length)
            {
                var current = items[batch.cursor];
                long now = _gui?.observedAtUtcMs ?? 0;
                long elapsed = current.preparationUsedMs + (current.status == "Preparing"
                    ? System.Math.Max(0, now - current.preparationStartedAtUtcMs) : 0);
                long remaining = current.status == "Preparing"
                    ? System.Math.Max(0, current.preparationDeadlineUtcMs - now)
                    : System.Math.Max(0, System.Math.Min(batch.preparationTimeoutMs - elapsed, batch.deadlineUtcMs - now));
                if (current.status == "Waiting" || current.status == "Preparing" || current.status == "Prepared")
                    EditorGUILayout.LabelField($"内容准备：已耗时 {elapsed / 1000d:0.###} 秒 / 总预算 "
                        + $"{batch.preparationTimeoutMs / 1000d:0.###} 秒 / 剩余 {remaining / 1000d:0.###} 秒；来源：本批次冻结设置。",
                        EditorStyles.wordWrappedMiniLabel);
            }
            EditorGUILayout.LabelField(batch.policyDescription, EditorStyles.wordWrappedMiniLabel);
            foreach (var item in items)
            {
                EditorGUILayout.BeginHorizontal();
                string outcome = SourceBatchItemDisplayOutcome(item);
                EditorGUILayout.LabelField(item.phase + (outcome == item.status ? "" : " · " + OutcomeText(outcome))
                    + " · " + item.displayName, EditorStyles.wordWrappedMiniLabel);
                if (item.reportOutcome == "Written" && item.summary?.recordType == "suiteResult"
                    && GUILayout.Button("导出 Suite…", GUILayout.Width(90))) FlowReportExportWindow.Open(item.summary);
                if (!string.IsNullOrEmpty(item.reportDirectory) && GUILayout.Button("报告", GUILayout.Width(45)))
                    EditorUtility.RevealInFinder(item.reportDirectory);
                EditorGUILayout.EndHorizontal();
                if (!string.IsNullOrEmpty(item.suiteRunId))
                    EditorGUILayout.LabelField("清理" + VerificationText(item.cleanupOutcome) + " · 证据"
                        + VerificationText(item.evidenceOutcome) + " · 子报告" + VerificationText(item.reportOutcome),
                        EditorStyles.wordWrappedMiniLabel);
                if (!string.IsNullOrEmpty(item.detail))
                    EditorGUILayout.HelpBox(SourceCompileReason(batch, item) ?? item.detail, MessageType.Error);
            }
        }
    }
}
