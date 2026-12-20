using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowExecutionService
    {
        [Serializable] internal sealed class SuiteArtifactSet
        {
            public bool pending, workerPending;
            public string phase = "";
            public SuiteStartReceipt startReceipt;
            public FileArtifact summary;
            public FileArtifact[] attachments = Array.Empty<FileArtifact>();
        }
        [Serializable] internal sealed class SuiteStateResult
        {
            public bool ok = true, started = true, terminal, cleanupPending, cleanupSucceeded, businessTerminal;
            public string runId, suiteRunId, operationId, status, phase, error = "", detail = "", failureSignature = "";
            public string outputDirectory, logLevel;
            public string outcome, businessOutcome, cleanupOutcome, evidenceOutcome, reportOutcome;
            public float progress;
            public string[] unresolvedResources = Array.Empty<string>();
            public SuiteArtifactSet artifacts;
            public bool workerPending;
            public SuiteStartReceipt startReceipt;
            public FlowStepSuiteRun lastVerifiedSuite;
            public FlowStepSuiteRun domain;
            public FixtureSnapshotResult fixtures;
            public FlowResponsibilitySnapshot responsibility;
        }
        [Serializable] internal sealed class SuiteStartReceipt
        {
            public string status, suiteRunId, operationId, commitId, errorCode;
        }
        private static SuiteStartReceipt PublicStartReceipt(FlowStartReceipt receipt) => receipt == null ? null : new SuiteStartReceipt {
            status = receipt.Status.ToString(), suiteRunId = receipt.SuiteRunId, operationId = receipt.OperationId,
            commitId = receipt.CommitId, errorCode = receipt.ErrorCode };
        internal static bool ReceiptMatches(FlowStartReceipt receipt, string runId, string operationId) =>
            receipt != null && !string.IsNullOrEmpty(runId) && !string.IsNullOrEmpty(operationId)
            && receipt.SuiteRunId == runId && receipt.OperationId == operationId;
        internal static SuiteStateResult ProjectAcceptanceReceipt(FlowStartReceipt receipt, bool storageWorkPending, string recoveryError, FlowStepSuiteRun lastVerifiedSuite = null)
        {
            if (receipt == null || (receipt.Status != FlowStartStatus.PendingAcceptance && receipt.Status != FlowStartStatus.Unverified))
                return null;
            bool unverified = receipt.Status == FlowStartStatus.Unverified;
            string phase = unverified ? "AcceptanceUnverified" : "PendingAcceptance";
            string error = unverified ? string.IsNullOrEmpty(receipt.ErrorCode) ? recoveryError ?? "" : receipt.ErrorCode : "";
            var projection = PublicStartReceipt(receipt);
            return new SuiteStateResult {
                runId = receipt.SuiteRunId, suiteRunId = receipt.SuiteRunId, operationId = receipt.OperationId,
                status = unverified ? "RecoveryRequired" : "Running", phase = phase,
                terminal = false, businessTerminal = false, cleanupPending = true, cleanupSucceeded = false,
                error = error, failureSignature = error, outcome = "Pending", businessOutcome = "Pending",
                cleanupOutcome = unverified ? "Unverified" : "Pending", evidenceOutcome = "Pending", reportOutcome = "Pending",
                startReceipt = projection, workerPending = storageWorkPending, lastVerifiedSuite = lastVerifiedSuite,
                unresolvedResources = storageWorkPending ? new[] { "suite-acceptance", "suite-store-worker" } : new[] { "suite-acceptance" },
                artifacts = new SuiteArtifactSet { pending = true, workerPending = storageWorkPending, phase = phase, startReceipt = projection } };
        }
        private static SuiteStateResult PendingSuiteReceipt(string runId, string operationId)
        {
            var receipt = s_executor?.StartReceipt;
            return ReceiptMatches(receipt, runId, operationId)
                ? ProjectAcceptanceReceipt(receipt, s_executor.StorageWorkPending, s_executor.InitialRecoveryError, s_executor.SuiteState) : null;
        }
        private static SuiteStateResult ReadPublicSuite(string runId, string operationId)
        {
            RequireMainThread();
            if (s_executor == null) throw new InvalidOperationException("STEP_SERVICE_INITIALIZING");
            var result = AttachFixtureSnapshot(PendingSuiteReceipt(runId, operationId) ?? PublicSuite(ReadSuite(runId, operationId)));
            var responsibility = (s_executor.CoreExecutor as IFlowResponsibilityDiagnostics)?.GetResponsibilitySnapshot();
            if (responsibility?.suite?.ownerId == runId && responsibility.suite.operationId == operationId) result.responsibility = responsibility;
            return result;
        }
        [Serializable] public sealed class FlowTestFile
        {
            public string path, requestJson;
            public bool valid;
            public FlowDiagnostic[] diagnostics = Array.Empty<FlowDiagnostic>();
        }
        [Serializable] public sealed class FlowTestFileCatalog
        {
            public int version = 1;
            public FlowTestFile[] definitions = Array.Empty<FlowTestFile>();
            public string sourceRootDirectory;
            public bool sourceDiscoveryComplete;
            public FlowSourceDiagnostic[] sourceDiscoveryDiagnostics = Array.Empty<FlowSourceDiagnostic>();
            public FlowTestSource[] sources = Array.Empty<FlowTestSource>();
            public FlowStepDescriptor[] steps = Array.Empty<FlowStepDescriptor>();
            public FlowStepAvailability[] availability = Array.Empty<FlowStepAvailability>();
            public FlowRuntimeUiBackend[] runtimeUiBackends = Array.Empty<FlowRuntimeUiBackend>();
        }
        [Serializable] public sealed class FlowTestSource
        {
            public string path, sourceFormat, discoveryKind;
            public bool unvalidated = true;
            public FlowSourceDocumentSummary document;
            public FlowCSharpPlanSource csharpSource;
            public FlowSourceDiagnostic[] diagnostics = Array.Empty<FlowSourceDiagnostic>();
        }
        [Serializable] public sealed class FlowStepAvailability
        { public string stepId, status, reason; }
        [Serializable] public sealed class FlowRuntimeUiBackend
        { public string backend, reason; public bool available; }
        public static string SuiteStateJson(string runId, string operationId) => JsonUtility.ToJson(ReadPublicSuite(runId, operationId));
        public static string SuiteArtifactsJson(string runId, string operationId) => JsonUtility.ToJson(ReadPublicSuite(runId, operationId).artifacts);
        public static string CancelSuiteJson(string runId, string operationId)
        {
            RequireMainThread();
            var pending = PendingSuiteReceipt(runId, operationId);
            if (pending != null)
            {
                if (pending.startReceipt.status == FlowStartStatus.Unverified.ToString())
                    return JsonUtility.ToJson(new StopReply { ok = false, status = "unverified", startReceipt = pending.startReceipt });
                try { s_executor.RequestSuiteCancel(); }
                finally { RefreshUpdateSubscription(); }
                var receipt = s_executor.StartReceipt;
                bool accepted = ReceiptMatches(receipt, runId, operationId) && receipt.Status != FlowStartStatus.Unverified;
                return JsonUtility.ToJson(new StopReply { ok = accepted, changed = accepted,
                    status = accepted ? "ending" : "unverified", startReceipt = PublicStartReceipt(receipt) });
            }
            var suite = ReadSuite(runId, operationId);
            var originalReceipt = s_executor.StartReceipt;
            if (suite.terminal) return JsonUtility.ToJson(new StopReply { status = "not_found",
                startReceipt = ReceiptMatches(originalReceipt, runId, operationId) ? PublicStartReceipt(originalReceipt) : null });
            if (s_executor.SuiteState?.suiteRunId != runId) throw new InvalidOperationException("SUITE_RUN_IDENTITY_MISMATCH");
            if (!ReceiptMatches(originalReceipt, runId, operationId)) throw new InvalidOperationException("SUITE_START_RECEIPT_IDENTITY_MISMATCH");
            s_executor.RequestSuiteCancel(); RefreshUpdateSubscription();
            return JsonUtility.ToJson(new StopReply { status = "ending", changed = true,
                startReceipt = PublicStartReceipt(originalReceipt) });
        }
        private static FlowStepSuiteRun ReadSuite(string runId, string operationId)
        {
            RequireMainThread();
            if (s_executor == null) throw new InvalidOperationException("STEP_SERVICE_INITIALIZING");
            FlowStepSuiteRun suite;
            try {
                suite = s_executor.SuiteState;
                if (suite == null || suite.suiteRunId != runId || suite.operationId != operationId)
                    suite = s_executor.HistoricalSuite(runId, operationId);
            }
            finally { RefreshUpdateSubscription(); }
            if (suite == null || string.IsNullOrEmpty(runId) || suite.suiteRunId != runId || suite.operationId != operationId)
                throw new InvalidOperationException("SUITE_RUN_IDENTITY_MISMATCH");
            return suite;
        }
        private static bool CurrentSuiteStorageWorkPending(FlowStepSuiteRun suite)
        {
            if (s_executor?.StorageWorkPending != true) return false;
            var receipt = s_executor.StartReceipt;
            if (receipt != null) return ReceiptMatches(receipt, suite.suiteRunId, suite.operationId);
            var current = s_executor.SuiteState;
            return current != null && current.suiteRunId == suite.suiteRunId && current.operationId == suite.operationId;
        }
        private static SuiteStateResult PublicSuite(FlowStepSuiteRun suite)
        {
            if (suite.stage == "LoadingHistory" || suite.stage == "HistoryUnverified" || suite.stage == "AcceptanceUnverified")
            {
                // A terminal read observation never establishes business execution or cleanup.
                bool pending = suite.storageWorkPending || !suite.terminal;
                return new SuiteStateResult {
                    started = false, runId = suite.suiteRunId, suiteRunId = suite.suiteRunId, operationId = suite.operationId,
                    status = "Unknown", phase = suite.stage, terminal = suite.terminal, businessTerminal = false,
                    workerPending = suite.storageWorkPending, cleanupPending = pending, cleanupSucceeded = false,
                    error = suite.errorCode, failureSignature = suite.errorCode, detail = suite.detail,
                    outcome = "unknown", businessOutcome = "Unknown", cleanupOutcome = "Unverified",
                    evidenceOutcome = "Unknown", reportOutcome = "Unverified",
                    unresolvedResources = suite.storageWorkPending ? new[] { "suite-history-worker" } : Array.Empty<string>(),
                    artifacts = new SuiteArtifactSet { pending = pending, workerPending = suite.storageWorkPending, phase = suite.stage }, outputDirectory = suite.reportDirectory, logLevel = suite.logLevel, domain = suite };
            }
            // v2 outcomes include parent fixture evidence committed by Core; v1 case aggregation cannot replace them.
            if (suite.version != 2) StampSuiteOutcomes(suite);
            bool storagePending = suite.storageWorkPending || CurrentSuiteStorageWorkPending(suite);
            bool pendingWork = suite.reportWorkPending || suite.caseVerificationWorkPending || storagePending;
            bool terminal = suite.terminal && !pendingWork;
            return new SuiteStateResult {
                runId = suite.suiteRunId, suiteRunId = suite.suiteRunId, operationId = suite.operationId,
                status = terminal ? suite.status : "Running",
                phase = storagePending ? suite.stage == "LoadingHistory" ? "LoadingHistory" : "CommittingReceipt"
                    : pendingWork ? "Finalizing" : suite.stage,
                terminal = terminal, businessTerminal = suite.terminal, workerPending = storagePending,
                error = suite.errorCode, failureSignature = suite.errorCode, detail = suite.detail, outcome = suite.status,
                businessOutcome = suite.businessOutcome, cleanupPending = !suite.terminal || pendingWork,
                cleanupSucceeded = suite.terminal && !pendingWork && (suite.cleanupOutcome == "Verified" || suite.cleanupOutcome == "NotRequired"), cleanupOutcome = suite.cleanupOutcome,
                evidenceOutcome = suite.evidenceOutcome, reportOutcome = suite.reportOutcome,
                progress = suite.caseRuns.Length == 0 ? 0 : (float)suite.cursor / suite.caseRuns.Length,
                unresolvedResources = suite.caseRuns.Where(c => (c.startIntent && !c.startCommitted)
                    || (c.startCommitted && !c.expectedFailureMatched && c.cleanupOutcome != "Verified" && c.cleanupOutcome != "NotRequired")).Select(c => "case:" + c.caseInstanceId)
                    .Concat(suite.errorCode == "FLOW_ORIGINAL_INVOCATION_RELEASE_UNVERIFIED" ? new[] { "native-invocation:" + suite.suiteRunId } : Array.Empty<string>())
                    .Concat(suite.reportWorkPending ? new[] { "suite-report-worker" } : Array.Empty<string>())
                    .Concat(storagePending ? new[] { "suite-store-worker" } : Array.Empty<string>())
                    .Concat(suite.caseVerificationWorkPending ? new[] { "suite-case-verifier" } : Array.Empty<string>()).ToArray(),
                startReceipt = ReceiptMatches(s_executor?.StartReceipt, suite.suiteRunId, suite.operationId)
                    ? PublicStartReceipt(s_executor.StartReceipt) : null,
                artifacts = SuiteArtifacts(suite), outputDirectory = suite.reportDirectory, logLevel = suite.logLevel, domain = suite };
        }
        internal static string ProjectSuiteBusinessOutcome(FlowStepSuiteRun suite) =>
            FlowServiceBinding.RequireService<CodingRiver.UPilot.Flow.IFlowOutcomeServices>().ProjectSuiteBusinessOutcome(FlowJson.Copy(suite));
        internal static void StampSuiteOutcomes(FlowStepSuiteRun suite)
        {
            var projection = FlowServiceBinding.RequireService<CodingRiver.UPilot.Flow.IFlowOutcomeServices>()
                .ProjectSuiteOutcomes(FlowJson.Copy(suite));
            suite.acceptanceSnapshotOutcome = projection.AcceptanceSnapshotOutcome;
            suite.businessOutcome = projection.BusinessOutcome;
            suite.cleanupOutcome = projection.CleanupOutcome;
            suite.evidenceOutcome = projection.EvidenceOutcome;
        }
        private static SuiteArtifactSet SuiteArtifacts(FlowStepSuiteRun suite)
        {
            var result = new SuiteArtifactSet { startReceipt = ReceiptMatches(s_executor?.StartReceipt, suite.suiteRunId, suite.operationId)
                ? PublicStartReceipt(s_executor.StartReceipt) : null };
            var attachments = new System.Collections.Generic.List<FileArtifact>();
            foreach (var artifact in suite.artifacts ?? Array.Empty<FlowReportArtifact>())
            {
                var file = new FileArtifact { path = artifact.projectRelativePath, bytes = artifact.bytes,
                    sha256 = artifact.sha256, instanceId = artifact.instanceId, artifactKind = artifact.kind,
                    referenceVersion = artifact.referenceVersion, offset = artifact.offset, firstLine = artifact.firstLine, lastLine = artifact.lastLine, recordId = artifact.recordId, recordType = artifact.recordType,
                    suiteRunId = artifact.suiteRunId, runId = artifact.runId, executionCommit = artifact.executionCommit };
                if (artifact.kind == "suiteSummary" && string.IsNullOrEmpty(artifact.instanceId)) result.summary = file;
                else attachments.Add(file);
            }
            result.attachments = attachments.ToArray();
            bool storagePending = suite.storageWorkPending || CurrentSuiteStorageWorkPending(suite);
            result.workerPending = storagePending;
            result.pending = storagePending || suite.reportWorkPending || suite.caseVerificationWorkPending || !suite.terminal;
            result.phase = suite.stage == "LoadingHistory" ? suite.stage : storagePending ? "CommittingReceipt" : suite.stage;
            return result;
        }
        public static async Task<FlowTestFileCatalog> TestsCatalogAsync(CancellationToken cancellationToken = default)
        {
            RequireMainThread();
            cancellationToken.ThrowIfCancellationRequested();
            var catalog = JsonUtility.FromJson<FlowTestFileCatalog>(TestsCatalogJson());
            // Reuse the Runner's source paths and syntax reader, but never invoke C# capture/build delegates.
            var code = new CSharpPreviewScan();
            var discovery = await DiscoverFlowSourcePreviewsAsync(UPilotFlowProjectSettings.instance.CaseRootDirectory,
                null, cancellationToken, CancellationToken.None, true, true,
                InspectFlowSourcePreviewAsync, code.Discover, inspectCode: null);
            cancellationToken.ThrowIfCancellationRequested();
            catalog.sourceRootDirectory = discovery.rootDirectory;
            catalog.sourceDiscoveryComplete = discovery.complete;
            catalog.sourceDiscoveryDiagnostics = discovery.diagnostics;
            catalog.sources = discovery.files.Select(file => new FlowTestSource {
                path = file.sourcePath, sourceFormat = file.sourceFormat,
                discoveryKind = file.csharpSource == null ? "syntaxPreview" : "declarationOnly",
                document = file.preview?.document, csharpSource = file.csharpSource,
                diagnostics = file.preview?.diagnostics ?? file.csharpSource?.diagnostics ?? Array.Empty<FlowSourceDiagnostic>()
            }).ToArray();
            return catalog;
        }
        public static string TestsCatalogJson()
        {
            RequireMainThread();
            var definitions = AssetDatabase.GetAllAssetPaths().Where(p => p.StartsWith("Assets/", StringComparison.Ordinal)
                && p.EndsWith(".upilot-test.json", StringComparison.OrdinalIgnoreCase)).OrderBy(p => p, StringComparer.Ordinal).Select(path => {
                var file = new FlowTestFile { path = path };
                try {
                    var asset = AssetDatabase.LoadAssetAtPath<TextAsset>(path);
                    if (asset == null || asset.bytes.Length > 2 * 1024 * 1024) throw new FormatException("Test definition is unavailable or exceeds 2 MiB.");
                    file.requestJson = asset.text;
                    var result = ValidateFlowPlan(file.requestJson, Registry.CoreRegistry); file.valid = result.ok;
                    file.diagnostics = result.diagnostics.Select(item => new FlowDiagnostic { code = item.code, message = item.message, subjectId = path, severity = item.severity }).ToArray();
                } catch (Exception ex) {
                    file.diagnostics = new[] { new FlowDiagnostic { code = "SUITE_DEFINITION_INVALID", message = ex.Message, subjectId = path } }; CodingRiver.UPilot.Logger.LogException(ex);
                }
                return file;
            }).ToArray();
            var steps = Registry.Catalog();
            var observation = s_readAdmission();
            var admission = CheckAdmission(new FlowStepPlan { steps = Array.Empty<FlowStepItem>() }, observation);
            return JsonUtility.ToJson(new FlowTestFileCatalog {
                definitions = definitions, steps = steps,
                availability = steps.Select(step => new FlowStepAvailability {
                    stepId = step.stepId,
                    status = !admission.ok ? "Unavailable" : !step.hasMetadata || step.metadata == null ? "Undeclared"
                        : step.metadata.allowedModes.Length > 0 && !step.metadata.allowedModes.Contains(observation.currentMode) ? "Unavailable" : "EligibleForPreflight",
                    reason = !admission.ok ? admission.code : !step.hasMetadata || step.metadata == null ? "STEP_CAPABILITIES_UNDECLARED"
                        : step.metadata.allowedModes.Length > 0 && !step.metadata.allowedModes.Contains(observation.currentMode) ? "STEP_MODE_NOT_SUPPORTED"
                        : "Argument-specific targets and requirements are checked by validation and execution." }).ToArray(),
                runtimeUiBackends = new[] { "uitoolkit", "ugui", "tmp" }.Select(backend => new FlowRuntimeUiBackend {
                    backend = backend, available = RuntimeUiAutomationService.IsBackendAvailable(backend),
                    reason = RuntimeUiAutomationService.IsBackendAvailable(backend) ? "" : "RUNTIME_UI_BACKEND_UNAVAILABLE" }).ToArray()
            });
        }
        internal static string CheckCurrentStepAdmission(FlowStepMetadata metadata)
        {
            RequireMainThread();
            var observation = s_readAdmission();
            var result = CheckAdmission(new FlowStepPlan { steps = Array.Empty<FlowStepItem>() }, observation, true);
            if (!result.ok) return result.code;
            return metadata?.allowedModes == null || metadata.allowedModes.Length == 0
                || metadata.allowedModes.Contains(observation.currentMode) ? null : "STEP_MODE_NOT_SUPPORTED";
        }
        // Recovery observes Editor facts directly. Its own initialization is intentionally still pending,
        // and the current Step may legitimately be restoring in PlayMode or paused mode.
        internal static string CheckRestoreAdmission(FlowStepMetadata metadata, out bool compilationStarted)
        {
            RequireMainThread();
            var observation = s_readAdmission();
            var context = observation?.context;
            // Only observed Unity compilation/reload interrupts business execution, not a queued request.
            compilationStarted = observation?.isCompiling == true
                || context != null && context.connected && context.authoritative && !context.isStale
                    && (context.uStatusSnapshot != null
                        ? UStatusService.IsCompiling(context.uStatusSnapshot.status) || context.uStatusSnapshot.status == UStatus.CompileDomainReloading
                        : context.uStatus == nameof(UStatus.Compiling) || context.uStatus == nameof(UStatus.CompileReloading));
            var result = CheckEditorAdmission(observation);
            if (!result.ok) return result.code;
            return metadata?.allowedModes == null || metadata.allowedModes.Length == 0
                || metadata.allowedModes.Contains(observation.currentMode) ? null : "STEP_MODE_NOT_SUPPORTED";
        }
    }
}
