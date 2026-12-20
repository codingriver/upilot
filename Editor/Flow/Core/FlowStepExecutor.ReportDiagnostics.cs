using System;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;

namespace CodingRiver.UPilot.Flow.Core
{
    public sealed partial class FlowStepExecutor
    {
        // 只投影原执行器的失败事实；不参与期限、写入许可或结果接纳。
        private static string ReportFailureHeading(Exception error)
        {
            bool timeout = error?.GetBaseException() is TimeoutException;
            return "[UPilot][FlowReport][" + (timeout ? "Timeout" : "Exception") + "] "
                + (timeout ? "报告提交超时" : "报告生成/存储异常")
                + "；当前提交未验证完成，请保留已验证的业务与产物结果。";
        }

        private static string ReportNumber(long value) => value.ToString(CultureInfo.InvariantCulture);
        private static string ReportElapsed(long started) => started <= 0 ? "unknown"
            : ((System.Diagnostics.Stopwatch.GetTimestamp() - started) * 1000d / System.Diagnostics.Stopwatch.Frequency)
                .ToString("0.###", CultureInfo.InvariantCulture);

        private string V2ReportStorageFailureMessage(SuiteStorageWork work, Exception error, string original)
        {
            if (!V2IsReportStoragePhase(work.phase) && work.phase != "ReportBudget"
                && work.phase != "SuiteFinalizationIntent") return original;
            return WithReportDiagnostics(error, original, () => DescribeV2ReportStorageFailure(work, error, original));
        }

        // 附加诊断自身失败也不能替代原报告异常，或阻断原来的终态与清理路径。
        private static string WithReportDiagnostics(Exception error, string original, Func<string> describe)
        {
            try { return describe(); }
            catch (Exception diagnosticError)
            {
                return ReportFailureHeading(error) + "\nreportDiagnostics=unavailable\n" + original
                    + "\n附加诊断生成失败：" + diagnosticError;
            }
        }

        private string DescribeV2ReportStorageFailure(SuiteStorageWork work, Exception error, string original)
        {
            var transaction = work.v2;
            var parent = _acceptedV2?.suite.suiteRunId == transaction.Fence?.suiteRunId ? _acceptedV2 : null;
            // CaseArchive 的候选图已经移除 child；仍从相同 Suite 的已接纳前驱取身份。
            bool suite = work.phase.StartsWith("Suite", StringComparison.Ordinal);
            var child = suite ? null : parent?.activeChild;
            var run = child?.header;
            long now = _clock();
            string directory = suite ? parent?.suite.reportDirectory : run?.reportDirectory;
            string summaryBytes = run?.reportCommitJson == null ? "unknown"
                : ReportNumber(Encoding.UTF8.GetByteCount(run.reportCommitJson));
            string attachmentBytes = run?.registeredArtifacts == null ? "unknown"
                : ReportNumber(run.registeredArtifacts.GroupBy(item => item.path, StringComparer.OrdinalIgnoreCase)
                    .Sum(group => group.First().bytes));
            string scheduling = transaction.NativeTask == null ? "notDispatched"
                : transaction.NativeTask.IsCompleted ? "workerCompleted"
                : !transaction.Prepared.Task.IsCompleted ? "processingOrPreparing"
                : !transaction.PermitIssued ? "awaitingPermit" : "permittedWorkerPending";
            var message = new StringBuilder(ReportFailureHeading(error));
            message.Append("\nscope=").Append(suite ? "Suite" : "Case")
                .Append(" operationId=").Append(transaction.Fence?.operationId)
                .Append(" suiteRunId=").Append(transaction.Fence?.suiteRunId)
                .Append(" caseRunId=").Append(run?.runId ?? "")
                .Append(" caseId=").Append(child?.control.caseId ?? "")
                .Append(" storagePhase=").Append(work.phase)
                .Append("\nreportDirectory=").Append(directory ?? "unknown")
                .Append(" reportTimeoutMs=").Append(ReportNumber(suite ? _v2Plan.SuiteReportTimeoutMs : V2ReportIoMs))
                .Append(" deadlineUtcMs=").Append(ReportNumber(transaction.Deadline))
                .Append(" observedAtUtcMs=").Append(ReportNumber(now))
                .Append(" overdueMs=").Append(ReportNumber(Math.Max(0, now - transaction.Deadline)))
                .Append(" transactionElapsedMs=").Append(ReportElapsed(transaction.PerformanceStarted))
                .Append(" reportElapsedMs=unknown")
                .Append("\nworkerState=").Append(scheduling)
                .Append(" permitIssued=").Append(transaction.PermitIssued)
                .Append(" summaryUtf8Bytes=").Append(summaryBytes)
                .Append(" registeredAttachmentBytes=").Append(attachmentBytes)
                .Append(" journalCandidateBytes=").Append(ReportNumber(transaction.PerformanceBytes))
                .Append(" businessOutcome=").Append(run?.status ?? parent?.suite.status ?? "unknown")
                .Append(" lastVerifiedReportOutcome=").Append(run?.reportOutcome ?? parent?.suite.reportOutcome ?? "unknown")
                .Append("\nrecordedStorageTimings:");
            for (int i = 0; i < (transaction.PerformanceTicks?.Length ?? 0); i++)
            {
                long ticks = Interlocked.Read(ref transaction.PerformanceTicks[i]);
                message.Append(' ').Append(V2StoragePerformanceNames[i]).Append("Ms=")
                    .Append(ticks <= 0 ? "unrecorded" : (ticks * 1000d / System.Diagnostics.Stopwatch.Frequency)
                        .ToString("0.###", CultureInfo.InvariantCulture));
            }
            message.Append("\nunmeasuredStages=reportSubstages,reportElapsed")
                .Append(FlowExecutionJournal.IsJournal(parent?.storageFormatVersion ?? 0) ? ",workerTransform,permitWait" : "")
                .Append("；未计量不等于零耗时，ReportCommit 不能直接归因为磁盘写入慢。")
                .Append("\n").Append(original);
            return message.ToString();
        }

        private void ReportSourceBatchStorageFailure(Exception error, string original)
        {
            var batch = _sourceBatch;
            string message = WithReportDiagnostics(error, original, () => ReportFailureHeading(error)
                + "\nscope=Batch operationId=" + batch.operationId + " batchId=" + batch.batchId
                + " storagePhase=SourceBatchReport reportPath=" + batch.reportPath
                + "\nreportTimeoutMs=" + ReportNumber(batch.reportTimeoutMs > 0 ? batch.reportTimeoutMs : 5000)
                + " deadlineUtcMs=" + ReportNumber(batch.reportDeadlineUtcMs)
                + " observedAtUtcMs=" + ReportNumber(_clock())
                + " reportElapsedMs=" + ReportElapsed(_sourceBatchReportStartedTimestamp)
                + " summaryUtf8Bytes=" + (batch.reportJson == null ? "unknown" : ReportNumber(Encoding.UTF8.GetByteCount(batch.reportJson)))
                + " unmeasuredStages=reportSubstages\n" + original);
            _host.ReportFailure("Flow", message, error, batch.batchId, true);
        }
    }
}
