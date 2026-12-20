using System;
using System.Globalization;
using System.Linq;
using System.Text;

namespace CodingRiver.UPilot.Flow.Core
{
    /// <summary>Deterministic exports of frozen report data, without invoking project code.</summary>
    public static class FlowReportExport
    {
        public static string Text(FlowReportSummary summary)
        {
            var text = new StringBuilder("UPilot Automation Report\r\n");
            void Field(string key, string value) => text.Append(key).Append(": ").Append(Line(value)).Append("\r\n");
            Field("Run", summary.runId);
            Field("Outcome", summary.outcome);
            Field("Failure code", summary.failureSignature);
            Field("Detail", summary.detail);
            Field("Started UTC ms", Number(summary.startedAtUtcMs));
            Field("Finished UTC ms", Number(summary.finishedAtUtcMs));
            Field("Workflow elapsed seconds", Seconds(summary.startedAtUtcMs, summary.finishedAtUtcMs));
            if (summary.cleanup?.version == 1 && !string.IsNullOrEmpty(summary.cleanup.stepCleanupOutcome))
            {
                Field("Framework resource release", summary.cleanup.frameworkReleaseOutcome);
                Field("Step cleanup", summary.cleanup.stepCleanupOutcome);
                Field("Declared business Finally", summary.cleanup.businessFinallyOutcome);
                Field("Unverified framework resources", string.Join(",", summary.cleanup.unresolvedResources ?? Array.Empty<string>()));
                Field("Restoration evidence", "Finally results describe declared actions; inspect their assertions and artifacts for business restoration.");
            }
            // JsonUtility materializes null objects; only an exact session identifies captured evidence.
            if (string.IsNullOrEmpty(summary.logSummary?.sessionId)) Field("Console", "Not captured; not validated");
            else
            {
                var log = summary.logSummary;
                Field("Console session", log.sessionId);
                Field("Console range", "[" + Number(log.fromSequenceInclusive) + "," + Number(log.toSequenceExclusive) + ")");
                Field("Console policy passed", log.passed ? "true" : "false");
                Field("Console evidence complete", log.evidenceComplete ? "true" : "false");
                Field("Console blocked / allowed / ignored / lost", Number(log.blockedCount) + " / "
                    + Number(log.allowedCount) + " / " + Number(log.ignoredCount) + " / " + Number(log.lostRecordCount));
            }
            if (summary.logSummary?.ruleSummaries?.Length > 0)
            {
                foreach (var rule in summary.logSummary.ruleSummaries)
                    Field("Console rule", "index=" + Number(rule.index) + "; id=" + rule.ruleId
                        + "; action=" + rule.action + "; valid=" + rule.valid
                        + "; maximumCount=" + Number(rule.maximumCount)
                        + "; budget=" + (!rule.valid ? "invalid" : string.Equals(rule.action?.Trim(), "deny", StringComparison.OrdinalIgnoreCase)
                            ? "not applicable" : rule.budgetApplicable ? "limited" : "unlimited")
                        + "; effectiveMatchCount=" + Number(rule.effectiveMatchCount)
                        + "; allowed=" + Number(rule.allowedCount) + "; blocked=" + Number(rule.blockedCount)
                        + "; overBudget=" + Number(rule.overBudgetCount)
                        + "; firstSequence=" + Number(rule.firstSequence) + "; lastSequence=" + Number(rule.lastSequence)
                        + "; textTruncated=" + rule.textTruncated);
                Field("Omitted console rule summaries", Number(summary.logSummary.omittedRuleSummaryCount));
            }
            if (summary.gizmos?.policyVersion > 0)
            {
                Field("Gizmos initialization completed", summary.gizmos.initializationCompleted ? "true" : "false");
                Field("Gizmos final close verified", summary.gizmos.finalCloseVerified ? "true" : "false");
                foreach (var item in summary.gizmos.observations)
                    Field("Gizmos", item.phase + " | " + item.view + " | " + item.windowId + " | desired=" + item.desired
                        + " | actual=" + (item.actualKnown ? item.actual.ToString() : "unknown") + " | " + item.status
                        + " | " + item.code + " | " + item.message);
            }
            text.Append("\r\nSteps / Cases\r\n");
            foreach (var item in summary.cases ?? Array.Empty<FlowReportCase>())
                text.Append(Line(item.id)).Append(" | ").Append(Line(item.stepId)).Append(" | ")
                    .Append(Line(item.phaseId)).Append(" | ").Append(Line(item.outcome)).Append(" | ")
                    .Append(Seconds(item.startedAtUtcMs, item.finishedAtUtcMs)).Append(" s | ")
                    .Append(Line(item.errorCode)).Append(" | ").Append(Line(item.detail)).Append("\r\n");
            if (summary.performance?.version > 0 && !string.IsNullOrEmpty(summary.performance.segmentId))
            {
                Field("Performance boundary", summary.performance.boundary);
                Field("Performance semantics", summary.performance.semantics);
                Field("Performance dropped samples", Number(summary.performance.droppedSamples));
                foreach (var sample in summary.performance.samples)
                    Field("Performance", sample.dimension + "/" + sample.name + " | instance=" + sample.instanceId
                        + " | count=" + sample.count + " | totalMs=" + sample.totalMs.ToString("0.###", CultureInfo.InvariantCulture)
                        + " | maxMs=" + sample.maxMs.ToString("0.###", CultureInfo.InvariantCulture));
            }
            text.Append("\r\nEvidence attachments\r\n");
            foreach (var item in summary.artifacts ?? Array.Empty<FlowReportArtifactReference>())
                text.Append(Line(item.instanceId)).Append(" | ").Append(Line(item.kind)).Append(" | ")
                    .Append(Line(item.path)).Append(" | ").Append(item.external ? "external" : Number(item.bytes))
                    .Append(" | ").Append(Line(item.sha256)).Append(" | ").Append(Line(item.diagnostic)).Append("\r\n");
            text.Append("\r\nBusiness assertions and metrics remain in project attachments. ")
                .Append("Step success is not proof of Operation-owned Capture shutdown.\r\n");
            if (summary.logSummary?.blockingGroups?.Length > 0)
            {
                text.AppendLine();
                text.AppendLine("Blocking console groups");
                foreach (var group in summary.logSummary.blockingGroups)
                {
                    var sample = group.representative;
                    Field("Group", $"count={group.count}; sequence=[{group.firstSequence},{group.lastSequence}]; " +
                        $"phase={sample.phaseId}; instance={sample.instanceId}; rule={sample.ruleId}; fingerprint={sample.fingerprint}");
                    Field("Sample", sample.message);
                }
                Field("Omitted blocking groups", Number(summary.logSummary.omittedBlockingGroupCount));
            }
            return text.ToString();
        }

        public static string Timing(FlowReportSummary summary)
        {
            var text = new StringBuilder("instanceId,stepId,phase,stage,outcome,startedAtUtcMs,cleanupStartedAtUtcMs,finishedAtUtcMs,executionElapsedSec,cleanupElapsedSec,totalElapsedSec,errorCode\r\n");
            foreach (var item in summary.cases ?? Array.Empty<FlowReportCase>())
            {
                long executionEnd = item.cleanupStartedAtUtcMs > 0 ? item.cleanupStartedAtUtcMs : item.finishedAtUtcMs;
                var values = new[]
                {
                    item.id, item.stepId, item.phaseId, item.stage, item.outcome,
                    Timestamp(item.startedAtUtcMs), Timestamp(item.cleanupStartedAtUtcMs), Timestamp(item.finishedAtUtcMs),
                    Seconds(item.startedAtUtcMs, executionEnd), Seconds(item.cleanupStartedAtUtcMs, item.finishedAtUtcMs),
                    Seconds(item.startedAtUtcMs, item.finishedAtUtcMs), item.errorCode
                };
                text.Append(string.Join(",", values.Select(Csv))).Append("\r\n");
            }
            return text.ToString();
        }

        /// <summary>独立明细 CSV；不会改变原 Step timing.csv 的列或计时语义。</summary>
        public static string PerformanceTiming(FlowPerformanceSnapshot snapshot)
        {
            var text = new StringBuilder("segmentId,boundary,dimension,name,runId,instanceId,count,totalMs,maxMs,bytes\r\n");
            foreach (var item in snapshot?.samples ?? Array.Empty<FlowPerformanceSample>())
                text.Append(string.Join(",", new[] { snapshot.segmentId, snapshot.boundary, item.dimension, item.name,
                    item.runId, item.instanceId, Number(item.count), item.totalMs.ToString("0.###", CultureInfo.InvariantCulture),
                    item.maxMs.ToString("0.###", CultureInfo.InvariantCulture), Number(item.bytes) }.Select(Csv))).Append("\r\n");
            return text.ToString();
        }
        public static string TimingDiagnostics(FlowReportSummary summary)
        {
            var text = new StringBuilder(PerformanceTable(summary?.performance));
            foreach (var step in summary?.cases ?? Array.Empty<FlowReportCase>()) {
                if(step.stepId!="upilot.tracer_uninstall" || !step.outputsCommitted || string.IsNullOrEmpty(step.outputsJson)) continue;
                var values=FlowEvidenceJson.Parse(step.outputsJson);
                string Field(string key) => System.Net.WebUtility.HtmlEncode(FlowEvidenceJson.Property(values,key)?.Value ?? "unknown");
                text.AppendLine($"\nTracer（仅计数，未采集耗时）：hitCount={Field("hitCount")}, coverage={Field("coverage")}, released={Field("released")}。");
            }
            return text.ToString();
        }
        // The owner stores aggregates only; its sample counts are not round IDs or a recoverable percentile distribution.
        public static string PerformanceTable(FlowPerformanceSnapshot snapshot)
        {
            if (snapshot?.samples == null || snapshot.samples.Length == 0) return "";
            var b = new StringBuilder("\n### Flow 执行耗时（仅聚合样本；无轮次、P95 不可还原）\n\n");
            b.Append("Dropped: ").AppendLine(Number(snapshot.droppedSamples));
            b.AppendLine("| 维度 / 点位 | 单位 | 总体均值 | 总 N | 总体 P95 | 最大值 |\n| --- | --- | --- | --- | --- | --- |");
            foreach (var g in snapshot.samples.GroupBy(x=>(x.dimension,x.name))) {
                long count = g.Sum(x=>x.count);
                string F(double x) => x.ToString("0.00####",CultureInfo.InvariantCulture);
                string key = System.Net.WebUtility.HtmlEncode(g.Key.dimension+" / "+g.Key.name).Replace("|","&#124;").Replace("\n"," ").Replace("\r"," ");
                b.AppendLine($"| {key} | ms/观测切片 | {(count>0?F(g.Sum(x=>x.totalMs)/count):"—")} | {count} | — | {(count>0?F(g.Max(x=>x.maxMs)):"—")} |");
            }
            return b.ToString();
        }
        private static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);
        private static string Timestamp(long value) => value > 0 ? Number(value) : "";
        private static string Seconds(long start, long finish) => start > 0 && finish >= start
            ? ((finish - start) / 1000d).ToString("0.000", CultureInfo.InvariantCulture) : "";
        private static string Line(string value) => (value ?? "").Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t");
        private static string Csv(string value)
        {
            value ??= "";
            string trimmed = value.TrimStart();
            if (trimmed.Length > 0 && "=+-@".IndexOf(trimmed[0]) >= 0
                || value.StartsWith("\t", StringComparison.Ordinal) || value.StartsWith("\r", StringComparison.Ordinal))
                value = "'" + value;
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }
    }
}
