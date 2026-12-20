using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace CodingRiver.UPilot.Flow.Core
{
    public sealed partial class FlowStepExecutor : IFlowSourceBatchExecutor
    {
        private FlowSourceBatchCheckpoint _sourceBatch;
        private bool _sourceBatchRestored, _sourceBatchStarting;
        public long SourceBatchPresentationRevision { get; private set; }
        private Task<FlowAcceptedPlanCheckpoint> _sourcePreparation;
        private Task<string> _sourceBatchOutput;
        private CancellationTokenSource _sourcePreparationCancel;
        private IFlowSourceBatchHost SourceBatchHost => _host as IFlowSourceBatchHost;
        private string SourceBatchKey => SourceBatchKeyFor(_lifetimeStoreBasePath);
        private string SourceBatchKeyFor(string basis) => "UPilot.Flow.SourceBatch/1:" + Path.GetFullPath(basis)
            + ":" + _host.ServiceLifecycleId + ":" + FlowStorageGeneration;
        private bool SourceBatchActive => _sourceBatch != null && !_sourceBatch.terminal;
        private static bool SourceItemFailed(FlowSourceBatchItem item) => item.status == "Failed" || item.status == "TimedOut" || item.status == "Aborted";
        // UI polling copies only progress. Do not serialize all frozen source/plan bytes on every repaint.
        public FlowSourceBatchCheckpoint SourceBatch => ProjectSourceBatch(_sourceBatch);

        internal static FlowSourceBatchCheckpoint ProjectSourceBatch(FlowSourceBatchCheckpoint batch) => batch == null ? null : new FlowSourceBatchCheckpoint {
            omitJUnit = batch.omitJUnit, performanceDetails = batch.performanceDetails,
            outputDirectory = batch.outputDirectory, outputLayoutVersion = batch.outputLayoutVersion,
            batchId = batch.batchId, operationId = batch.operationId,
            serviceLifecycleId = batch.serviceLifecycleId, editorIdentity = batch.editorIdentity,
            policyDescription = batch.policyDescription, status = batch.status, errorCode = batch.errorCode,
            startedAtUtcMs = batch.startedAtUtcMs, deadlineUtcMs = batch.deadlineUtcMs,
            finishedAtUtcMs = batch.finishedAtUtcMs, preparationTimeoutMs = batch.preparationTimeoutMs,
            continueOnFailure = batch.continueOnFailure, cancelRequested = batch.cancelRequested,
            terminal = batch.terminal, cursor = batch.cursor,
            reportPath = batch.reportPath, reportOutcome = batch.reportOutcome,
            reportSummary = CopyGraph(batch.reportSummary), exportMarkdown = batch.exportMarkdown,
            reportSha256 = batch.reportSha256, reportDeadlineUtcMs = batch.reportDeadlineUtcMs, reportTimeoutMs = batch.reportTimeoutMs,
            reportFinalizedAtUtcMs = batch.reportFinalizedAtUtcMs,
            compileDiagnostics = CopyGraph(batch.compileDiagnostics),
            items = batch.items.Select(item => new FlowSourceBatchItem {
                summary = batch.outputLayoutVersion == 6 && batch.reportOutcome == "Written" && !string.IsNullOrEmpty(item.reportFile) ? FlowRunOutput.PublishedReference(item.summary, item.reportFile) : CopyGraph(item.summary), reportTitle = item.reportTitle, reportFile = item.reportFile, id = item.id, displayName = item.displayName, status = item.status, phase = item.phase,
                errorCode = item.errorCode, detail = item.detail, suiteRunId = item.suiteRunId,
                compileDiagnosticRef = item.compileDiagnosticRef, compileDiagnosticUnavailableReason = item.compileDiagnosticUnavailableReason,
                reportDirectory = item.reportDirectory, preparationStartedAtUtcMs = item.preparationStartedAtUtcMs,
                preparationDeadlineUtcMs = item.preparationDeadlineUtcMs, preparationUsedMs = item.preparationUsedMs, faults = CopyGraph(item.faults),
                display = CopyGraph(item.display), cleanupOutcome = item.cleanupOutcome,
                evidenceOutcome = item.evidenceOutcome, reportOutcome = item.reportOutcome,
                suiteStartedAtUtcMs = item.suiteStartedAtUtcMs, suiteFinishedAtUtcMs = item.suiteFinishedAtUtcMs
            }).ToArray()
        };

        public void StartSourceBatch(FlowSourceBatchCheckpoint request)
        {
            RequireControlEntry(); RequireExecutionEligibility(); RestoreSourceBatch();
            if (_sourceBatchFault) throw new InvalidOperationException("FLOW_SOURCE_BATCH_CHECKPOINT_UNVERIFIED");
            if (Busy || SourceBatchHost == null) throw new InvalidOperationException("STEP_EXECUTOR_BUSY");
            if (request == null || request.items == null || request.items.Length == 0 || request.items.Length > 1024
                || string.IsNullOrWhiteSpace(request.operationId) || request.preparationTimeoutMs < 1000
                || request.preparationTimeoutMs > 600000 || request.deadlineUtcMs <= _clock()
                || request.deadlineUtcMs - _clock() > 86400000)
                throw new ArgumentException("FLOW_SOURCE_BATCH_INVALID");
            if (request.items.Sum(item => (long)(item?.payloadJson?.Length ?? 0)
                + (item?.preparedPlan?.canonicalJson?.Length ?? 0)) > 16 * 1024 * 1024)
                throw new ArgumentException("FLOW_SOURCE_BATCH_CONTENT_LIMIT");
            // Also reject an unsafe predecessor before accepting preparation work.
            CaptureHandoffPredecessor();
            var frozen = SourceBatchHost.DecodeSourceBatch(SourceBatchHost.EncodeSourceBatch(request));
            frozen.batchId = Guid.NewGuid().ToString("N");
            frozen.serviceLifecycleId = _host.ServiceLifecycleId; frozen.editorIdentity = _host.EditorIdentity;
            frozen.startedAtUtcMs = request.startedAtUtcMs > 0 ? request.startedAtUtcMs : _clock(); frozen.cursor = 0; frozen.terminal = false;
            frozen.cancelRequested = false; frozen.status = "Running"; frozen.errorCode = "";
            frozen.reportPath = frozen.reportOutcome = frozen.reportSha256 = frozen.reportJson = "";
            frozen.reportDeadlineUtcMs = frozen.finishedAtUtcMs = frozen.reportFinalizedAtUtcMs = 0;
            frozen.compileDiagnostics = null;
            foreach (var item in frozen.items)
            {
                if (item == null || string.IsNullOrEmpty(item.id) || string.IsNullOrEmpty(item.payloadJson))
                    throw new ArgumentException("FLOW_SOURCE_BATCH_ITEM_INVALID");
                item.status = item.preparedPlan == null ? "Waiting" : "Prepared";
                item.phase = item.preparedPlan == null ? "等待准备" : "已准备";
                item.suiteRunId = item.errorCode = item.detail = item.reportDirectory = "";
                item.suiteStartedAtUtcMs = item.suiteFinishedAtUtcMs = 0;
                item.faults = null; item.summary = null; item.reportFile = item.reportTitle = null;
                item.compileDiagnosticRef = item.compileDiagnosticUnavailableReason = null;
                item.cleanupOutcome = item.evidenceOutcome = item.reportOutcome = null;
            }
            if (frozen.items.Select(item => item.id).Distinct(StringComparer.Ordinal).Count() != frozen.items.Length)
                throw new ArgumentException("FLOW_SOURCE_BATCH_DUPLICATE_ID");
            frozen.outputDirectory = "";
            frozen.outputLayoutVersion = FlowRunOutput.TextConsoleBatchLayout;
            frozen.reportSummary = null; // Keep the accepted Runner choice even if no source reaches Suite admission.
            _v2Reports = new FlowReportStream();
            _sourceBatch = frozen; SaveSourceBatch();
        }

        private void SaveSourceBatch()
        {
            // SessionState survives Domain Reload. The V2 parent still owns all executable receipts.
            // Verify before any construction/start dispatch; an uncertain dispatch is never replayed.
            string json = SourceBatchHost.EncodeSourceBatch(_sourceBatch);
            _host.SetSessionString(SourceBatchKey, json);
            if (_host.GetSessionString(SourceBatchKey, "") != json)
                throw new InvalidDataException("FLOW_SOURCE_BATCH_CHECKPOINT_UNVERIFIED");
            SourceBatchPresentationRevision++;
        }

        private void RestoreSourceBatch()
        {
            if (_sourceBatchRestored || SourceBatchHost == null) return;
            _sourceBatchRestored = true;
            string raw = _host.GetSessionString(SourceBatchKey, "");
            if (string.IsNullOrEmpty(raw)) return;
            var value = SourceBatchHost.DecodeSourceBatch(raw);
            if (value == null || value.version != 1 || value.items == null || value.items.Length == 0
                || value.cursor < 0 || value.cursor > value.items.Length
                || value.serviceLifecycleId != _host.ServiceLifecycleId || value.editorIdentity != _host.EditorIdentity
                || !SourceBatchRoundtripMatches(value, raw))
                throw new InvalidDataException("FLOW_SOURCE_BATCH_RESTORE_INVALID");
            _sourceBatch = value;
            // Older terminal checkpoints could retain an Executing source. Preserve the original report on disk.
            value.CloseUnfinishedItems(value.errorCode);
            SourceBatchPresentationRevision++;
            if (!value.terminal && value.cursor < value.items.Length && value.items[value.cursor].status == "Preparing")
            {
                // User construction may already have run; never invoke it twice after a lost continuation.
                FailSourcePreparation(value.items[value.cursor], new InvalidOperationException("FLOW_SOURCE_PREPARATION_INTERRUPTED"));
            }
        }

        private bool SourceBatchRoundtripMatches(FlowSourceBatchCheckpoint value, string raw)
        {
            string encoded = SourceBatchHost.EncodeSourceBatch(value);
            if (encoded == raw) return true;
            // Optional authoring/progress additions retain historical defaults. Every original field,
            // identity and value must still roundtrip; unknown fields remain rejected.
            var original = FlowJsonCodec.ParseObject(raw); var current = FlowJsonCodec.ParseObject(encoded);
            var priorItems = FlowJsonSchema.Property(original, "items")?.Elements().ToArray();
            var items = FlowJsonSchema.Property(current, "items")?.Elements().ToArray();
            if (priorItems == null || items == null || priorItems.Length != items.Length) return false;
            bool legacy = false;
            if (value.outputLayoutVersion < FlowRunOutput.SharedBatchLayout)
                foreach (string field in new[] { "reportSummary", "exportMarkdown" })
                    if (FlowJsonSchema.Property(original, field) == null) { FlowJsonSchema.Property(current, field)?.Remove(); legacy = true; }
            if (FlowJsonSchema.Property(original, "outputDirectory") == null)
            { FlowJsonSchema.Property(current, "outputDirectory")?.Remove(); legacy = true; }
            if (FlowJsonSchema.Property(original, "outputLayoutVersion") == null)
            { FlowJsonSchema.Property(current, "outputLayoutVersion")?.Remove(); legacy = true; }
            if (FlowJsonSchema.Property(original, "reportTimeoutMs") == null)
            { FlowJsonSchema.Property(current, "reportTimeoutMs")?.Remove(); legacy = true; }
            if (FlowJsonSchema.Property(original, "reportFinalizedAtUtcMs") == null)
            { FlowJsonSchema.Property(current, "reportFinalizedAtUtcMs")?.Remove(); legacy = true; }
            for (int i = 0; i < items.Length; i++)
            {
                foreach (string field in new[] { "summary", "preparationUsedMs", "faults", "display", "cleanupOutcome", "evidenceOutcome", "reportOutcome", "suiteStartedAtUtcMs", "suiteFinishedAtUtcMs" })
                    if (FlowJsonSchema.Property(priorItems[i], field) == null)
                    { FlowJsonSchema.Property(items[i], field)?.Remove(); legacy = true; }
            }
            return legacy && FlowCanonicalJson.Write(original) == FlowCanonicalJson.Write(current);
        }

        private bool CancelSourceBatch(string code = null)
        {
            if (!SourceBatchActive) return false;
            _sourceBatch.cancelRequested = true;
            _sourceBatch.errorCode = code ?? "FLOW_SOURCE_BATCH_CANCELED";
            IsolatePreparation();
            SaveSourceBatch();
            return true;
        }

        private void TickSourceBatch()
        {
            if (SourceBatchHost == null || _suiteStorageDisposed) return;
            try
            {
                RestoreSourceBatch();
                if (_sourceBatch?.outputLayoutVersion >= 5 && string.IsNullOrEmpty(_sourceBatch.outputDirectory) && !_sourceBatch.terminal)
                {
                    if (_sourceBatchOutput == null)
                    {
                        string root = _host.ProjectRoot, owner = _sourceBatch.batchId;
                        long started = _sourceBatch.startedAtUtcMs, deadline = _sourceBatch.deadlineUtcMs;
                        string parent = UPilotOutputPaths.Resolve(UsesLegacyFlowLayout ? UPilotOutputPaths.Root : UPilotOutputPaths.FlowReports, root);
                        string statePath = FlowRouteStatePath;
                        _sourceBatchOutput = Task.Run(() => FlowRunOutput.Allocate(root, parent,
                            started, owner, () => { if (_clock() >= deadline) throw new TimeoutException("FLOW_SOURCE_BATCH_TIMEOUT"); }, statePath));
                    }
                    if (!_sourceBatchOutput.IsCompleted) return;
                    _sourceBatch.outputDirectory = _sourceBatchOutput.GetAwaiter().GetResult(); // completed original allocation
                    _sourceBatchOutput = null; SaveSourceBatch();
                }
                TickSourceBatchReport();
                ObserveSourceBatchTermination();
                if (!SourceBatchActive) return;
                if (_sourceBatch.serviceLifecycleId != _host.ServiceLifecycleId || _sourceBatch.editorIdentity != _host.EditorIdentity)
                    throw new InvalidOperationException("FLOW_SOURCE_BATCH_OWNER_CHANGED");
                if (ExecutionBlocked)
                { FinishSourceBatch("Failed", "FLOW_SOURCE_BATCH_EXECUTION_UNVERIFIED"); return; }
                if (_clock() >= _sourceBatch.deadlineUtcMs)
                { ExpireSourceBatch(); return; }
                if (_sourceBatch.cursor >= _sourceBatch.items.Length)
                { FinishSourceBatch(_sourceBatch.cancelRequested ? _sourceBatch.errorCode == "FLOW_SOURCE_BATCH_TIMEOUT" ? "Failed" : "Canceled"
                    : _sourceBatch.items.Any(SourceItemFailed) ? "Failed" : "Succeeded", _sourceBatch.errorCode); return; }
                var item = _sourceBatch.items[_sourceBatch.cursor];
                if (item.status == "Starting" || item.status == "Executing")
                {
                    var suite = _acceptedV2?.suite;
                    // This item owns a unique operation identity, recorded before StartAccepted dispatch.
                    string childOperation = _sourceBatch.operationId + "/" + item.id;
                    if (suite == null || suite.operationId != childOperation)
                    {
                        if (SuiteStorageBusy || _suiteRecoveryPending) return;
                        throw new InvalidOperationException("FLOW_SOURCE_BATCH_START_UNVERIFIED");
                    }
                    if (item.status == "Starting")
                    { item.status = "Executing"; item.phase = "执行中"; item.suiteRunId = suite.suiteRunId; SaveSourceBatch(); }
                    if (!suite.terminal) return;
                    var handoff = GetHandoffDiagnostic();
                    CopyTerminalSuiteResult(item, suite);
                    if (handoff?.blocksSuccessor == true)
                    { FinishSourceBatch("Failed", handoff.code, handoff.detail); return; }
                    if (_sourceBatch.cancelRequested || suite.status == "Canceled")
                    { FinishSourceBatch(_sourceBatch.errorCode == "FLOW_SOURCE_BATCH_TIMEOUT" ? "Failed" : "Canceled", _sourceBatch.errorCode); return; }
                    if (suite.status == "Aborted")
                    { FinishSourceBatch("Failed", suite.errorCode); return; }
                    if (!SuitePassed(suite.status) && !_sourceBatch.continueOnFailure)
                    { FinishSourceBatch("Failed", "FLOW_SOURCE_BATCH_CASE_FAILED"); return; }
                    _sourceBatch.cursor++; SaveSourceBatch(); return;
                }
                if (_sourcePreparation != null)
                {
                    if (_sourceBatch.cancelRequested || _clock() >= item.preparationDeadlineUtcMs)
                    {
                        // Source construction is pure by contract. Revoke result/progress
                        // publication and observe the original Task without holding execution.
                        IsolatePreparation();
                        if (_sourceBatch.cancelRequested) FinishSourceBatch(_sourceBatch.errorCode == "FLOW_SOURCE_BATCH_TIMEOUT" ? "Failed" : "Canceled", _sourceBatch.errorCode);
                        else FailSourcePreparation(item, new TimeoutException("FLOW_SOURCE_PREPARATION_TIMEOUT"));
                        return;
                    }
                    if (!_sourcePreparation.IsCompleted) return;
                    try
                    {
                        var artifact = _sourcePreparation.GetAwaiter().GetResult(); // proven complete
                        if (_sourceBatch.cancelRequested) { FinishSourceBatch("Canceled", _sourceBatch.errorCode); return; }
                        if (_clock() >= item.preparationDeadlineUtcMs) throw new TimeoutException("FLOW_SOURCE_PREPARATION_TIMEOUT");
                        item.preparationUsedMs += Math.Max(0, _clock() - item.preparationStartedAtUtcMs);
                        item.preparedPlan = artifact ?? throw new InvalidDataException("FLOW_SOURCE_PREPARATION_EMPTY");
                        item.status = "Prepared"; item.phase = "已准备"; SaveSourceBatch();
                    }
                    catch (Exception error)
                    {
                        if (_sourceBatch.cancelRequested) FinishSourceBatch("Canceled", _sourceBatch.errorCode);
                        else FailSourcePreparation(item, error);
                    }
                    finally { _sourcePreparation = null; _sourcePreparationCancel?.Dispose(); _sourcePreparationCancel = null; }
                    return;
                }
                if (_sourceBatch.cancelRequested) { FinishSourceBatch(_sourceBatch.errorCode == "FLOW_SOURCE_BATCH_TIMEOUT" ? "Failed" : "Canceled", _sourceBatch.errorCode); return; }
                if (SourceItemFailed(item))
                {
                    if (!_sourceBatch.continueOnFailure) { FinishSourceBatch("Failed", item.errorCode); return; }
                    _sourceBatch.cursor++; SaveSourceBatch(); return;
                }
                if (item.status == "Waiting")
                {
                    item.status = "Preparing"; item.phase = "准备中"; item.preparationStartedAtUtcMs = _clock();
                    item.preparationDeadlineUtcMs = Math.Min(SourceBatchExecutionDeadline, checked(_clock() + _sourceBatch.preparationTimeoutMs - item.preparationUsedMs));
                    SaveSourceBatch();
                    if (_clock() >= item.preparationDeadlineUtcMs)
                    { FailSourcePreparation(item, new TimeoutException("FLOW_SOURCE_PREPARATION_TIMEOUT")); return; }
                    _sourcePreparationCancel = new CancellationTokenSource();
                    var acceptedBatch = _sourceBatch;
                    try
                    {
                        _sourcePreparation = SourceBatchHost.PrepareSourceBatchItemAsync(item.payloadJson, phase => {
                            RequireOwnerThread();
                            if (!_suiteStorageDisposed && ReferenceEquals(_sourceBatch, acceptedBatch) && SourceBatchActive
                                && item.status == "Preparing" && _sourcePreparationCancel?.IsCancellationRequested == false) item.phase = phase;
                        }, _sourcePreparationCancel.Token) ?? throw new InvalidOperationException("FLOW_SOURCE_PREPARATION_TASK_REQUIRED");
                    }
                    catch (Exception error)
                    { _sourcePreparationCancel.Dispose(); _sourcePreparationCancel = null; FailSourcePreparation(item, error); }
                    return;
                }
                if (item.status == "Prepared")
                {
                    var decoded = new FlowCompiledPlanReader().Read(item.preparedPlan.canonicalJson,
                        item.preparedPlan.hashFormat, item.preparedPlan.sha256, item.preparedPlan.sourceJson, item.preparedPlan.sourceMapJson);
                    if (!decoded.Ok) { FailSourcePreparation(item, new InvalidDataException("FLOW_SOURCE_PREPARATION_PLAN_INVALID", decoded.Exception)); return; }
                    long remaining = SourceBatchExecutionDeadline - _clock();
                    if (decoded.Plan.WorstCaseMs > remaining)
                    {
                        FailSourcePreparation(item, new FlowStepException("FLOW_SOURCE_BATCH_REMAINING_BUDGET_INSUFFICIENT",
                            $"未执行：预算不足。requiredMs={decoded.Plan.WorstCaseMs} requestedCapMs={decoded.Plan.TotalBudgetMs} remainingMs={remaining}"));
                        return;
                    }
                    item.preparedPlan = FitSourceBatchPlanBudget(item.preparedPlan, decoded.Plan, remaining);
                    decoded = new FlowCompiledPlanReader().Read(item.preparedPlan.canonicalJson,
                        item.preparedPlan.hashFormat, item.preparedPlan.sha256, item.preparedPlan.sourceJson, item.preparedPlan.sourceMapJson);
                    if (!decoded.Ok) { FailSourcePreparation(item, new InvalidDataException("FLOW_SOURCE_PREPARATION_PLAN_INVALID", decoded.Exception)); return; }
                    string refusal;
                    try { refusal = SourceBatchHost.CheckSourceBatchPlanAdmission(decoded.Plan); }
                    catch (Exception error) { FailSourcePreparation(item, error); return; }
                    if (!string.IsNullOrEmpty(refusal))
                    { FailSourcePreparation(item, new InvalidOperationException(refusal)); return; }
                    item.reportTitle = FlowRunOutput.ReportTitle(decoded.Plan);
                    if (_sourceBatch.outputLayoutVersion >= FlowRunOutput.SharedBatchLayout)
                        _sourceBatch.exportMarkdown |= decoded.Plan.ExecutionPolicy?.RunOptions.GenerateSingleReport == true;
                    item.status = "Starting"; item.phase = "正在接纳计划"; SaveSourceBatch();
                    _sourceBatchStarting = true;
                    try { StartAccepted(item.preparedPlan, _sourceBatch.operationId + "/" + item.id); }
                    catch (Exception error) when (!ExecutionBlocked && _suiteStorageWork == null)
                    { FailSourcePreparation(item, error); }
                    finally { _sourceBatchStarting = false; }
                }
            }
            catch (Exception error)
            {
                _host.ReportFailure("Flow", "Flow 来源批次无法继续；保留原执行回执。", error, _sourceBatch?.batchId ?? "", true);
                _sourceBatchFault = true;
                EndUnverifiedExecution("FLOW_SOURCE_BATCH_EXCEPTION", error.Message, "Failed");
                IsolatePreparation();
                if (_sourceBatch != null) FinishSourceBatch("Failed", "FLOW_SOURCE_BATCH_EXCEPTION", error.Message);
            }
        }
        private void ObserveSourceBatchTermination()
        {
            if (!_suiteStorageDisposed && SourceBatchActive) return;
            if (_sourcePreparation?.IsCompleted == true)
            {
                // Observe a revoked original task without adopting its result or invoking another source.
                _ = _sourcePreparation.Exception;
                _sourcePreparation = null;
                _sourcePreparationCancel?.Dispose(); _sourcePreparationCancel = null;
            }
            if (_suiteStorageDisposed && _sourceBatchReport?.IsCompleted == true)
            { _ = _sourceBatchReport.Exception; _sourceBatchReport = null; }
        }
        // Only unaccepted source units may have their cap narrowed. Complete demand has already
        // been recomputed by the compiler for the selected Cases and shared fixture groups.
        internal static FlowAcceptedPlanCheckpoint FitSourceBatchPlanBudget(FlowAcceptedPlanCheckpoint artifact, FlowPlan plan, long remaining)
        {
            long cap = Math.Min(plan.TotalBudgetMs, remaining);
            if (cap < plan.WorstCaseMs) throw new ArgumentOutOfRangeException(nameof(remaining));
            if (cap == plan.TotalBudgetMs) return artifact;
            var root = FlowJsonCodec.ParseObject(plan.CanonicalJson);
            FlowJsonSchema.Property(FlowJsonSchema.Property(root, "budget"), "totalMs").Value =
                cap.ToString(System.Globalization.CultureInfo.InvariantCulture);
            string canonical = FlowCanonicalJson.Write(root);
            return new FlowAcceptedPlanCheckpoint { canonicalJson = canonical, hashFormat = artifact.hashFormat,
                sha256 = FlowCanonicalJson.Hash(canonical), sourceJson = artifact.sourceJson, sourceMapJson = artifact.sourceMapJson,
                executionSettingsJson = artifact.executionSettingsJson };
        }

        internal static void RecordSourceCompileRefusal(FlowSourceBatchCheckpoint batch, FlowSourceBatchItem item, FlowSourceCompileDiagnostic diagnostic)
        {
            if (diagnostic == null)
            {
                item.compileDiagnosticUnavailableReason = FlowSourceCompileDiagnostic.IdentityUnavailable;
                return;
            }
            var saved = batch.compileDiagnostics ?? Array.Empty<FlowSourceCompileDiagnostic>();
            int index = Array.FindIndex(saved, d => d.unityCompileCycleId == diagnostic.unityCompileCycleId
                && (string.IsNullOrEmpty(d.compileOperationId) || string.IsNullOrEmpty(diagnostic.compileOperationId)
                    || d.compileOperationId == diagnostic.compileOperationId));
            if (index < 0)
            {
                diagnostic.id = "c" + (saved.Length + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
                batch.compileDiagnostics = saved.Append(diagnostic).ToArray();
                item.compileDiagnosticRef = diagnostic.id;
            }
            else
            {
                var prior = saved[index];
                item.compileDiagnosticRef = prior.id;
                if (string.IsNullOrEmpty(prior.compileOperationId)) prior.compileOperationId = diagnostic.compileOperationId;
                if (!prior.hasErrorCount && diagnostic.hasErrorCount)
                {
                    diagnostic.id = prior.id;
                    saved[index] = diagnostic;
                }
            }
        }

        private bool _sourceBatchFault;
        private void FailSourcePreparation(FlowSourceBatchItem item, Exception error)
        {
            item.status = error is OperationCanceledException || error is TimeoutException ? "TimedOut" : "Failed";
            item.phase = item.status == "TimedOut" ? "准备超时" : "准备失败";
            item.errorCode = error is OperationCanceledException || error is TimeoutException ? "FLOW_SOURCE_PREPARATION_TIMEOUT" : "FLOW_SOURCE_PREPARATION_FAILED";
            if (error is IFlowStepFailure failure && failure.Code == "FLOW_SOURCE_BATCH_REMAINING_BUDGET_INSUFFICIENT")
            { item.errorCode = failure.Code; item.phase = "未执行：预算不足"; }
            else if (error is FlowSourceSelectionChangedException) item.errorCode = FlowSourceSelectionChangedException.ErrorCode;
            item.detail = error.Message;
            if (item.detail == FlowSourceCompileDiagnostic.FailureCode && string.IsNullOrEmpty(item.compileDiagnosticRef))
                item.compileDiagnosticUnavailableReason = FlowSourceCompileDiagnostic.IdentityUnavailable;
            _host.ReportFailure("Flow", "准备 Flow 用例失败：" + item.displayName, error, _sourceBatch.batchId, true);
            SaveSourceBatch();
        }
        private void CopyTerminalSuiteResult(FlowSourceBatchItem item, FlowStepSuiteRun suite)
        {
            item.suiteRunId = suite.suiteRunId;
            item.suiteStartedAtUtcMs = suite.startedAtUtcMs;
            item.suiteFinishedAtUtcMs = suite.finishedAtUtcMs;
            item.reportDirectory = suite.reportDirectory;
            item.status = suite.status;
            item.phase = SuitePassed(suite.status) ? "已完成" : "执行失败";
            item.errorCode = suite.errorCode; item.detail = suite.detail;
            item.cleanupOutcome = suite.cleanupOutcome;
            item.evidenceOutcome = suite.evidenceOutcome;
            item.reportOutcome = suite.reportOutcome;
            item.summary = CopyGraph(suite.artifacts?.SingleOrDefault(artifact => artifact.kind == "suiteSummary" && string.IsNullOrEmpty(artifact.instanceId)));
            if (_sourceBatch.outputLayoutVersion >= FlowRunOutput.SharedBatchLayout && item.summary != null)
                item.reportFile = FlowRunOutput.SharedBatchFile;
            item.faults = SourceItemFaults(item);
        }

        private void FinishSourceBatch(string status, string code = "", string diagnosticDetail = "")
        {
            if (_sourceBatch == null || _sourceBatch.terminal) return;
            if (string.IsNullOrWhiteSpace(code) && (status == "Failed" || status == "TimedOut"))
                code = status == "TimedOut" ? "FLOW_SOURCE_BATCH_TIMEOUT" : "FLOW_SOURCE_BATCH_CASE_FAILED";
            _sourceBatch.status = status; _sourceBatch.errorCode = code; _sourceBatch.terminal = true;
            _sourceBatch.finishedAtUtcMs = _clock();
            var current = _sourceBatch.items.ElementAtOrDefault(_sourceBatch.cursor);
            var suite = _acceptedV2?.suite;
            if ((current?.status == "Starting" || current?.status == "Executing") && suite?.terminal == true
                && suite.operationId == _sourceBatch.operationId + "/" + current.id
                && (string.IsNullOrEmpty(current.suiteRunId) || current.suiteRunId == suite.suiteRunId))
            {
                // A missing attachment must not strand the batch after its terminal flag has been committed.
                try { CopyTerminalSuiteResult(current, suite); }
                catch (Exception error) { _host.ReportDiagnosticFailure(error); }
            }
            _sourceBatch.CloseUnfinishedItems(string.IsNullOrEmpty(_suiteRecoveryError) ? _v2Failure : _suiteRecoveryError);
            IsolatePreparation();
            try { BeginSourceBatchReport(); }
            catch (Exception error)
            {
                _sourceBatch.reportOutcome = "Unverified";
                if (_sourceBatch.status == "Succeeded") _sourceBatch.status = "Failed";
                if (string.IsNullOrEmpty(_sourceBatch.errorCode)) _sourceBatch.errorCode = "FLOW_SOURCE_BATCH_REPORT_FAILED";
                _sourceBatchFault = true;
                _host.ReportDiagnosticFailure(error);
                try { SaveSourceBatchReportConclusion(); }
                catch (Exception persistenceError) { _host.ReportDiagnosticFailure(persistenceError); }
            }
            if (status == "Failed" || status == "TimedOut") ReportSourceBatchFailure(_sourceBatch.errorCode, diagnosticDetail);
        }

        private static FlowFailureAttribution SourceItemRootFault(FlowSourceBatchItem item) => item?.faults?.FirstOrDefault(
            fault => fault != null && !string.IsNullOrEmpty(fault.code) && (fault.ownerScope == "Case" || fault.ownerScope == "Suite")
                && string.IsNullOrEmpty(fault.causedByFaultId));

        // Emit at the terminal transition only; polling/restoring a completed batch does not repeat it.
        private void ReportSourceBatchFailure(string code, string diagnosticDetail)
        {
            var item = _sourceBatch.items.ElementAtOrDefault(_sourceBatch.cursor);
            var failed = _sourceBatch.items.Where(SourceItemFailed).ToArray();
            if (item == null || !SourceItemFailed(item)) item = failed.FirstOrDefault() ?? item;
            var suite = _acceptedV2?.suite;
            if (item == null || suite?.operationId != _sourceBatch.operationId + "/" + item.id) suite = null;
            var fault = SourceItemRootFault(item);
            string originalCode = suite != null && _v2SafetyStop ? _v2SafetyCode : fault?.code;
            if (string.IsNullOrEmpty(originalCode)) originalCode = !string.IsNullOrEmpty(item?.errorCode) ? item.errorCode : suite?.errorCode ?? "未知";
            if (string.IsNullOrEmpty(originalCode)) originalCode = "未知";
            string reason = originalCode == "STEP_COMPILATION_STARTED"
                ? "用例执行期间 Unity 开始脚本编译，当前运行已中止。请检查是否有其他任务修改 C# 脚本或请求编译。"
                : !string.IsNullOrEmpty(diagnosticDetail)
                    ? "执行器存在未隔离的资源或检查点所有权问题，后续计划停止接纳。"
                    : code == "FLOW_SOURCE_BATCH_EXECUTION_UNVERIFIED"
                        ? "执行器的原运行记录尚未验证，无法继续执行。"
                        : "批次中存在失败用例，请检查对应的原始错误和报告。";
            int skipped = _sourceBatch.items.Count(row => row.status == "Skipped");
            string message = (skipped > 0 ? "Flow 批次已异常终止，未执行 " + skipped + " 项。" : "Flow 批次执行失败。")
                + " 原因：" + reason
                + (item == null ? "" : " 失败用例：" + item.displayName)
                + " 批次错误码=" + code + " 原始错误码=" + originalCode
                + " batchId=" + _sourceBatch.batchId + " operationId=" + _sourceBatch.operationId
                + " sourceItemId=" + (item?.id ?? "") + " 失败项数=" + failed.Length
                + " suiteRunId=" + (suite?.suiteRunId ?? item?.suiteRunId ?? "")
                + " caseRunId=" + (fault?.caseRunId ?? "") + " caseId=" + (fault?.caseId ?? "")
                + " sourceReportDirectory=" + (item?.reportDirectory ?? "")
                + " reportPath=" + _sourceBatch.reportPath;
            string detail = fault?.message;
            if (string.IsNullOrEmpty(detail)) detail = !string.IsNullOrEmpty(item?.detail) ? item.detail : suite?.detail;
            if (!string.IsNullOrEmpty(detail)) message += " 原始详情：" + detail;
            foreach (var other in failed.Where(row => row != item).Take(2))
                message += "\n其他失败项：" + other.displayName + " sourceItemId=" + other.id
                    + " 原始错误码=" + (SourceItemRootFault(other)?.code ?? other.errorCode)
                    + " suiteRunId=" + other.suiteRunId + " reportDirectory=" + other.reportDirectory;
            if (!string.IsNullOrEmpty(diagnosticDetail))
                message += " 执行器阻塞详情：" + diagnosticDetail;
            if (originalCode == "STEP_COMPILATION_STARTED")
                message += " 处理建议：等待 Unity 编译完成，检查本次未完成的业务清理；执行器准入以“诊断中心”的 executionBlocked 为准。";
            _host.ReportFailure("Flow", message,
                new InvalidOperationException(string.IsNullOrEmpty(code) ? "FLOW_SOURCE_BATCH_CASE_FAILED" : code),
                _sourceBatch.batchId, true);
        }
    }
}
