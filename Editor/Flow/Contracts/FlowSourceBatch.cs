using System;
using System.Threading;
using System.Threading.Tasks;

namespace CodingRiver.UPilot.Flow
{
    public enum FlowPreparationTiming { BeforeRun = 0, BeforeCase = 1 }

    // Frozen authoring provenance only; never a scheduler or an execution receipt.
    [Serializable] public sealed class FlowSourceRunDisplay
    {
        public string sourcePath, groupId, title;
        public bool suite;
        public FlowSourceRunEntry[] entries = Array.Empty<FlowSourceRunEntry>();
    }
    [Serializable] public sealed class FlowSourceRunEntry
    {
        public string caseId, selectionId, title;
        [System.Runtime.Serialization.OptionalField] public string shortTitle;

        // Older batches stored a Case fallback in shortTitle, so it cannot establish an authored item subtitle.
        [System.Runtime.Serialization.OptionalField] public string selectionSubtitle;
    }

    public sealed class FlowSourceSelectionChangedException : InvalidOperationException, IFlowStepFailure
    {
        public const string ErrorCode = "FLOW_SOURCE_SELECTION_CHANGED";
        public string Code => ErrorCode;
        public FlowSourceSelectionChangedException(string sourcePath, string detail, Exception inner = null)
            : base(ErrorCode + ": " + detail + (string.IsNullOrEmpty(sourcePath) ? "" : "\n来源：" + sourcePath)
                + "\n请重新扫描用例，再重新勾选测试项。", inner) { }
    }

    // A source unit is one case, or an indivisible shared-fixture / legacy C# source group.
    // Payloads are host data, never delegates or another execution owner.
    [Serializable] public sealed class FlowSourceBatchItem
    {
        [System.Runtime.Serialization.OptionalField] public FlowReportArtifact summary;
        [System.Runtime.Serialization.OptionalField] public string reportTitle, reportFile;
        [System.Runtime.Serialization.OptionalField] public string compileDiagnosticRef, compileDiagnosticUnavailableReason;
        public string id, displayName, payloadJson;
        public FlowAcceptedPlanCheckpoint preparedPlan;
        public string status = "Waiting", phase = "等待准备", errorCode, detail, suiteRunId, reportDirectory;
        public long preparationStartedAtUtcMs, preparationDeadlineUtcMs;
        public long preparationUsedMs;
        // Captured from the same owner before advancing to the next source item.
        [System.Runtime.Serialization.OptionalField] public long suiteStartedAtUtcMs, suiteFinishedAtUtcMs;
        [System.Runtime.Serialization.OptionalField] public FlowFailureAttribution[] faults;
        [System.Runtime.Serialization.OptionalField] public FlowSourceRunDisplay display;
        [System.Runtime.Serialization.OptionalField] public string cleanupOutcome, evidenceOutcome, reportOutcome;
    }

    [Serializable] public sealed class FlowSourceBatchCheckpoint
    {
        public int version = 1;
        [System.Runtime.Serialization.OptionalField] public string outputDirectory;
        [System.Runtime.Serialization.OptionalField] public int outputLayoutVersion;
        public string batchId, operationId, serviceLifecycleId, editorIdentity, policyDescription;
        public string status = "Running", errorCode;
        public string reportPath, reportOutcome, reportSha256, reportJson;
        [System.Runtime.Serialization.OptionalField] public FlowReportArtifact reportSummary;
        [System.Runtime.Serialization.OptionalField] public bool exportMarkdown;
        public long reportDeadlineUtcMs;
        public long reportTimeoutMs;
        [System.Runtime.Serialization.OptionalField] public long reportFinalizedAtUtcMs;
        public long startedAtUtcMs, deadlineUtcMs, finishedAtUtcMs, preparationTimeoutMs;
        public bool continueOnFailure, cancelRequested, terminal;
        [System.Runtime.Serialization.OptionalField] public bool omitJUnit;
        [System.Runtime.Serialization.OptionalField] public bool performanceDetails;
        public int cursor;
        public FlowSourceBatchItem[] items;
        [System.Runtime.Serialization.OptionalField] public FlowSourceCompileDiagnostic[] compileDiagnostics;

        // Close source scheduling only. Missing Case results and cleanup receipts cannot be inferred.
        internal void CloseUnfinishedItems(string cause)
        {
            if (!terminal || items == null) return;
            foreach (var item in items)
            {
                switch (item.status)
                {
                    case "Starting":
                    case "Executing":
                        item.status = "Aborted";
                        item.phase = "已中止";
                        item.errorCode = string.IsNullOrEmpty(cause) ? errorCode : cause;
                        item.detail = "批次已终止，此测试项的最终用例结果未核验。";
                        if (string.IsNullOrEmpty(item.cleanupOutcome) || item.cleanupOutcome == "Pending") item.cleanupOutcome = "Unverified";
                        if (string.IsNullOrEmpty(item.evidenceOutcome) || item.evidenceOutcome == "Pending") item.evidenceOutcome = "Unverified";
                        if (string.IsNullOrEmpty(item.reportOutcome) || item.reportOutcome == "Pending") item.reportOutcome = "Unverified";
                        break;
                    case "Waiting":
                    case "Prepared":
                    case "Preparing":
                        item.status = "Skipped";
                        item.phase = "未执行";
                        break;
                }
            }
        }
    }

    [Serializable] public sealed class FlowSourceCompilerError
    {
        public string code, file, message;
        public int line, column;
        public bool messageTruncated;
    }

    [Serializable] public sealed class FlowSourceCompileDiagnostic
    {
        public const string FailureCode = "STEP_EDITOR_COMPILE_FAILED";
        public const string IdentityUnavailable = "compileIdentityUnavailable";
        public const string DetailsUnavailable = "errorDetailsUnavailable";
        public string id, compileOperationId, unityCompileCycleId, unavailableReason;
        public int errorCount;
        public bool hasErrorCount, errorsTruncated;
        public FlowSourceCompilerError[] errors;
    }

    // Optional extension for source starts. Direct Operations and running Steps retain their admission contract.
    public interface IFlowSourceStartAdmissionHost
    {
        string CheckSourceStartAdmission(IFlowExecutor executor, FlowPlan plan, out FlowSourceCompileDiagnostic diagnostic);
    }

    public interface IFlowSourceBatchExecutor
    {
        FlowSourceBatchCheckpoint SourceBatch { get; }
        long SourceBatchPresentationRevision { get; }
        void StartSourceBatch(FlowSourceBatchCheckpoint request);
    }

    /// <summary>Preparation supplies data only. The same Core owner admits and executes every plan.</summary>
    public interface IFlowSourceBatchHost
    {
        string EncodeSourceBatch(FlowSourceBatchCheckpoint value);
        FlowSourceBatchCheckpoint DecodeSourceBatch(string json);
        string CheckSourceBatchPlanAdmission(FlowPlan plan);
        Task<FlowAcceptedPlanCheckpoint> PrepareSourceBatchItemAsync(string payloadJson,
            Action<string> progress, CancellationToken cancellationToken);
    }
}
