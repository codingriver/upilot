using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Official Step plan validation and execution; lifecycle and ownership remain executor-controlled.</summary>
    [InitializeOnLoad]
    public sealed partial class FlowExecutionService
    {
        private static readonly Unity.Profiling.ProfilerMarker ProfileFlowUpdate = new("UPilot.Flow.Update");
        private static readonly Unity.Profiling.ProfilerMarker ProfileStepExecute = new("UPilot.Flow.Step.Execute");
        private static readonly Unity.Profiling.ProfilerMarker ProfileStepPoll = new("UPilot.Flow.Step.Poll");
        private static readonly Unity.Profiling.ProfilerMarker ProfileStepCleanup = new("UPilot.Flow.Step.Cleanup");
        private static readonly Unity.Profiling.ProfilerMarker ProfileStepRestore = new("UPilot.Flow.Step.Restore");
        private static readonly Unity.Profiling.ProfilerMarker ProfileStepCancel = new("UPilot.Flow.Step.Cancel");
        private static readonly Unity.Profiling.ProfilerMarker ProfileStepValidate = new("UPilot.Flow.Step.Validate");
        private static readonly Unity.Profiling.ProfilerMarker ProfileStepCommittedPhase = new("UPilot.Flow.Step.CommittedPhase");
        private static readonly Unity.Profiling.ProfilerMarker ProfileStepObservedPhaseEffect = new("UPilot.Flow.Step.ObservedPhaseEffect");
        private static readonly Unity.Profiling.ProfilerMarker ProfileStepPlanNextPhase = new("UPilot.Flow.Step.PlanNextPhase");
        private static readonly Unity.Profiling.ProfilerMarker ProfileStepGetError = new("UPilot.Flow.Step.GetError");
        private static readonly Unity.Profiling.ProfilerMarker ProfileStepOther = new("UPilot.Flow.Step.Other");
        internal static event Action<CurrentSnapshot> RunCompletedForPresentation;
        internal static event Action<CurrentSnapshot> RunSessionForPresentation;
        private static string s_publishedSessionPresentation;
        private static object s_presentationExecutor;
        private static string s_publishedPresentationRun = "";

        [Serializable] private sealed class Message { public Request payload; }
        [Serializable] private sealed class Request
        {
            public string planJson;
            public string operationId;
            public string runId;
            public string captureSessionId;
            public string recoveryRequestId;
            public string dispositionRequestId, expectedStateHash, reason;
        }
        [Serializable] private sealed class CatalogResult
        { public FlowStepDescriptor[] steps; public FlowDiagnostic[] diagnostics; }
        [Serializable] internal sealed class AdmissionResult
        {
            public bool ok = true, started;
            public string code = "", message = "", currentMode = "unknown", instanceId = "";
            public FlowHandoffDiagnostic handoff;
            public FlowResponsibilitySnapshot responsibility;
            [NonSerialized] internal AdmissionObservation compileRefusal;
        }
        internal sealed class AdmissionObservation
        {
            internal EditorContextPayload context;
            internal CompileErrorsPayload compile;
            internal string currentMode;
            internal bool isCompiling, isUpdating;
            internal string extensionBlockReason;
            internal CurrentSnapshot executor;
            internal CodingRiver.UPilot.Lifecycle.LifecycleSnapshot lifecycle;
        }
        [Serializable] internal sealed class FileArtifact
        {
            public string kind = "file";
            public string path;
            public long bytes;
            public string sha256;
            public string instanceId;
            public string artifactKind;
            public int referenceVersion;
            public long offset, firstLine, lastLine;
            public string recordId, recordType, suiteRunId, runId, executionCommit;
        }
        [Serializable] internal sealed class ArtifactSet
        {
            public bool pending;
            public string phase = "";
            public FileArtifact events;
            public FileArtifact summary;
            public FileArtifact[] attachments = Array.Empty<FileArtifact>();
        }
        [Serializable] internal sealed class StateResult
        {
            public bool ok = true;
            public bool started;
            public string code = "", message = "", currentMode = "", instanceId = "";
            public string runId, operationId, status, phase, error, detail, failureSignature;
            public bool terminal, cleanupPending;
            public float progress;
            public ArtifactSet artifacts;
            public FlowReportLogSummary logSummary;
            public FlowStepRun domain;
            public FlowStepReleaseProof releaseProof;
            public FlowStepDisposition disposition;
            public bool businessTerminal;
            public string outcome;
            // Empty outcomes retain unknown semantics for legacy runs; interpret success only with this contract.
            public string cleanupOutcome = "", reportOutcome = "";
            public string businessOutcome = "Unknown", evidenceOutcome = "Unknown";
            public string terminalCommitFailure = "", terminalPersistenceOutcome = "";
            public string[] unresolvedResources = Array.Empty<string>();
            public bool cleanupSucceeded;
            public FlowHandoffDiagnostic handoff;
        }
        private static FlowExecutorHostBinding s_executor;
        private static FlowExecutorHostBinding s_initializingExecutor;
        private static bool s_updateSubscribed;
        private static bool s_updating;
        private static FlowStepDiscovery s_registry, s_frozenRegistry;
        private static FlowFieldLimits s_catalogLimits, s_frozenLimits;
        internal static IFlowStepRegistry RegistryForLimits(FlowFieldLimits limits)
        {
            RequireMainThread();
            if (s_registry != null && s_catalogLimits.Matches(limits.StringLength, limits.ArrayItems)) return s_registry.CoreRegistry;
            if (s_frozenRegistry == null || !s_frozenLimits.Matches(limits.StringLength, limits.ArrayItems))
            {
                using (limits.Enter()) s_frozenRegistry = new FlowStepDiscovery();
                s_frozenLimits = limits;
            }
            return s_frozenRegistry.CoreRegistry;
        }
        private static string s_storePath = UPilotOutputPaths.Resolve(
            UPilotOutputPaths.FlowState + "/" + UPilotOutputPaths.Files.FlowCheckpoint, UPilotProjectConfig.ProjectRoot);
        private static string s_initializationError = "";
        private static Func<AdmissionObservation> s_readAdmission = ReadAdmission;
        [ThreadStatic] private static CallbackScope s_callback;
        private static readonly int MainThreadId = Thread.CurrentThread.ManagedThreadId;
        private readonly UPilotBridge _bridge;
        static FlowExecutionService()
        {
            _ = UPilotFlowProjectSettings.instance.RunnerPreparationTimeoutSeconds;
            UPilotOutputMaintenance.FlowProtectedPaths = ReadProtectedOutputPaths;
            // The service owns one Tick subscription only while executor work remains.
            AssemblyReloadEvents.beforeAssemblyReload += BeforeAssemblyReload;
            CompilationPipeline.compilationStarted += OnCompilationStarted;
            EditorApplication.quitting += BeforeEditorQuit;
            ScheduleInitialization();
        }
        private static string[] ReadProtectedOutputPaths()
        {
            var owner = s_executor;
            // During recovery, neither current references nor release facts are known yet.
            if (owner == null || owner.InitialRecoveryPending || !string.IsNullOrEmpty(owner.InitialRecoveryError))
                return new[] { UPilotOutputPaths.Resolve(UPilotOutputPaths.Root, UPilotProjectConfig.ProjectRoot) };
            var paths = new System.Collections.Generic.List<string>();
            var suite = owner.SuiteState;
            var run = owner.State;
            if (suite != null)
            {
                paths.Add(suite.reportDirectory);
                paths.AddRange((suite.artifacts ?? Array.Empty<FlowReportArtifact>()).Select(item => item.path));
                foreach (var row in suite.caseRuns ?? Array.Empty<FlowStepSuiteCaseResult>())
                    paths.AddRange((row.artifacts ?? Array.Empty<FlowReportArtifact>()).Select(item => item.path));
            }
            if (run != null)
            {
                paths.Add(run.reportDirectory);
                paths.AddRange((run.artifacts ?? Array.Empty<FlowReportArtifact>()).Select(item => item.path));
                paths.AddRange(run.registeredArtifacts.Select(item => item.path));
            }
            return paths.Where(path => !string.IsNullOrWhiteSpace(path)).Distinct().ToArray();
        }
        private static void ScheduleInitialization()
        {
            // delayCall requires Inspector updates and can remain queued indefinitely in a
            // background Editor. Initialization needs only the normal main-thread update pump.
            EditorApplication.update -= Initialize;
            EditorApplication.update += Initialize;
        }
        private static void Initialize()
        {
            // One attempt per scheduling: a failure remains observable, never retried every frame.
            EditorApplication.update -= Initialize;
            RequireMainThread();
            try { if (s_executor == null) CreateExecutor(true); }
            finally { RefreshUpdateSubscription(); }
        }
        private static void CreateExecutor(bool restoreStored)
        {
            FlowExecutorHostBinding executor = null;
            try
            {
                _ = ResetScope;
                executor = new FlowExecutorHostBinding(Registry, s_storePath, clock: s_clock.Now, gizmosAccess: new UnityFlowGizmosAccess(), useServiceLifetimeStorage: true);
                s_initializingExecutor = executor;
                // A Flow reset selects a new namespace; recovery never adopts revoked files.
                executor.BeginRestoreWithSuiteProbe();
                // Publish the owner while its read-only recovery is pending; admission observes
                // initialized=false until that original worker completes successfully.
                s_executor = executor;
                s_initializationError = "";
            }
            catch (Exception ex)
            {
                s_initializationError = "STEP_SERVICE_INITIALIZATION_FAILED: " + ex.Message;
                try { executor?.Dispose(); }
                catch (Exception disposeError) { s_initializationError += "; " + disposeError.Message; }
                throw;
            }
            finally { s_initializingExecutor = null; }
        }
        internal static void ResetActive()
        {
            RequireMainThread();
            RuntimeUiAutomationService.InterruptOwnedJobs();
            var previous = s_executor;
            s_executor = null;
            RefreshUpdateSubscription();
            var errors = new System.Collections.Generic.List<Exception>();
            try { previous?.Finish("Aborted", "SERVICE_HARD_STOP", "UPilot service lifetime ended."); }
            catch (Exception ex) { errors.Add(ex); }
            try { previous?.Dispose(); }
            catch (Exception ex) { errors.Add(ex); }
            // The same recovery slot selects storage for the new authoritative service lifetime.
            // Old finalization failures are diagnostic, not a prerequisite for rebuilding.
            try { CreateExecutor(false); }
            catch (Exception ex) { errors.Add(ex); }
            finally { RefreshUpdateSubscription(); }
            if (errors.Count > 0) throw new AggregateException("STEP_EXECUTOR_RESET_FAILED", errors);
        }
        private static void OnCompilationStarted(object context)
        {
            if (UPilotDiagnosticModuleService.IsCompilationContext(context)) return;
            // Restore callbacks can run before a newly constructed executor is published.
            try
            {
                if (s_callback?.TryInterruptForCompilation() == true) return;
                (s_initializingExecutor ?? s_executor)?.InterruptForCompilation();
            }
            finally { RefreshUpdateSubscription(); }
        }
        private static void BeforeAssemblyReload()
        {
            RuntimeUiAutomationService.InterruptOwnedJobs();
            EditorApplication.update -= Initialize;
            RemoveUpdateSubscription();
            s_executor?.Dispose(true);
        }
        private static void BeforeEditorQuit()
        {
            RuntimeUiAutomationService.InterruptOwnedJobs();
            EditorApplication.update -= Initialize;
            RemoveUpdateSubscription();
            s_executor?.Dispose();
        }
        internal static void WakeOriginalStorage(FlowExecutorHostBinding owner)
        {
            RequireMainThread();
            // A delayed old-host notification cannot tick a replacement executor.
            if (owner == null || !ReferenceEquals(owner, s_executor)) return;
            // A storage completion may run inside Project/Hierarchy GUI. Its Screen
            // belongs to that view. Leave the work to the existing update subscription.
            if (s_updateSubscribed && EditorApplication.isPlaying && !Application.isBatchMode)
            {
                if (Event.current != null) return;
                var size = Handles.GetMainGameViewSize();
                if (size.x > 0 && size.y > 0 &&
                    (Math.Abs(size.x - Screen.width) > 1 || Math.Abs(size.y - Screen.height) > 1)) return;
            }
            Update();
        }
        internal static bool DeferUpdateForModeTransition(UStatus status, bool playing, bool willPlay) =>
            playing != willPlay || status == UStatus.EnteringPlayMode || status == UStatus.ExitingPlayMode
            || UStatusService.IsReloading(status);
        private static void Update()
        {
            RequireMainThread();
            if (s_updating) return;
            // Mode effects are dispatched only after the original writer is quiescent.
            // Preserve that boundary until Unity finishes the transition: another poll
            // would create a new pending writer immediately before Domain Reload.
            // Native mismatch is a veto for the gap before the owner's next snapshot;
            // it cannot grant admission or replace the authoritative Editor state.
            bool transitioning = DeferUpdateForModeTransition(UStatusService.Current, EditorApplication.isPlaying,
                    EditorApplication.isPlayingOrWillChangePlaymode);
            s_updating = true;
            using var profile = ProfileFlowUpdate.Auto();
            try
            {
                if (transitioning) { s_executor?.ObserveDeadlines(); return; }
                using (FlowServiceBinding.RequireService<CodingRiver.UPilot.Flow.IFlowFixtureInvocationServices>().SuppressInvocation())
                { RuntimeUiAutomationService.TickOwnedJobs(); s_executor?.Tick(); }
                // A source batch remains busy between its immutable suites. Publish each completed
                // suite before Core adopts the next, including when no Runner window is open.
                PublishCompletedRunForPresentation();
            }
            finally { s_updating = false; PublishDeadlineSnapshot(); RefreshUpdateSubscription(); }
        }
        private static void RefreshUpdateSubscription()
        {
            RequireMainThread();
            PublishDeadlineSnapshot();
            // History reads and revoked worker receipts still need pumping after logical execution ends.
            if (s_executor?.RequiresTick != true)
            {
                RemoveUpdateSubscription();
                PublishCompletedRunForPresentation();
                return;
            }
            if (s_updateSubscribed) return;
            EditorApplication.update += Update;
            s_updateSubscribed = true;
        }
        private static void PublishCompletedRunForPresentation()
        {
            try
            {
                PublishRunSessionForPresentation();
                if (RunCompletedForPresentation == null || s_executor == null) return;
                var suite = (s_executor.CoreExecutor as IFlowSuiteIdentitySource)?.ReadSuiteIdentity()
                    ?? s_executor.SuiteState;
                if (suite?.terminal != true || suite.finishedAtUtcMs <= 0) return;
                string key = suite.serviceLifecycleId + ":" + suite.operationId + ":" + suite.suiteRunId;
                if (key == s_publishedPresentationRun) return;
                s_publishedPresentationRun = key;
                // One post-commit observation, including when no Runner window is open.
                // Subscribers cannot affect execution, cleanup, admission or update subscription.
                var snapshot = GetCurrentSnapshot();
                foreach (Action<CurrentSnapshot> observer in RunCompletedForPresentation.GetInvocationList())
                    try { observer(snapshot); }
                    catch (Exception error) { ReportFlowPresentationFailure("FlowRunner.LastRun", "通知最近运行摘要，suiteRunId=" + suite.suiteRunId, error); }
            }
            catch (Exception error) { ReportFlowPresentationFailure("FlowRunner.LastRun", "读取任务结束摘要通知", error); }
        }
        private static void PublishRunSessionForPresentation()
        {
            if (RunSessionForPresentation == null || s_executor == null) return;
            var suite = (s_executor.CoreExecutor as IFlowSuiteIdentitySource)?.ReadSuiteIdentity();
            var batch = s_executor.CoreExecutor as IFlowSourceBatchExecutor;
            string stamp = batch?.SourceBatchPresentationRevision + ":" + suite?.operationId + ":" + suite?.suiteRunId + ":" + suite?.terminal;
            if (ReferenceEquals(s_presentationExecutor, s_executor) && stamp == s_publishedSessionPresentation) return;
            s_presentationExecutor = s_executor; s_publishedSessionPresentation = stamp;
            var snapshot = GetCurrentSnapshot();
            foreach (Action<CurrentSnapshot> observer in RunSessionForPresentation.GetInvocationList())
                try { observer(snapshot); }
                catch (Exception error) { ReportFlowPresentationFailure("FlowRunner.Session", "通知运行清单快照", error); }
        }
        private static void RemoveUpdateSubscription()
        {
            EditorApplication.update -= Update;
            s_updateSubscribed = false;
        }
        private static FlowStepDiscovery Registry
        {
            get
            {
                RequireMainThread();
                var settings = UPilotFlowProjectSettings.instance;
                if (s_registry == null || !s_catalogLimits.Matches(settings.DefaultStringLength, settings.DefaultArrayItems))
                {
                    var limits = new FlowFieldLimits(settings.DefaultStringLength, settings.DefaultArrayItems);
                    using (limits.Enter()) s_registry = new FlowStepDiscovery();
                    s_catalogLimits = limits;
                }
                return s_registry;
            }
        }
        internal static void RequireMainThread()
        {
            if (Thread.CurrentThread.ManagedThreadId != MainThreadId)
                throw new InvalidOperationException("STEP_MAIN_THREAD_REQUIRED");
        }
        // Fixed names; this existing callback scope never crosses an await or an Editor update.
        private static Unity.Profiling.ProfilerMarker StepProfileMarker(string purpose) => purpose switch
        {
            "Execute" => ProfileStepExecute,
            "Poll" => ProfileStepPoll,
            "Cleanup" => ProfileStepCleanup,
            "Restore" => ProfileStepRestore,
            "Cancel" => ProfileStepCancel,
            "Validate" => ProfileStepValidate,
            "CommittedPhase" => ProfileStepCommittedPhase,
            "ObservedPhaseEffect" => ProfileStepObservedPhaseEffect,
            "PlanNextPhase" => ProfileStepPlanNextPhase,
            "GetError" => ProfileStepGetError,
            _ => ProfileStepOther,
        };

        internal sealed class CallbackScope : IDisposable
        {
            internal readonly CodingRiver.UPilot.Flow.IFlowExecutor Executor;
            internal readonly bool Writable;
            private readonly Action _onCompilationStarted;
            private readonly Unity.Profiling.ProfilerMarker.AutoScope _profile;
            private readonly bool _profiled;
            private bool _disposed;
            internal CallbackScope(CodingRiver.UPilot.Flow.IFlowExecutor executor, bool writable, Action onCompilationStarted,
                string profilePurpose)
            {
                Executor = executor; Writable = writable; _onCompilationStarted = onCompilationStarted;
                _profiled = profilePurpose != null;
                if (_profiled) _profile = StepProfileMarker(profilePurpose).Auto();
            }
            internal bool TryInterruptForCompilation()
            {
                if (!ReferenceEquals(s_callback, this) || _onCompilationStarted == null) return false;
                _onCompilationStarted();
                return true;
            }
            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                s_callback = null;
                if (_profiled) _profile.Dispose();
            }
        }
        internal static CallbackScope EnterCallback(FlowExecutorHostBinding executor, bool writable) =>
            EnterCoreCallback(executor?.CoreExecutor, writable, executor == null ? null : () => executor.InterruptForCompilation());
        internal static CallbackScope EnterCoreCallback(CodingRiver.UPilot.Flow.IFlowExecutor executor, bool writable,
            Action onCompilationStarted = null, string profilePurpose = null)
        {
            RequireMainThread();
            if (s_callback != null) throw new InvalidOperationException("STEP_CALLBACK_REENTRANT");
            PublishDeadlineSnapshot(executor);
            return s_callback = new CallbackScope(executor, writable, onCompilationStarted, profilePurpose);
        }
        private static CodingRiver.UPilot.Flow.IFlowExecutor WritableExecutor()
        {
            RequireMainThread();
            if (s_callback == null || !s_callback.Writable || s_callback.Executor == null)
                throw new InvalidOperationException("STEP_CHECKPOINT_WRITE_FORBIDDEN");
            return s_callback.Executor;
        }
        internal static bool IsAcceptedCallback => s_callback?.Executor is CodingRiver.UPilot.Flow.IFlowV2Executor v2 && v2.IsV2Execution;
        internal static CodingRiver.UPilot.Flow.FlowPhaseRequestReceipt RequestPhase(string runId, string instanceId,
            CodingRiver.UPilot.Flow.FlowPhaseRequest request)
        {
            var executor = WritableExecutor();
            if (!(executor is CodingRiver.UPilot.Flow.IFlowV2Executor v2) || !v2.IsV2Execution)
                throw new InvalidOperationException("FLOW_PHASE_EXECUTION_REQUIRED");
            return v2.RequestPhase(runId, instanceId, request);
        }
        internal static string CallbackOperationId => s_callback?.Executor?.OperationId ?? "";
        internal static IFlowCallbackDiagnosticContext DiagnosticContext(string operationId)
        {
            if (operationId == null || operationId == CallbackOperationId)
                return s_callback?.Executor as IFlowCallbackDiagnosticContext;
            var owner = s_executor?.CoreExecutor;
            return !string.IsNullOrEmpty(operationId) && owner?.OperationId == operationId ? owner as IFlowCallbackDiagnosticContext : null;
        }
        /// <summary>The active item's original execution deadline, or zero outside a callback.</summary>
        internal static CodingRiver.UPilot.Flow.FlowResourceRequestReceipt RequestResource(string runId, string instanceId,
            CodingRiver.UPilot.Flow.FlowNativeResourceKind kind, string key, string payloadJson)
        {
            if (!(WritableExecutor() is CodingRiver.UPilot.Flow.IFlowV2Executor executor) || !executor.IsV2Execution)
                throw new InvalidOperationException("FLOW_V2_RESOURCE_OWNER_REQUIRED");
            return executor.RequestResource(runId, instanceId, kind, key, payloadJson);
        }
        internal static CodingRiver.UPilot.Flow.FlowResourceRequestReceipt RequestResourceOperation(string runId, string instanceId,
            string resourceId, CodingRiver.UPilot.Flow.FlowNativeResourceOperation operation)
        {
            if (!(WritableExecutor() is CodingRiver.UPilot.Flow.IFlowV2Executor executor) || !executor.IsV2Execution)
                throw new InvalidOperationException("FLOW_V2_RESOURCE_OWNER_REQUIRED");
            return executor.RequestResourceOperation(runId, instanceId, resourceId, operation);
        }
        internal static CodingRiver.UPilot.Flow.FlowNativeResourceObservation ObserveResource(string runId, string instanceId, string resourceId)
        {
            RequireMainThread();
            if (!(s_callback?.Executor is CodingRiver.UPilot.Flow.IFlowV2Executor executor) || !executor.IsV2Execution)
                throw new InvalidOperationException("FLOW_V2_RESOURCE_OWNER_REQUIRED");
            return executor.ObserveResource(runId, instanceId, resourceId);
        }
        public static long CallbackExecutionDeadlineUtcMs => s_callback?.Executor?.ExecutionDeadlineUtcMs ?? 0;
        internal static void StartRunCapture(string runId, string instanceId) =>
            WritableExecutor().StartRunCapture(runId, instanceId);
        internal static void ObserveRunCapture(string runId, string instanceId)
        {
            RequireMainThread();
            if (IsAcceptedCallback) { s_callback.Executor.ObserveRunCapture(runId, instanceId); return; }
            WritableExecutor().ObserveRunCapture(runId, instanceId);
        }
        public static string BeginSnapshotJson(string runId, string instanceId, string evidenceKey, string arguments) =>
            WritableExecutor().Snapshot(runId, instanceId, evidenceKey, arguments, false);
        public static string PollSnapshotJson(string runId, string instanceId, string evidenceKey)
        {
            RequireMainThread();
            if (s_callback?.Executor == null) throw new InvalidOperationException("STEP_CALLBACK_REQUIRED");
            // Observe the original resource. The core verifies the active occurrence;
            // only Begin/Cancel require writable callbacks and may propose resource work.
            return s_callback.Executor.Snapshot(runId, instanceId, evidenceKey, null, false);
        }
        public static string CancelSnapshotJson(string runId, string instanceId, string evidenceKey) =>
            WritableExecutor().Snapshot(runId, instanceId, evidenceKey, null, true);
        public static string SnapshotErrorJson(string runId, string instanceId, string evidenceKey)
        {
            RequireMainThread();
            if (s_callback?.Executor == null) throw new InvalidOperationException("STEP_CALLBACK_REQUIRED");
            return s_callback.Executor.SnapshotError(runId, instanceId, evidenceKey);
        }
        /// <summary>Durably replace the active item's JSON object inside a writable lifecycle callback.</summary>
        public static void SaveCheckpoint(string runId, string instanceId, string checkpointJson) =>
            WritableExecutor().SaveCheckpoint(runId, instanceId, checkpointJson);
        /// <summary>Durably replace one run-shared key, without replacing any other project's values.</summary>
        public static void SaveSharedValue(string runId, string instanceId, string key, string valueJson) =>
            WritableExecutor().SaveSharedValue(runId, instanceId, key, valueJson);
        public static void PublishOutput(string runId, string instanceId, string key, string valueJson) =>
            WritableExecutor().PublishOutput(runId, instanceId, key, valueJson);
        /// <summary>Durably register an immutable project file during the current writable Step callback.</summary>
        public static void RegisterArtifact(string runId, string instanceId, string kind, string path) =>
            WritableExecutor().RegisterArtifact(runId, instanceId, kind, path);
        /// <summary>安全写入并持久登记文本附件；项目负责内容的结构与序列化。</summary>
        public static string WriteTextArtifact(string runId, string instanceId, string kind, string fileName, string content) =>
            WritableExecutor().WriteTextArtifact(runId, instanceId, kind, fileName, content);
        /// <summary>Validate one JSON value before publishing the original UTF-8 text.</summary>
        public static string WriteJsonArtifact(string runId, string instanceId, string kind, string fileName, string rawJson) =>
            WritableExecutor().WriteJsonArtifact(runId, instanceId, kind, fileName, rawJson);
        /// <summary>Read-only discovered directory, including registration diagnostics.</summary>
        public static string CatalogJson()
        {
            var registry = Registry;
            return JsonUtility.ToJson(new CatalogResult { steps = registry.Catalog(),
                diagnostics = System.Linq.Enumerable.ToArray(registry.Diagnostics) });
        }
        internal static bool IsNewRunAction(string action) => action == "start" || action == "validate";
        private static AdmissionObservation ReadAdmission()
        {
            var context = UPilotBridge.Instance.GetEditorExecutionContext("automation.flow.admission", out var compile);
            var unity = context.uStatusSnapshot;
            UPilotEditorExtensions.TryGetBlockingWork(out var extensionBlockReason);
            // Use the same detached status and cycle that supplied the admission decision.
            if (!context.authoritative || context.isStale) unity.status = UStatus.Unknown;
            return new AdmissionObservation {
                context = context, compile = compile, extensionBlockReason = extensionBlockReason,
                currentMode = UPilotPlayModeCompilePolicy.ReadCompileMode(unity),
                isCompiling = UStatusService.IsCompiling(unity.status), isUpdating = unity.isUpdating,
                executor = GetAdmissionSnapshot(), lifecycle = UPilotMcpServerManager.Instance.LifecycleSnapshot,
            };
        }
        internal static string CheckExecutorAdmission(CodingRiver.UPilot.Flow.IFlowExecutor executor, FlowStepPlan plan)
        {
            RequireMainThread();
            var result = CheckAdmission(plan, s_readAdmission(), ReferenceEquals(executor, s_executor?.CoreExecutor));
            return result.ok ? null : result.code;
        }
        internal static string CheckAcceptedPlanAdmission(CodingRiver.UPilot.Flow.IFlowExecutor executor, CodingRiver.UPilot.Flow.FlowPlan plan)
        {
            var result = CheckAcceptedPlanAdmissionResult(executor, plan);
            return result.ok ? null : result.code;
        }
        internal static AdmissionResult CheckAcceptedPlanAdmissionResult(CodingRiver.UPilot.Flow.IFlowExecutor executor, CodingRiver.UPilot.Flow.FlowPlan plan)
        {
            RequireMainThread();
            return CheckAcceptedPlanAdmissionResult(plan, s_readAdmission(),
                ReferenceEquals(executor, s_executor?.CoreExecutor), UPilotServiceLifetime.Id);
        }
        internal static string CheckAcceptedPlanAdmission(CodingRiver.UPilot.Flow.FlowPlan plan,
            AdmissionObservation observation, bool ownsExecutor, string expectedServiceLifetime)
        {
            var result = CheckAcceptedPlanAdmissionResult(plan, observation, ownsExecutor, expectedServiceLifetime);
            return result.ok ? null : result.code;
        }
        internal static AdmissionResult CheckAcceptedPlanAdmissionResult(CodingRiver.UPilot.Flow.FlowPlan plan,
            AdmissionObservation observation, bool ownsExecutor, string expectedServiceLifetime)
        {
            if (plan == null) return new AdmissionResult { ok = false, code = "FLOW_ACCEPTED_PLAN_REQUIRED", message = "FLOW_ACCEPTED_PLAN_REQUIRED" };
            var result = CheckEditorAdmission(observation);
            if (!result.ok) return result;
            AdmissionResult Reject(string code)
            { result.ok = false; result.code = code; result.message = code; return result; }
            string lifecycleRejection = CheckAcceptedLifecycleAdmission(observation, expectedServiceLifetime);
            if (lifecycleRejection != null) return Reject(lifecycleRejection);
            var initialization = CheckInitializationAdmission(observation.executor);
            if (initialization != null) { initialization.currentMode = result.currentMode; return initialization; }
            if (observation.executor.busy && !ownsExecutor) return Reject("STEP_EXECUTOR_BUSY");
            // editorModes constrains Start. The exact accepted owner may have changed
            // mode through an explicit Step; action admission still checks each Step.
            var accepted = ownsExecutor ? observation.executor.suite : null;
            if (accepted != null && !accepted.terminal && accepted.planHash == plan.PlanHash
                && accepted.serviceLifecycleId == expectedServiceLifetime) return result;
            if (!string.IsNullOrEmpty(observation.extensionBlockReason))
            { var blocked = Reject("STEP_EDITOR_EXTENSION_BUSY"); blocked.message = observation.extensionBlockReason; return blocked; }
            var requirements = FlowStepJsonCodec.ParseObject(plan.RequirementsJson);
            var mode = observation.currentMode == "edit" ? "EditMode" : observation.currentMode == "pause" ? "Paused" : "PlayMode";
            var modes = requirements.Element("editorModes");
            if (modes == null || !modes.Elements().Any(item => item.Value == mode)) return Reject("STEP_MODE_NOT_SUPPORTED");
            return result;
        }
        internal static string CheckAcceptedObservationAdmission(CodingRiver.UPilot.Flow.IFlowExecutor executor, CodingRiver.UPilot.Flow.FlowPlan plan)
        {
            RequireMainThread();
            if (plan == null) return "FLOW_ACCEPTED_PLAN_REQUIRED";
            var observation = s_readAdmission();
            string rejection = CheckAcceptedLifecycleAdmission(observation, UPilotServiceLifetime.Id);
            if (rejection != null) return rejection;
            return CheckAcceptedObservationFacts(executor, observation);
        }
        // The restore and ordinary observation paths consume the same single captured observation.
        private static string CheckAcceptedObservationFacts(CodingRiver.UPilot.Flow.IFlowExecutor executor, AdmissionObservation observation)
        {
            var context = observation?.context;
            if (context == null || !context.connected || !context.authoritative || context.isStale)
                return "STEP_EDITOR_STATE_UNAVAILABLE";
            if ((context.uStatusSnapshot != null ? context.uStatusSnapshot.status == UStatus.Unknown :
                    !new[] { "idle", "completed", "failed", "queued", "compiling", "compiler_finished", "domain_reload", "verifying" }.Contains(context.compilePhase))
                || !new[] { "edit", "play", "pause", "enteringPlay", "exitingPlay" }.Contains(observation.currentMode))
                return "STEP_EDITOR_STATE_UNAVAILABLE";
            if (!ReferenceEquals(executor, s_executor?.CoreExecutor) && observation.executor?.busy == true)
                return "STEP_EXECUTOR_BUSY";
            return null;
        }
        internal static string CheckAcceptedRestoreAdmission(CodingRiver.UPilot.Flow.IFlowExecutor executor,
            CodingRiver.UPilot.Flow.FlowPlan plan, string expectedServiceLifetime, out bool pending)
        {
            RequireMainThread();
            pending = false;
            if (plan == null) return "FLOW_ACCEPTED_PLAN_REQUIRED";
            var observation = s_readAdmission();
            return CheckAcceptedRestoreObservationAdmission(executor, observation, expectedServiceLifetime, out pending);
        }
        internal static string CheckAcceptedRestoreObservationAdmission(CodingRiver.UPilot.Flow.IFlowExecutor executor,
            AdmissionObservation observation, string expectedServiceLifetime, out bool pending)
        {
            string rejection = CheckAcceptedRestoreLifecycleAdmission(observation, expectedServiceLifetime, out pending);
            if (rejection != null) return rejection;
            // A known other owner is a refusal even when the Editor snapshot is not yet available.
            if (!ReferenceEquals(executor, s_executor?.CoreExecutor) && observation?.executor?.busy == true)
            { pending = false; return "STEP_EXECUTOR_BUSY"; }
            if (pending) return null;
            rejection = CheckAcceptedObservationFacts(executor, observation);
            // Bootstrap Ready may precede the first fresh Editor snapshot after Domain Reload.
            // Missing task evidence waits within this same restore slot, never as a global substate.
            if (rejection == "STEP_EDITOR_STATE_UNAVAILABLE") { pending = true; return null; }
            return rejection;
        }
        // No new global states: pending is a coarse read-only grouping of the owner's actual
        // active Reconnect states. Stop/Restart, terminal operations and missing evidence refuse.
        internal static string CheckAcceptedRestoreLifecycleAdmission(AdmissionObservation observation,
            string expectedServiceLifetime, out bool pending)
        {
            pending = false;
            var lifecycle = observation?.lifecycle;
            if (lifecycle == null || string.IsNullOrEmpty(lifecycle.ServiceLifetime)) return "FLOW_SERVICE_NOT_READY";
            if (string.IsNullOrEmpty(expectedServiceLifetime) || lifecycle.ServiceLifetime != expectedServiceLifetime)
                return "FLOW_SERVICE_LIFETIME_CHANGED";
            if (lifecycle.IsReady) return null;
            if (lifecycle.Operation?.Active == true
                && lifecycle.Operation.Kind == CodingRiver.UPilot.Lifecycle.LifecycleOperationKind.Reconnect
                && lifecycle.RemainingMs > 0
                && new[] { CodingRiver.UPilot.Lifecycle.LifecycleState.Preparing,
                    CodingRiver.UPilot.Lifecycle.LifecycleState.Connecting,
                    CodingRiver.UPilot.Lifecycle.LifecycleState.Authenticating,
                    CodingRiver.UPilot.Lifecycle.LifecycleState.Synchronizing }.Contains(lifecycle.State))
            { pending = true; return null; }
            return "FLOW_SERVICE_NOT_READY";
        }
        internal static string CheckAcceptedActionAdmission(CodingRiver.UPilot.Flow.FlowAction action,
            CodingRiver.UPilot.Flow.FlowStepMetadata metadata, bool restoring)
        {
            RequireMainThread();
            return CheckAcceptedActionAdmission(action, metadata, restoring, s_readAdmission(), UPilotServiceLifetime.Id);
        }
        internal static string CheckAcceptedActionAdmission(CodingRiver.UPilot.Flow.FlowAction action,
            CodingRiver.UPilot.Flow.FlowStepMetadata metadata, bool restoring, AdmissionObservation observation,
            string expectedServiceLifetime)
        {
            if (action == null) return "FLOW_ACCEPTED_ACTION_REQUIRED";
            var result = CheckEditorAdmission(observation);
            if (!result.ok) return result.code;
            string lifecycleRejection = CheckAcceptedLifecycleAdmission(observation, expectedServiceLifetime);
            if (lifecycleRejection != null) return lifecycleRejection;
            if (!restoring)
            {
                var initialization = CheckInitializationAdmission(observation.executor);
                if (initialization != null) return initialization.code;
            }
            if (metadata?.allowedModes?.Length > 0 && !metadata.allowedModes.Contains(observation.currentMode)) return "STEP_MODE_NOT_SUPPORTED";
            if ((action.StepId == "upilot.open_scene" || action.StepId == "upilot.enter_play_mode"
                && !string.IsNullOrEmpty(FlowSchemaApi.Property(FlowStepJsonCodec.ParseObject(action.ArgumentsJson), "scenePath")?.Value))
                && observation.currentMode != "edit") return "STEP_EDIT_MODE_REQUIRED";
            return null;
        }
        internal static string CheckAcceptedLifecycleAdmission(AdmissionObservation observation, string expectedServiceLifetime)
        {
            var lifecycle = observation?.lifecycle;
            if (lifecycle == null || !lifecycle.IsReady || string.IsNullOrEmpty(lifecycle.ServiceLifetime))
                return "FLOW_SERVICE_NOT_READY";
            if (string.IsNullOrEmpty(expectedServiceLifetime) || lifecycle.ServiceLifetime != expectedServiceLifetime)
                return "FLOW_SERVICE_LIFETIME_CHANGED";
            return null;
        }
        private static bool IsAdmissionRejectionCode(string code) => code == "STEP_EDITOR_STATE_UNAVAILABLE"
            || code == "STEP_EDITOR_COMPILING" || code == "STEP_EDITOR_COMPILE_FAILED" || code == "STEP_EDITOR_UPDATING"
            || code == "STEP_MODE_TRANSITION_BUSY" || code == "STEP_SERVICE_INITIALIZING"
            || code == "STEP_SERVICE_INITIALIZATION_FAILED" || code == "FLOW_STORAGE_RECOVERY_UNVERIFIED"
            || code == "FLOW_V2_RESTORE_UNVERIFIED"
            || code == "STEP_EXECUTOR_BUSY" || code == "STEP_EDITOR_EXTENSION_BUSY" || code == "STEP_EDIT_MODE_REQUIRED";
        private static AdmissionResult CheckInitializationAdmission(CurrentSnapshot executor)
        {
            if (executor?.initialized == true) return null;
            string error = executor?.error;
            if (string.IsNullOrEmpty(error) || error == "STEP_SERVICE_INITIALIZING")
                return new AdmissionResult { ok = false, code = "STEP_SERVICE_INITIALIZING",
                    message = "Wait for the Flow executor to finish initializing." };
            // A failed restore is terminal for this owner, not another pending initialization.
            // Preserve its stable code and full detail without advancing or repairing the owner.
            int separator = error.IndexOf(':');
            return new AdmissionResult { ok = false, code = separator < 0 ? error : error.Substring(0, separator),
                message = error + ". Inspect the original failure evidence and explicitly restart UPilot before new work." };
        }
        [Serializable] private sealed class EditorAdmissionDiagnostic
        {
            public string reason, source, sessionId, snapshotId, producerEpoch, uStatus;
            public long capturedAtUtcMs, contextUpdatedAt, contextAgeMs, mainThreadPumpAgeMs, sequence;
            public bool contextPresent, connected, authoritative, isStale;
            public string currentMode, contextMode, compilePhase, compileOperationId, writeBatchId, blockedReason, compileEvidenceUnavailableReason;
            public bool observedIsCompiling, observedIsUpdating, contextIsCompiling, contextIsUpdating, verificationPending;
        }
        // Only the observation that made the decision is serialized. Do not query again
        // after rejection: a later healthy snapshot would erase the original cause.
        private static string EditorAdmissionDetail(AdmissionObservation observation, string reason)
        {
            var context = observation?.context;
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            return JsonUtility.ToJson(new EditorAdmissionDiagnostic {
                reason = reason, capturedAtUtcMs = now, contextPresent = context != null,
                uStatus = (context?.uStatusSnapshot?.status ?? UStatus.Unknown).ToString(),
                source = context?.source ?? "", sessionId = context?.sessionId ?? "",
                snapshotId = context?.snapshotId ?? "", producerEpoch = context?.producerEpoch ?? "", sequence = context?.sequence ?? 0,
                contextUpdatedAt = context?.contextUpdatedAt ?? 0,
                contextAgeMs = context?.contextUpdatedAt > 0 ? now - context.contextUpdatedAt : -1,
                mainThreadPumpAgeMs = context?.lastMainThreadPumpAt > 0 ? now - context.lastMainThreadPumpAt : -1,
                connected = context?.connected == true, authoritative = context?.authoritative == true, isStale = context?.isStale == true,
                currentMode = observation?.currentMode ?? "unknown", contextMode = context?.playModeState ?? "unknown",
                compilePhase = context?.compilePhase ?? "unknown", compileOperationId = context?.compileOperationId ?? "",
                writeBatchId = context?.writeBatchId ?? "", blockedReason = context?.blockedReason ?? "",
                compileEvidenceUnavailableReason = context?.compileEvidenceUnavailableReason ?? "",
                observedIsCompiling = observation?.isCompiling == true, observedIsUpdating = observation?.isUpdating == true,
                contextIsCompiling = context?.isCompiling == true, contextIsUpdating = context?.isUpdating == true,
                verificationPending = context?.verificationPending == true
            });
        }
        // Main-thread facts are gathered once above; the shared decision has no Editor mutations or lifecycle calls.
        private static AdmissionResult CheckEditorAdmission(AdmissionObservation observation)
        {
            var result = new AdmissionResult { currentMode = observation?.currentMode ?? "unknown" };
            AdmissionResult Reject(string code, string reason, string message)
            {
                result.ok = false; result.code = code;
                result.message = message + " editorState=" + EditorAdmissionDetail(observation, reason);
                return result;
            }
            var context = observation?.context;
            if (context == null)
                return Reject("STEP_EDITOR_STATE_UNAVAILABLE", "context_missing", "The authoritative Editor context is missing.");
            if (!context.connected)
                return Reject("STEP_EDITOR_STATE_UNAVAILABLE", "disconnected", "The Editor context does not confirm a connected Bridge.");
            if (!context.authoritative)
                return Reject("STEP_EDITOR_STATE_UNAVAILABLE", "not_authoritative", "Wait for a fresh authoritative Editor state before starting a Step plan.");
            if (context.isStale)
                return Reject("STEP_EDITOR_STATE_UNAVAILABLE", "context_stale", "Wait for a fresh authoritative Editor state; the captured context is stale.");
            if (context.uStatusSnapshot != null)
            {
                var status = context.uStatusSnapshot.status;
                var activity = UStatusService.Activity(status);
                if (!FlowRuntimeState.Evaluate(status))
                {
                    string code = activity == "updating" ? "STEP_EDITOR_UPDATING" :
                        activity == "failed" ? "STEP_EDITOR_COMPILE_FAILED" :
                        activity == "compiling" || activity == "reload_pending"
                            ? "STEP_EDITOR_COMPILING" : status == UStatus.EnteringPlayMode || status == UStatus.ExitingPlayMode
                            ? "STEP_MODE_TRANSITION_BUSY" : "STEP_EDITOR_STATE_UNAVAILABLE";
                    if (code == FlowSourceCompileDiagnostic.FailureCode) result.compileRefusal = observation;
                    return Reject(code, UPilotEditorAdmission.BlockReason(status), UStatusService.Describe(status));
                }
            }
            else
            {
                return Reject("STEP_EDITOR_STATE_UNAVAILABLE", "unity_status_missing", "Wait for the authoritative UStatus snapshot before advancing Flow.");
            }
            string mode = result.currentMode;
            if (mode == "enteringPlay" || mode == "exitingPlay"
                || context.playModeState == "enteringPlay" || context.playModeState == "exitingPlay")
                return Reject("STEP_MODE_TRANSITION_BUSY", "mode_transition", "Wait for the current mode transition to reach a stable Editor mode.");
            if ((mode != "edit" && mode != "play" && mode != "pause")
                || context.playModeState != mode)
                return Reject("STEP_EDITOR_STATE_UNAVAILABLE", "mode_mismatch", "Wait for matching authoritative stable Editor mode observations.");
            return result;
        }
        internal static AdmissionResult CheckAdmission(FlowStepPlan plan, AdmissionObservation observation, bool ignoreOwnedExecutor = false)
        {
            var result = CheckEditorAdmission(observation);
            if (!result.ok) return result;
            AdmissionResult Reject(string code, string message, string instanceId = "")
            {
                result.ok = false; result.code = code; result.message = message; result.instanceId = instanceId;
                return result;
            }
            var initialization = CheckInitializationAdmission(observation.executor);
            if (initialization != null) return Reject(initialization.code, initialization.message);
            if (observation.executor.busy && !ignoreOwnedExecutor)
                return Reject("STEP_EXECUTOR_BUSY", "The current Step task or its bounded framework cleanup is still active.");
            if ((!ignoreOwnedExecutor || !observation.executor.busy) && !string.IsNullOrEmpty(observation.extensionBlockReason))
                return Reject("STEP_EDITOR_EXTENSION_BUSY", observation.extensionBlockReason);
            return CheckPlanModeAdmission(plan, result);
        }
        private static AdmissionResult CheckPlanModeAdmission(FlowStepPlan plan, AdmissionResult result)
        {
            AdmissionResult Reject(string code, string message, string instanceId = "")
            {
                result.ok = false; result.code = code; result.message = message; result.instanceId = instanceId;
                return result;
            }
            string mode = result.currentMode;
            foreach (var item in plan.steps)
            {
                if (item.phase != "Normal") break;
                if (item.stepId == "upilot.console_capture_start" || item.stepId == "upilot.wait_seconds") continue;
                if (item.stepId == "upilot.enter_edit_mode") break;
                if (item.stepId == "upilot.open_scene"
                    || item.stepId == "upilot.enter_play_mode" && item.arguments != "")
                {
                    if (mode != "edit") return Reject("STEP_EDIT_MODE_REQUIRED",
                        "Step " + item.instanceId + " requires EditMode. Add an explicit upilot.enter_edit_mode before this step.", item.instanceId);
                    if (item.stepId == "upilot.open_scene") continue;
                }
                // Explicit play transitions control subsequent mode; custom/Snapshot steps retain their own runtime checks.
                break;
            }
            return result;
        }
        private static StateResult RejectedStart(AdmissionResult rejection, string operationId, Exception exception = null)
        {
            Logger.ReportFailure("STEP", rejection.code + " operationId=" + operationId + " " + rejection.message,
                exception, scope: operationId ?? "", terminal: true);
            return new StateResult { ok = false, started = false, operationId = operationId,
                code = rejection.code, message = rejection.message, currentMode = rejection.currentMode,
                instanceId = rejection.instanceId, error = rejection.code, detail = rejection.message,
                handoff = rejection.handoff?.DetachedCopy() };
        }
        private static FlowStepRun State(string runId)
        {
            RequireMainThread();
            return ReadState(s_executor, runId);
        }
        internal static FlowStepRun ReadState(FlowExecutorHostBinding executor, string runId, string operationId = null)
        {
            // Observation must not initialize/restore the executor or advance a lifecycle callback.
            if (executor == null) throw new InvalidOperationException("STEP_SERVICE_INITIALIZING");
            var state = executor.State;
            if (state?.runId != runId || !string.IsNullOrEmpty(state?.disposition?.requestId))
            {
                try { state = executor.Historical(runId, operationId); }
                finally { if (ReferenceEquals(executor, s_executor)) RefreshUpdateSubscription(); }
            }
            if (state == null || string.IsNullOrEmpty(runId) || state.runId != runId
                || (operationId != null && state.operationId != operationId))
                throw new InvalidOperationException("STEP_RUN_IDENTITY_MISMATCH");
            return state;
        }
        [Serializable] internal sealed class CurrentSnapshot
        {
            public bool initialized, busy, hasResettableWork;
            public long observedAtUtcMs;
            public FlowResetSnapshot flowReset;
            // A run request is preparing, awaiting acceptance, or completing without a current Case to follow.
            public bool requestPending;
            // Flow 测试框架的执行器状态错误（初始化、恢复、存储提交或收尾），不表示普通测试用例失败。
            // 执行器尚未建立时，也可能为 STEP_SERVICE_INITIALIZING 状态标记。
            public string error = "";
            public FlowExecutorFailureSnapshot failure;
            public FlowStepRun run;
            public FlowStepSuiteRun suite;
            public FlowSourceBatchCheckpoint sourceBatch;
            public FlowResponsibilitySnapshot responsibility;
            [NonSerialized] public FlowControlSnapshot control;
            public FlowPlan acceptedPlan;
            public long executionDeadlineUtcMs;
            public System.Collections.Generic.IReadOnlyList<FlowOccurrenceSnapshot> occurrences;
        }
        internal static CurrentSnapshot GetCurrentSnapshot() => GetRunnerAdmissionSnapshot(null);
        internal static CurrentSnapshot GetRunnerAdmissionSnapshot(string ownPendingId)
        {
            RequireMainThread();
            var snapshot = ObserveCurrent(s_executor);
            snapshot.observedAtUtcMs = ClockNow;
            snapshot.flowReset = ObserveResetBoundary();
            if (!snapshot.initialized && !string.IsNullOrEmpty(s_initializationError))
                snapshot.error = s_initializationError;
            snapshot.requestPending |= !snapshot.busy && s_resetScope?.PendingCount > 0
                && (ownPendingId == null || s_resetScope.PendingIds.Any(id => id != ownPendingId));
            snapshot.busy |= snapshot.requestPending;
            snapshot.hasResettableWork = HasResettableFlowWork;
            return snapshot;
        }
        private static CurrentSnapshot GetAdmissionSnapshot()
            => ObserveAdmission(s_executor?.CoreExecutor, s_initializationError);
        // Admission runs on every owner callback. Read fresh owner facts without materializing
        // Case records, outputs, occurrence history or UI diagnostics that no admission gate uses.
        internal static CurrentSnapshot ObserveAdmission(IFlowExecutor executor, string initializationError)
        {
            var snapshot = executor == null ? new CurrentSnapshot { error = "STEP_SERVICE_INITIALIZING" }
                : new CurrentSnapshot {
                    initialized = !executor.InitialRecoveryPending && string.IsNullOrEmpty(executor.InitialRecoveryError),
                    error = executor.InitialRecoveryError, busy = executor.Busy,
                    // Fresh scalar owner identity; full Suite history remains available to diagnostics.
                    suite = (executor as IFlowSuiteIdentitySource)?.ReadSuiteIdentity() ?? executor.SuiteState
                };
            if (!snapshot.initialized && !string.IsNullOrEmpty(initializationError))
                snapshot.error = initializationError;
            return snapshot;
        }
        // Memory only: no Initialize, historical lookup, restore, or executor advancement.
        internal static CurrentSnapshot ObserveCurrent(FlowExecutorHostBinding executor)
        {
            if (executor == null) return new CurrentSnapshot { error = "STEP_SERVICE_INITIALIZING" };
            var run = executor.State;
            var suite = executor.SuiteState;
            var plan = (executor.CoreExecutor as IFlowPlanSnapshotSource)?.ReadAcceptedPlan();
            return new CurrentSnapshot {
                initialized = !executor.InitialRecoveryPending && string.IsNullOrEmpty(executor.InitialRecoveryError),
                error = executor.InitialRecoveryError, busy = executor.Busy, run = run, suite = suite,
                sourceBatch = (executor.CoreExecutor as IFlowSourceBatchExecutor)?.SourceBatch,
                responsibility = (executor.CoreExecutor as IFlowResponsibilityDiagnostics)?.GetResponsibilitySnapshot(),
                control = suite == null ? null : (executor.CoreExecutor as IFlowControlSnapshotSource)?.ReadControlSnapshot(suite.suiteRunId, suite.operationId),
                acceptedPlan = plan, executionDeadlineUtcMs = executor.ExecutionDeadlineUtcMs,
                requestPending = executor.Busy && executor.StartReceipt?.Status == FlowStartStatus.PendingAcceptance,
                failure = (executor.CoreExecutor as IFlowFailureSnapshotSource)?.ReadFailureSnapshot(),
                occurrences = plan != null && run != null
                    ? (executor.CoreExecutor as IFlowOccurrenceSnapshotSource)?.ReadCurrentCaseOccurrences(run.runId, run.operationId) : null
            };
        }

        internal static StopReply StopCurrentSuiteImmediately(string suiteRunId, string operationId, string serviceLifecycleId)
        {
            RequireMainThread();
            var suite = s_executor?.SuiteState;
            if (suite == null || string.IsNullOrEmpty(suiteRunId) || suite.suiteRunId != suiteRunId
                || suite.operationId != operationId || suite.serviceLifecycleId != serviceLifecycleId
                || serviceLifecycleId != UPilotServiceLifetime.Id) return new StopReply { status = "not_found" };
            if (suite.terminal) return new StopReply { status = "ending" };
            try { return new StopReply { changed = s_executor.StopSuiteImmediately(), status = "stopped" }; }
            finally { RefreshUpdateSubscription(); }
        }
        internal static StopReply StopCurrentImmediately(string runId, string operationId, string serviceLifecycleId)
        {
            RequireMainThread();
            var run = s_executor?.State;
            if (run == null || string.IsNullOrEmpty(runId) || run.runId != runId || run.operationId != operationId
                || run.serviceLifecycleId != serviceLifecycleId || serviceLifecycleId != UPilotServiceLifetime.Id)
                return new StopReply { status = "not_found" };
            if (run.terminal)
                return new StopReply { status = s_executor.ReleasingTerminalResources ? "ending" : "not_found" };
            try { return new StopReply { changed = s_executor.StopImmediately(), status = "stopped" }; }
            finally { RefreshUpdateSubscription(); }
        }
        public static string StateJson(string runId) => JsonUtility.ToJson(Public(State(runId)));
        public static string ResponsibilityJson()
        {
            RequireMainThread();
            return JsonUtility.ToJson((s_executor?.CoreExecutor as IFlowResponsibilityDiagnostics)?.GetResponsibilitySnapshot());
        }
        [Serializable] internal sealed class StopReply
        {
            public bool ok = true, changed;
            public string status;
            public SuiteStartReceipt startReceipt;
            public bool executionRevoked, executorInitialized;
            public string businessCleanup = "NotRequested", executorError = "", pendingCaptureSessionId = "";
            public FlowResetTarget targetBefore, targetAfter;
            public FlowResetResourceError[] technicalReleaseErrors = Array.Empty<FlowResetResourceError>();
        }
        internal static StopReply Stop(string runId)
        {
            RequireMainThread();
            var run = s_executor?.State;
            if (run == null || run.terminal || run.runId != runId)
                return new StopReply { status = "not_found" };
            if (run.cancelRequested || run.stage == "Finalizing")
                return new StopReply { status = "ending" };
            try
            {
                s_executor.RequestCancel();
                return new StopReply { status = "ending", changed = true };
            }
            finally { RefreshUpdateSubscription(); }
        }
        public static string CancelJson(string runId) => JsonUtility.ToJson(Stop(runId));
        public static string ArtifactsJson(string runId) => JsonUtility.ToJson(PublicArtifacts(State(runId)));
        public FlowExecutionService(UPilotBridge bridge) { _bridge = bridge; }
        public void RegisterCommands()
        {
            RegisterFlowValidationCommands();
        }
        private static bool IsHistoryObservation(FlowStepRun run) => run.stage == "LoadingHistory" || run.stage == "HistoryUnverified";
        internal static StateResult Public(FlowStepRun run) => new()
        {
            started = !IsHistoryObservation(run),
            runId = run.runId, operationId = run.operationId, status = run.status, phase = run.stage,
            error = run.error?.code ?? "", failureSignature = run.error?.code ?? "", detail = run.error?.message ?? "",
            terminal = run.terminal, cleanupPending = run.cleanupPending || !run.terminal,
            progress = run.steps.Count == 0 ? 0 : (float)run.cursor / run.steps.Count,
            artifacts = PublicArtifacts(run), logSummary = run.logSummary, domain = run, disposition = run.disposition,
            businessTerminal = !IsHistoryObservation(run) && run.terminal && string.IsNullOrEmpty(run.disposition?.requestId),
            outcome = !IsHistoryObservation(run) && string.IsNullOrEmpty(run.disposition?.requestId) ? run.status : "unknown",
            cleanupOutcome = run.cleanupOutcome ?? "", reportOutcome = run.reportOutcome ?? "",
            businessOutcome = IsHistoryObservation(run) ? "Unknown" : ProjectBusinessOutcome(run),
            terminalCommitFailure = run.terminalCommitFailure ?? "", terminalPersistenceOutcome = run.terminalPersistenceOutcome ?? "",
            evidenceOutcome = IsHistoryObservation(run) || !string.IsNullOrEmpty(run.disposition?.requestId) ? "Unknown"
                : !run.terminal ? "Pending" : string.IsNullOrEmpty(run.evidenceOutcome) ? "Unknown" : run.evidenceOutcome,
            unresolvedResources = run.unresolvedResources ?? Array.Empty<string>(),
            cleanupSucceeded = !IsHistoryObservation(run) && (run.cleanupOutcome == "Verified" || run.cleanupOutcome == "NotRequired")
                && !run.cleanupPending && (run.unresolvedResources?.Length ?? 0) == 0
                && System.Linq.Enumerable.All(run.steps, step => step.cleanupState == "Verified" || step.cleanupState == "NotRequired"),
        };
        internal static string ProjectBusinessOutcome(FlowStepRun run) =>
            FlowServiceBinding.RequireService<CodingRiver.UPilot.Flow.IFlowOutcomeServices>().ProjectBusinessOutcome(FlowJson.Copy(run));
        // Used for the frozen terminal report before its final filesystem commit.
        internal static string ProjectCompletedBusinessOutcome(FlowStepRun run) =>
            FlowServiceBinding.RequireService<CodingRiver.UPilot.Flow.IFlowOutcomeServices>().ProjectCompletedBusinessOutcome(FlowJson.Copy(run));
        private static ArtifactSet PublicArtifacts(FlowStepRun run)
        {
            var result = new ArtifactSet();
            var attachments = new System.Collections.Generic.List<FileArtifact>();
            var artifacts = (run.artifacts?.Length ?? 0) > 0 ? run.artifacts
                : run.registeredArtifacts?.ToArray() ?? Array.Empty<FlowReportArtifact>();
            foreach (var artifact in artifacts)
            {
                var file = new FileArtifact
                { path = artifact.projectRelativePath, bytes = artifact.bytes, sha256 = artifact.sha256,
                    instanceId = artifact.instanceId, artifactKind = artifact.kind, referenceVersion = artifact.referenceVersion, offset = artifact.offset, firstLine = artifact.firstLine, lastLine = artifact.lastLine,
                    recordId = artifact.recordId, recordType = artifact.recordType, suiteRunId = artifact.suiteRunId, runId = artifact.runId, executionCommit = artifact.executionCommit };
                if (artifact.kind == "events" && string.IsNullOrEmpty(artifact.instanceId)) result.events = file;
                else if ((artifact.kind == "summary" || artifact.kind == "suiteSummary") && string.IsNullOrEmpty(artifact.instanceId)) result.summary = file;
                else attachments.Add(file);
            }
            result.attachments = attachments.ToArray();
            return result;
        }
    }
}
