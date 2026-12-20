using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    // Small receipt from an actual terminal owner. Catalog entries and batch-item statuses never create Case receipts.
    [Serializable] internal sealed class FlowRunnerResultRow
    {
        internal string title, source, status, detail;
        internal long started, finished;
        internal bool expected, sourceOnly;
        internal bool Failed => FlowManagementWindow.IsFailedResult(status);
        internal string Outcome => status == "NotRun" ? "未执行" : FlowManagementWindow.RunNodeStatus(status, expected);
        internal string Elapsed => started > 0 && finished >= started
            ? ((finished - started) / 1000d).ToString("0.###", CultureInfo.InvariantCulture) + " s" : "—";

        internal static FlowRunnerResultRow FromCase(FlowStepSuiteCaseResult row, string source = null)
        {
            if (row == null || !HasOutcome(row.status)) return null;
            string title = FlowManagementWindow.DisplayTitle(row.displayName, row.caseId);
            if (!string.IsNullOrEmpty(row.rowId) && title != row.rowId) title = string.IsNullOrEmpty(title) ? row.rowId : title + " · " + row.rowId;
            return new FlowRunnerResultRow { title = title ?? "未命名测试项", source = source, status = row.status,
                expected = row.expectedFailureMatched, started = row.startedAtUtcMs, finished = row.finishedAtUtcMs,
                detail = Reason(row.detail, row.errorCode) };
        }
        internal static FlowRunnerResultRow FromRun(FlowStepRun run) => !HasOutcome(run.status) ? null : new FlowRunnerResultRow {
            title = run.runId, status = run.status, started = run.startedAtUtcMs, finished = run.finishedAtUtcMs,
            detail = Reason(run.error?.message, run.error?.code) };
        // The table/cache needs a short explanation, not a second copy of a diagnostic stack or console log.
        internal static string Reason(string detail, string code)
        {
            string text = FlowManagementWindow.DisplayTitle(detail, code);
            return text?.Length > 512 ? text.Substring(0, 511) + "…" : text;
        }
        internal static bool HasOutcome(string status) => status == "NotRun" || FlowManagementWindow.RunNodeFinished(status);
    }

    internal sealed class FlowRunnerResultOverview
    {
        internal readonly string Key, Title, Summary;
        internal readonly FlowSourceBatchCheckpoint Batch;
        internal readonly long Started, Finished;
        internal readonly FlowRunnerResultRow[] Rows, Failures;

        private FlowRunnerResultOverview(FlowRunListSession session, string title, List<FlowRunnerResultRow> rows)
        {
            Batch = session.batch;
            Key = session.key; Title = title;
            Started = session.batch?.startedAtUtcMs ?? session.startedAtUtcMs;
            Finished = session.batch?.finishedAtUtcMs ?? session.finishedAtUtcMs;
            Rows = rows.ToArray(); Failures = Rows.Where(r => r.Failed).ToArray();
            if (Started <= 0) Started = Rows.Where(row => row.started > 0).Select(row => row.started).DefaultIfEmpty(0).Min();
            if (Finished <= 0) Finished = Rows.Where(row => row.finished > 0).Select(row => row.finished).DefaultIfEmpty(0).Max();
            var cases = Rows.Where(r => !r.sourceOnly).ToArray();
            int passed = cases.Count(r => r.status == "Succeeded" || r.status == "SucceededWithWarnings"), failed = cases.Count(r => r.Failed);
            int skipped = cases.Count(r => r.status == "Skipped" || r.status == "NotRun"), canceled = cases.Count(r => r.status == "Canceled");
            Summary = "已记录测试项 " + cases.Length + "  ·  通过 " + passed + "  ·  失败 " + failed
                + (skipped > 0 ? "  ·  未执行/跳过 " + skipped : "") + (canceled > 0 ? "  ·  取消 " + canceled : "")
                + (rows.Count > cases.Length ? "  ·  来源说明 " + (rows.Count - cases.Length) : "");
            if (session.batch?.items?.Any(item => item.status == "Aborted") == true)
                Summary = FlowManagementWindow.SourceBatchSummary(session.batch) + "\n" + Summary;
        }

        // Called once per completed submission on a worker, never from an IMGUI paint or by scanning historical directories.
        internal static FlowRunnerResultOverview Build(FlowRunListSession session, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (session?.terminal != true || session.cleared) return null;
            var output = new List<FlowRunnerResultRow>(); var batch = session.batch;
            var nodes = session.nodes.Where(n => !n.group).ToArray();
            var records = session.records.ToLookup(r => (r.suite.operationId, r.suite.suiteRunId, r.Result.caseInstanceId, r.Result.runId));
            FlowRunnerResultRow Observed(FlowRunListNode node) => node.result ?? FlowRunnerResultRow.FromCase(
                records[(node.operationId, node.suiteRunId, node.caseInstanceId, node.runId)].FirstOrDefault()?.Result, node.sourcePath);
            string title;
            if (batch == null)
            {
                title = FlowManagementWindow.DisplayTitle(session.resultTitle, session.nodes.FirstOrDefault(n => n.group)?.title ?? nodes.FirstOrDefault()?.title ?? "独立运行");
                foreach (var node in nodes)
                {
                    token.ThrowIfCancellationRequested();
                    // Pre-receipt caches for standalone runs also took their nodes directly from the Suite, never a source aggregate.
                    var row = Observed(node) ?? (!FlowRunnerResultRow.HasOutcome(node.status) ? null : new FlowRunnerResultRow {
                        title = node.title, status = node.status, expected = node.expectedFailureMatched, source = node.sourcePath });
                    if (row != null) output.Add(row);
                }
            }
            else
            {
                if (!batch.terminal || session.key != batch.serviceLifecycleId + ":" + batch.operationId + ":batch:" + batch.batchId) return null;
                var items = batch.items ?? Array.Empty<FlowSourceBatchItem>();
                var names = items.Select(i => FlowManagementWindow.DisplayTitle(i.display?.title, i.reportTitle)).Distinct().Take(2).ToArray();
                title = names.Length == 1 && !string.IsNullOrEmpty(names[0]) ? names[0] : "批次 " + batch.batchId;
                var byItem = nodes.ToLookup(n => n.itemId);
                foreach (var item in items)
                {
                    token.ThrowIfCancellationRequested();
                    string operation = batch.operationId + "/" + item.id;
                    var local = byItem[item.id].Where(n => !string.IsNullOrEmpty(item.suiteRunId) && n.suiteRunId == item.suiteRunId && n.operationId == operation).ToArray();
                    if (local.Length > 0 && local.All(n => n.result != null)) { output.AddRange(local.Select(n => n.result)); continue; }
                    // A window can miss entire child Suites. Use this source's own sealed record, not each Case's last run.
                    int firstRow = output.Count;
                    if (item.summary != null && !string.IsNullOrEmpty(item.suiteRunId))
                    {
                        try
                        {
                            var suite = ReadSuite(session.projectRoot, item, operation, token);
                            string source = FlowManagementWindow.DisplayTitle(item.display?.sourcePath, item.displayName ?? item.id);
                            foreach (var raw in suite.caseRuns)
                                if (FlowRunnerResultRow.FromCase(raw, source) is { } row) output.Add(row);
                            if (output.Count > firstRow && output.Count - firstRow == suite.caseRuns.Length) continue;
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                        catch (Exception error) { FlowExecutionService.ReportFlowPresentationFailure("FlowRunner.Results", "读取本次来源结果：" + operation, error); }
                    }
                    if (output.Count == firstRow) output.AddRange(local.Select(Observed).Where(r => r != null));
                    if (FlowRunnerResultRow.HasOutcome(item.status) || !string.IsNullOrEmpty(item.errorCode) || !string.IsNullOrEmpty(item.detail))
                        output.Add(new FlowRunnerResultRow { sourceOnly = true, title = "来源：" + FlowManagementWindow.DisplayTitle(item.displayName, item.id),
                            source = item.display?.sourcePath, status = FlowRunnerResultRow.HasOutcome(item.status) ? FlowManagementWindow.SourceBatchItemDisplayOutcome(item) : "未知",
                            detail = (string.IsNullOrEmpty(item.suiteRunId) ? "未启动套件，无逐项结果" : "逐项明细不完整")
                                + (string.IsNullOrEmpty(item.detail) && string.IsNullOrEmpty(item.errorCode) ? "" : "：" + (FlowManagementWindow.SourceCompileReason(batch, item) ?? FlowRunnerResultRow.Reason(item.detail, item.errorCode))) });
                }
            }
            token.ThrowIfCancellationRequested();
            return output.Count == 0 ? null : new FlowRunnerResultOverview(session, title, output);
        }

        internal static FlowStepSuiteRun ReadSuite(string project, FlowSourceBatchItem item, string operation, CancellationToken token)
        {
            var reference = item.summary;
            if (reference.kind != "suiteSummary" || reference.bytes <= 0 || reference.bytes > 64L * 1024 * 1024 || string.IsNullOrEmpty(reference.sha256))
                throw new InvalidDataException("缺少本次套件的报告引用。");
            string json;
            if (reference.referenceVersion == 1 && reference.recordType == "suiteResult" && reference.suiteRunId == item.suiteRunId
                && Path.IsPathRooted(reference.path) && UPilotOutputRetention.IsInside(reference.path, project))
                json = FlowExecutionService.ReadFlowReportRecordValue(reference, token.ThrowIfCancellationRequested);
            else if (reference.referenceVersion == 0)
            {
                string path = Path.GetFullPath(Path.Combine(project, FlowManagementWindow.DisplayTitle(reference.path, reference.projectRelativePath)));
                if (!UPilotOutputRetention.IsInside(path, project)) throw new InvalidDataException("来源报告不在本项目内。");
                UPilotOutputRetention.RequireSafePath(path);
                if (new FileInfo(path).Length != reference.bytes) throw new InvalidDataException("来源报告长度与原记录不匹配。");
                json = FlowResultEvidence.ReadText(reference, project);
            }
            else throw new InvalidDataException("来源报告引用与本次套件不匹配。");
            token.ThrowIfCancellationRequested();
            var suite = JsonUtility.FromJson<FlowStepSuiteRun>(json);
            if (suite?.terminal != true || reference.referenceVersion == 1 && suite.reportOutcome != "Written" || suite.operationId != operation || suite.suiteRunId != item.suiteRunId || suite.caseRuns == null)
                throw new InvalidDataException("来源报告未结束或不属于本次运行。");
            return suite;
        }
    }
}
