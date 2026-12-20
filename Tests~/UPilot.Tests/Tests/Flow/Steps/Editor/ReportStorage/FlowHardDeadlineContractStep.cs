#if UNITY_EDITOR && UPILOT
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using CodingRiver.UPilot.Flow.Core;

namespace CodingRiver.UPilot.Acceptance
{
    // Isolated contracts for the real Core owner. Gates own no Editor assets or native resources.
    [FlowStep("acceptance.flow_hard_deadlines", Subtitle = "验证流程硬截止时间", Description = "挂起真实的准备、存储和报告工作，验证各操作仍遵守原始硬截止时间。")]
    public sealed partial class FlowHardDeadlineContractStep : FlowObjectStepBase
    {
        private Task _checks;
        protected override string[] AllowedModes => new[] { "edit" };
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context) { _checks = CheckAsync(); Finish(); }
        protected override void Observe(FlowCommittedPhase phase, FlowStepContext context) => Finish();
        private void Finish() { if (!_checks.IsCompleted) return; _checks.GetAwaiter().GetResult(); Succeed(); }
        private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException("FLOW_HARD_DEADLINE_CONTRACT: " + message); }
        private static TaskCompletionSource<T> Signal<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        private static object Get(object target, string field) => target.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public).GetValue(target);
        private sealed class Scope : IDisposable { public void Dispose() { } }
        private sealed class PlainStep : IFlowPhasedStep
        {
            private readonly Fixture _f;
            internal PlainStep(Fixture f) { _f = f; }
            public string Validate(string r, string i, string c, string a) => "{\"ok\":true}";
            public void Execute(string r, string i, string c, string a) { _f.Executed++; if (_f.ExpireCallback) _f.Advance(_f.Executor.ExecutionDeadlineUtcMs + 1); }
            public void ExecuteCommittedPhase(FlowCommittedPhase phase) { }
            public string Poll(string r, string i, string c, string a) => "{\"status\":\"Succeeded\"}";
            public string GetError(string r, string i, string c, string e, string a) => "{}";
            public void Cancel(string r, string i, string c, string a) { }
            public string Cleanup(string r, string i, string c, string a) => "{\"status\":\"Succeeded\"}";
            public string Restore(string r, string i, string c, string a) => "{\"status\":\"Unsupported\"}";
        }
        private sealed class Fixture
        {
            internal readonly string Root = Path.Combine(Path.GetTempPath(), "UPilot-Deadline-" + Guid.NewGuid().ToString("N"));
            internal readonly Host Host;
            internal IFlowExecutor Executor;
            internal IFlowExecutorOwner Owner;
            internal IFlowV2ExecutorOwner Storage => (IFlowV2ExecutorOwner)Owner;
            internal IFlowSourceBatchExecutor Batch => (IFlowSourceBatchExecutor)Executor;
            internal readonly FlowAcceptedPlanCheckpoint Plan;
            internal long Now = 10000000;
            internal int Executed;
            internal bool ExpireCallback;
            internal Action ObservationGuard;
            internal Fixture()
            {
                Host = new Host(Root);
                var registry = Registry(false);
                var compiled = new FlowPlanCompiler(registry, Host).Compile(new FlowPlanRequest(Request));
                Check(compiled.Ok, string.Join(";", compiled.Diagnostics.Select(d => d.Code + ":" + d.Message)));
                Plan = new FlowAcceptedPlanCheckpoint { canonicalJson = compiled.Plan.CanonicalJson, hashFormat = compiled.Plan.HashFormat,
                    sha256 = compiled.Plan.PlanHash, sourceJson = compiled.Plan.SourceJson, sourceMapJson = compiled.Plan.SourceMapJson };
                Executor = FlowStepExecutor.Create(registry, Path.Combine(Root, "state"), Host, out var owner, () => Interlocked.Read(ref Now));
                Owner = owner;
            }
            private FlowStepRegistry Registry(bool changed) => new(new[] { new FlowStepRegistrationCandidate("fixture.plain", new FlowStepDescriptor {
                stepId = "fixture.plain", typeIdentity = "Deadline.PlainStep, Fixture",
                implementationRevision = changed ? "22222222-2222-3333-4444-555555555555" : "11111111-2222-3333-4444-555555555555",
                timeoutSeconds = 1, pollIntervalSeconds = 0.001 }, true, () => new PlainStep(this), () => new FlowStepMetadata {
                    argumentEncoding = "json", argumentSchema = "{}", recoverySupport = "unsupported" }, 1) }, error => { throw error; });
            internal void Reload(bool changed)
            {
                Owner.Dispose();
                Executor = FlowStepExecutor.Create(Registry(changed), Path.Combine(Root, "state"), Host, out var owner, () => Interlocked.Read(ref Now));
                Owner = owner;
                Owner.BeginRestoreWithSuiteProbe();
            }
            internal FlowSourceBatchCheckpoint RequestBatch(long total = 2000000) => new() {
                operationId = Guid.NewGuid().ToString("N"), startedAtUtcMs = Now - 100, deadlineUtcMs = Now + total,
                preparationTimeoutMs = 1000, reportTimeoutMs = 200, continueOnFailure = false,
                items = new[] { new FlowSourceBatchItem { id = "first", displayName = "first", payloadJson = "first" } } };
            internal void Advance(long value) => Interlocked.Exchange(ref Now, value);
            internal void Deadlines() => ((IFlowDeadlineOwner)Owner).ObserveDeadlines();
            internal async Task Until(Func<bool> condition, string label, bool tick = true)
            {
                var watch = Stopwatch.StartNew();
                while (!condition()) {
                    Check(watch.ElapsedMilliseconds < 10000, label + " / " + string.Join(";", Host.Failures.Select(e => e.Message)));
                    if (tick) { ObservationGuard?.Invoke(); Interlocked.Increment(ref Now); Owner.Tick(); }
                    await Task.Delay(1);
                }
            }
        }
        private const string Request = "{\"format\":\"upilot.flow\",\"schemaVersion\":2,\"name\":\"deadline fixture\",\"budget\":{\"totalMs\":1000000},\"caseDefinitions\":[{\"caseId\":\"case\",\"normal\":{\"kind\":\"Action\",\"nodeId\":\"action\",\"stepId\":\"fixture.plain\",\"arguments\":{}},\"finally\":{\"kind\":\"Sequence\",\"nodeId\":\"finally\",\"children\":[]}}],\"selection\":[{\"selectionId\":\"row\",\"caseId\":\"case\",\"inputs\":{}}]}";
        private static async Task ReleaseFixture(Fixture f)
        {
            f.Owner.Dispose();
            await f.Until(() => (int)Get(f.Executor, "_isolatedWork").GetType().GetProperty("Count").GetValue(Get(f.Executor, "_isolatedWork")) == 0,
                "revoked workers released", false);
            if (Directory.Exists(f.Root)) Directory.Delete(f.Root, true);
        }
        private static async Task CheckAsync()
        {
            var clock = new FlowDeadlineClock(7000, 100);
            Check(clock.At(100 + Stopwatch.Frequency * 2) == 9000, "clock elapsed only, independent of wall-clock changes");
            await Preparation(false); await Preparation(true); await PreparationFailure();
            SnapshotTimeouts();
            await Recovery(); await Storage(false); await Storage(true); await BatchReport(false); await BatchReport(true);
            await SessionFailure(); await Normal(); await LateCallback();
        }
        private static async Task Preparation(bool wholeBatch)
        {
            var f = new Fixture(); var gate = Signal<FlowAcceptedPlanCheckpoint>(); var started = Signal<bool>(); int calls = 0;
            f.Host.PrepareSource = (payload, token) => { calls++; started.TrySetResult(true); return gate.Task; };
            try {
                var request = f.RequestBatch(wholeBatch ? 2000 : 2000000);
                f.Batch.StartSourceBatch(request);
                await f.Until(() => started.Task.IsCompleted, "source preparation dispatched after output allocation");
                Check(calls == 1 && !gate.Task.IsCompleted, "preparation genuinely suspended");
                var before = f.Batch.SourceBatch;
                f.Advance(wholeBatch ? before.deadlineUtcMs : before.items[0].preparationDeadlineUtcMs);
                f.Deadlines(); // exactly the path used while mode transitions defer ordinary Tick
                if (wholeBatch) Check(f.Batch.SourceBatch.terminal, "whole batch ends without waiting on source");
                else Check(f.Batch.SourceBatch.items[0].status == "TimedOut", "transition still expires preparation");
                await f.Until(() => f.Batch.SourceBatch.terminal && f.Batch.SourceBatch.reportOutcome != "Pending", "preparation terminal/report");
                Check(!f.Executor.Busy && !gate.Task.IsCompleted, "unfinished pure source no longer occupies runner");
                Check(f.Batch.SourceBatch.startedAtUtcMs == request.startedAtUtcMs, "earliest entry time preserved");
                string status = f.Batch.SourceBatch.status;
                gate.TrySetResult(f.Plan); await gate.Task; f.Owner.Tick();
                Check(f.Batch.SourceBatch.status == status && calls == 1 && f.Executed == 0, "late plan cannot revive/replay");
            } finally { gate.TrySetResult(f.Plan); await ReleaseFixture(f); }
        }
        private static async Task PreparationFailure()
        {
            var f = new Fixture(); f.Host.PrepareSource = (payload, token) => Task.FromException<FlowAcceptedPlanCheckpoint>(new Exception("expected source failure"));
            try {
                f.Batch.StartSourceBatch(f.RequestBatch());
                await f.Until(() => f.Batch.SourceBatch.terminal && f.Batch.SourceBatch.reportOutcome != "Pending", "faulted source terminates");
                Check(f.Batch.SourceBatch.status == "Failed" && !f.Executor.Busy, "source exception cleanly terminates");
            } finally { await ReleaseFixture(f); }
        }
        private static void SnapshotTimeouts()
        {
            var f = new Fixture();
            f.Host.RuntimeTimeouts.snapshotWaitMs = 6600; f.Host.RuntimeTimeouts.snapshotCancelMs = 7700;
            var intent = typeof(FlowStepExecutor).GetMethod("V2SetResourceIntent", BindingFlags.Instance | BindingFlags.NonPublic);
            var resource = new FlowResourceCheckpoint { kind = "Snapshot", state = "Observed", payloadJson = "{\"arguments\":\"{}\"}" };
            intent.Invoke(f.Executor, new object[] { resource, "Acquire", f.Now + 20000, false });
            long original = resource.deadlineUtcMs;
            Check(original == f.Now + 6600, "Snapshot native request uses configured wait");
            var resourceDeadline = typeof(FlowStepExecutor).GetMethod("V2ResourceDeadline", BindingFlags.Instance | BindingFlags.NonPublic);
            Check((long)resourceDeadline.Invoke(f.Executor, new object[] { resource, "Acquire", f.Now + 20000 }) == original,
                "initial proposal and later operations share configured deadline");
            resource.payloadJson = "{\"arguments\":\"\"}";
            Check((long)resourceDeadline.Invoke(f.Executor, new object[] { resource, "Acquire", f.Now + 20000 }) == original,
                "historical empty Snapshot arguments use original defaults");
            resource.payloadJson = "{\"arguments\":\"{\\\"timeoutSeconds\\\":1.5}\"}";
            Check((long)resourceDeadline.Invoke(f.Executor, new object[] { resource, "Acquire", f.Now + 20000 }) == f.Now + 1500,
                "explicit Snapshot parameter wins");
            resource.payloadJson = "{\"arguments\":\"{}\"}";
            f.Host.RuntimeTimeouts.snapshotWaitMs = 9900;
            intent.Invoke(f.Executor, new object[] { resource, "Acquire", f.Now + 30000, false });
            Check(resource.deadlineUtcMs == original, "pending Snapshot ticket never renews");
            resource.state = "Observed";
            intent.Invoke(f.Executor, new object[] { resource, "Release", f.Now + 2000, false });
            Check(resource.deadlineUtcMs == f.Now + 2000, "Snapshot release bounded by original parent deadline");
            resource.state = "Observed";
            intent.Invoke(f.Executor, new object[] { resource, "Release", f.Now + 20000, false });
            Check(resource.deadlineUtcMs == f.Now + 7700, "Snapshot cancel grace is configurable");
        }
        private static async Task Recovery()
        {
            var f = new Fixture(); var gate = Signal<FlowSuiteRunEnvelope>();
            f.Host.RuntimeTimeouts.recoveryMs = 1250;
            f.Owner.SuiteStorageDispatch = (phase, work) => gate.Task;
            try {
                f.Owner.BeginRestoreWithSuiteProbe(); Check(f.Executor.InitialRecoveryPending, "restore suspended");
                f.Advance(f.Now + 1249); f.Deadlines();
                Check(f.Executor.InitialRecoveryPending, "recovery still pending before configured deadline");
                f.Host.RuntimeTimeouts.recoveryMs = 999999;
                f.Advance(f.Now + 1); f.Deadlines();
                Check(!f.Executor.InitialRecoveryPending && !f.Storage.StorageWorkPending && !f.Executor.Busy, "restore deadline clears original active slot");
                Check(f.Executor.InitialRecoveryError.Contains("UNVERIFIED"), "unresolved restore not a pass");
            } finally { gate.TrySetResult(new FlowSuiteRunEnvelope()); await ReleaseFixture(f); }
        }
        private static async Task Storage(bool afterAcceptance)
        {
            var f = new Fixture(); var gate = Signal<bool>(); var started = Signal<bool>(); bool armed = !afterAcceptance;
            f.Storage.StorageStageGate = stage => {
                if (armed && stage == FlowStorageStage.BeforePrepare) { started.TrySetResult(true); return gate.Task; }
                return Task.CompletedTask;
            };
            try {
                ((IFlowV2Executor)f.Executor).StartAccepted(f.Plan, "storage-" + Guid.NewGuid().ToString("N"));
                if (afterAcceptance) {
                    await f.Until(() => f.Executor.SuiteState != null, "initial acceptance"); armed = true;
                }
                await f.Until(() => started.Task.IsCompleted, "actual private worker suspended");
                Check(!gate.Task.IsCompleted && f.Storage.StorageWorkPending, "original worker incomplete");
                long deadline = (long)Get(Get(f.Executor, "_suiteStorageWork"), "deadline");
                f.Advance(deadline); f.Deadlines();
                Check(!f.Storage.StorageWorkPending && !f.Executor.Busy, "expired writer cannot retain active task slot");
                if (afterAcceptance) Check(f.Executor.SuiteState.terminal, "accepted suite terminal with unresolved writer");
                Check(((IFlowResponsibilityDiagnostics)f.Executor).GetResponsibilitySnapshot().executionBlocked, "unresolved writer still blocks unsafe successor");
                int executed = f.Executed;
                gate.TrySetResult(true); await f.Until(() => !((IFlowExecutorUpdateSource)f.Executor).RequiresTick, "late worker diagnostics");
                Check(f.Executed == executed, "late writer result never dispatches business");
            } finally { gate.TrySetResult(true); await ReleaseFixture(f); }
        }
        private static async Task BatchReport(bool successfulBusiness)
        {
            var f = new Fixture(); var started = Signal<bool>(); var gate = Signal<bool>();
            f.Host.PrepareSource = (payload, token) => Task.FromException<FlowAcceptedPlanCheckpoint>(new Exception("expected source failure"));
            try {
                var request = f.RequestBatch();
                if (successfulBusiness) request.items[0].preparedPlan = f.Plan;
                f.Batch.StartSourceBatch(request);
                if (successfulBusiness) {
                    await f.Until(() => f.Executor.SuiteState?.terminal == true, "all business completed before report hang");
                    Check(f.Executor.SuiteState.status == "Succeeded", "business success before hang");
                }
                f.Storage.StorageStageGate = stage => { started.TrySetResult(true); return gate.Task; };
                await f.Until(() => started.Task.IsCompleted, "report genuinely suspended");
                var batch = f.Batch.SourceBatch;
                Check(batch.reportOutcome == "Pending" && !gate.Task.IsCompleted, "pending batch report");
                Check(batch.reportDeadlineUtcMs <= batch.deadlineUtcMs, "report cannot extend batch");
                f.Advance(batch.reportDeadlineUtcMs); f.Deadlines();
                Check(f.Batch.SourceBatch.reportOutcome == "Unverified" && !f.Executor.Busy, "report expires without waiting on worker");
                gate.TrySetResult(true); f.Owner.Tick();
                Check(f.Batch.SourceBatch.reportOutcome == "Unverified", "late report not adopted");
            } finally { gate.TrySetResult(true); await ReleaseFixture(f); }
        }
        private static async Task SessionFailure()
        {
            var f = new Fixture(); var started = Signal<bool>(); var gate = Signal<FlowAcceptedPlanCheckpoint>();
            f.Host.PrepareSource = (payload, token) => { started.TrySetResult(true); return gate.Task; };
            try {
                f.Batch.StartSourceBatch(f.RequestBatch());
                await f.Until(() => started.Task.IsCompleted, "original preparation before failing Session writes");
                Check(!gate.Task.IsCompleted, "preparation not completed before write fault");
                f.Host.FailSessionWrites = true; gate.TrySetResult(f.Plan); f.Owner.Tick();
                Check(f.Batch.SourceBatch.terminal && !f.Executor.Busy, "exception and failed final persistence still terminate batch");
                Check(f.Batch.SourceBatch.reportOutcome == "Unverified", "failed terminal persistence not called Written");
            } finally { f.Host.FailSessionWrites = false; gate.TrySetResult(f.Plan); await ReleaseFixture(f); }
        }
        private static async Task LateCallback()
        {
            var f = new Fixture { ExpireCallback = true };
            try {
                ((IFlowV2Executor)f.Executor).StartAccepted(f.Plan, "late-" + Guid.NewGuid().ToString("N"));
                await f.Until(() => f.Executor.SuiteState?.terminal == true, "callback returned after deadline");
                Check(f.Executor.SuiteState.status == "TimedOut" && f.Executed == 1, "late synchronous result rejected, no replay");
            } finally { await ReleaseFixture(f); }
        }
        private static async Task Normal()
        {
            var f = new Fixture();
            try {
                ((IFlowV2Executor)f.Executor).StartAccepted(f.Plan, "normal-" + Guid.NewGuid().ToString("N"));
                await f.Until(() => f.Executor.SuiteState?.terminal == true, "normal suite/report");
                Check(f.Executor.SuiteState.status == "Succeeded" && f.Executor.SuiteState.reportOutcome == "Written", "normal success preserved");
                Check(f.Executed == 1, "normal step executes once");
            } finally { await ReleaseFixture(f); }
        }
        private sealed partial class Host : IFlowV2ExecutorHost, IFlowPlanValidationHost, IFlowSourceBatchHost, IFlowRuntimeTimeoutDefaults
        {
            private readonly int _thread = Thread.CurrentThread.ManagedThreadId;
            private readonly Dictionary<string, string> _session = new(StringComparer.Ordinal);
            internal readonly List<Exception> Failures = new();
            internal Action<string, Exception, string> FailureObserver;
            internal volatile string Lifecycle = "original-service-lifetime", PlanAdmissionError = "", ActionAdmissionError = "";
            internal int ActionAdmissionChecks;
            internal bool LegacyEnabled;
            internal IFlowStepRegistry LegacyRegistry;
            private readonly string _root;
            
            internal int MainThreadId => _thread;
            internal Host(string root) { _root = root; }
            public FlowRuntimeTimeouts RuntimeTimeouts { get; set; } = new();
            internal bool Compiling;
            public bool IsCompiling => Compiling;
            public string ServiceLifecycleId => Lifecycle;
            public string EditorIdentity => "original-editor-process";
            public string ProjectRoot => _root;
            public string FlowReportsDirectory => Path.Combine(_root, "reports");
            public string DiagnosticObservationSource => "controlled-core-fixture";
            public IFlowReportCodec ReportCodec { get; } = new ReportCodec();
            public IFlowGizmosAccess GizmosAccess => null;
            
            public IFlowV2NativeResources NativeResources => null;
            internal Func<string, CancellationToken, Task<FlowAcceptedPlanCheckpoint>> PrepareSource;
            public string EncodeSourceBatch(FlowSourceBatchCheckpoint value) => Json<FlowSourceBatchCheckpoint>.Write(value);
            public FlowSourceBatchCheckpoint DecodeSourceBatch(string json) => Json<FlowSourceBatchCheckpoint>.Read(json);
            public string CheckSourceBatchPlanAdmission(FlowPlan plan) => "";
            public Task<FlowAcceptedPlanCheckpoint> PrepareSourceBatchItemAsync(string payload, Action<string> progress, CancellationToken token)
            { RequireMainThread(); return PrepareSource(payload, token); }
            public void RequireMainThread() => Check(Thread.CurrentThread.ManagedThreadId == _thread, "Host called off owner thread");
            public Func<bool> CaptureWorkerEligibility(string serviceLifecycleId, string editorIdentity)
            {
                RequireMainThread();
                bool editorMatches = EditorIdentity == editorIdentity;
                Action workerProbe = null;
                return () => { workerProbe?.Invoke(); return editorMatches && Lifecycle == serviceLifecycleId; };
            }
            public string CheckAcceptedPlanAdmission(IFlowExecutor executor, FlowPlan plan) { RequireMainThread(); return PlanAdmissionError; }
            public string CheckAcceptedObservationAdmission(IFlowExecutor executor, FlowPlan plan) { RequireMainThread(); return PlanAdmissionError; }
            public string CheckAcceptedActionAdmission(IFlowExecutor executor, FlowAction action, FlowStepMetadata metadata, bool restoring)
            { RequireMainThread(); ActionAdmissionChecks++; return string.IsNullOrEmpty(PlanAdmissionError) ? ActionAdmissionError : PlanAdmissionError; }
            public string CheckPlanAdmission(IFlowExecutor executor, FlowStepPlan plan)
            { RequireMainThread(); if (!LegacyEnabled) throw new InvalidOperationException("Unexpected v1 admission."); return PlanAdmissionError; }
            public string CheckCurrentStepAdmission(FlowStepMetadata metadata)
            { RequireMainThread(); return string.IsNullOrEmpty(PlanAdmissionError) ? null : PlanAdmissionError; }
            public string CheckRestoreAdmission(FlowStepMetadata metadata, out bool compiling)
            { RequireMainThread(); compiling = false; return string.IsNullOrEmpty(PlanAdmissionError) ? null : PlanAdmissionError; }
            public FlowStepValidation ValidatePlan(FlowStepPlan plan)
            {
                RequireMainThread();
                if (!LegacyEnabled) throw new InvalidOperationException("Unexpected v1 validation.");
                return FlowStepPlanValidator.Validate(new FlowStepValidationRequest { plan = plan }, LegacyRegistry, this);
            }
            public IEnumerable<FlowDiagnostic> ValidateArguments(FlowStepPlan plan, int index, FlowStepDescriptor descriptor, Func<IFlowStep> factory) => Array.Empty<FlowDiagnostic>();
            public IEnumerable<FlowDiagnostic> ValidateLogPolicy(FlowLogRule[] rules) => Array.Empty<FlowDiagnostic>();
            public void ReportValidationException(Exception error, string instance, int index) => throw new InvalidOperationException(error.ToString());
            internal Action<IFlowExecutor> CallbackEntering;
            public IDisposable EnterCallback(IFlowExecutor executor, bool writable, Action compiling)
            { RequireMainThread(); CallbackEntering?.Invoke(executor); return new Scope(); }
            public Exception CreateStepFailure(string code, string message, Exception error) => new FlowStepException(code, message, error);
            public FlowStepPlan ClonePlan(FlowStepPlan value) => value?.Copy();
            public FlowStepRun CloneRun(FlowStepRun value) => Json<FlowStepRun>.Read(Json<FlowStepRun>.Write(value));
            internal Action SessionReadObserver;
            public string GetSessionString(string key, string fallback)
            {
                RequireMainThread(); SessionReadObserver?.Invoke();
                return _session.TryGetValue(key, out string value) ? value : fallback;
            }
            internal bool FailSessionWrites;
            internal Action SessionWriteObserver;
            public void SetSessionString(string key, string value)
            {
                RequireMainThread(); SessionSetCalls++;
                if (FailSessionWrites) throw new IOException("Controlled original Session write failure.");
                _session[key] = value;
                SessionWriteObserver?.Invoke();
            }
            public void EraseSessionString(string key) { RequireMainThread(); SessionEraseCalls++; _session.Remove(key); }
            internal int SessionSetCalls, SessionEraseCalls;
            internal int SessionValueCount { get { RequireMainThread(); return _session.Count; } }
            internal string OnlySessionValue { get { RequireMainThread(); return _session.Values.Single(); } }
            internal void ReplaceOnlySessionValue(string json)
            {
                RequireMainThread();
                Check(_session.Count == 1, "session count");
                _session[_session.Keys.Single()] = json;
            }
            public string EncodeV2SessionFence(FlowV2SessionFence value)
            { RequireMainThread(); return FlowAcceptanceSessionCodec.Encode(Json<FlowV2SessionFence>.Write(value), value); }
            public FlowV2SessionFence DecodeV2SessionFence(string json)
            { RequireMainThread(); return FlowAcceptanceSessionCodec.Decode(json, Json<FlowV2SessionFence>.Read(json)); }
            public string EncodeValidation(FlowStepValidation value) => Json<FlowStepValidation>.Write(value);
            public string EncodeGizmos(FlowGizmosObservation value) => Json<FlowGizmosObservation>.Write(value);
            public string EncodeBoundInputSource(FlowBoundInputSource value) => Json<FlowBoundInputSource>.Write(value);
            public string EncodeCompilationDiagnostic(FlowCompilationDiagnostic value) => Json<FlowCompilationDiagnostic>.Write(value);
            public string EncodeFinallyFailureDiagnostic(FlowFinallyFailureDiagnostic value) => Json<FlowFinallyFailureDiagnostic>.Write(value);
            public string EncodeErrors(FlowStepError[] value) => Json<FlowStepError[]>.Write(value);
            public string SerializePlanHashProjection(FlowStepPlan value, int policy)
            { if (!LegacyEnabled) throw new InvalidOperationException("Unexpected v1 hash projection."); return Json<FlowStepPlan>.Write(value); }
            public string SerializeStepRun(FlowStepRun value, bool pretty) => Json<FlowStepRun>.Write(value);
            public FlowStepRun DeserializeStepRun(string json) => Json<FlowStepRun>.Read(json);
            public string SerializeSuiteRun(FlowStepSuiteRun value, bool pretty) => Json<FlowStepSuiteRun>.Write(value);
            public FlowStepSuiteRun DeserializeSuiteRun(string json) => Json<FlowStepSuiteRun>.Read(json);
            public string SerializeSuiteEnvelope(FlowSuiteRunEnvelope value, bool pretty) => Json<FlowSuiteRunEnvelope>.Write(value);
            public FlowSuiteRunEnvelope DeserializeSuiteEnvelope(string json) => Json<FlowSuiteRunEnvelope>.Read(json);
            public string SerializeSuitePlan(FlowStepSuitePlan value, bool pretty) => Json<FlowStepSuitePlan>.Write(value);
            public string SerializeSuiteRequest(FlowStepSuiteRequest value) => Json<FlowStepSuiteRequest>.Write(value);
            public string SerializeAcceptance(FlowStepSuiteAcceptanceSnapshot value) => Json<FlowStepSuiteAcceptanceSnapshot>.Write(value);
            public string SerializeMetadata(FlowStepMetadata value) => Json<FlowStepMetadata>.Write(value);
            public FlowStepMetadata DeserializeMetadata(string json) => Json<FlowStepMetadata>.Read(json);
            public IFlowOwnedCapture CreateOwnedCapture(string path, string run, bool restore) => throw new InvalidOperationException("Unexpected v1 Capture effect.");
            public IFlowEvidenceSession BorrowCapture(string session) => throw new InvalidOperationException("Unexpected Capture borrow.");
            public void VerifyStoppedCapture(IFlowCaptureObservation manifest) => throw new InvalidOperationException("Unexpected Capture verification.");
            public string CaptureManifestPath(string session) => throw new InvalidOperationException("Unexpected Capture sidecar path.");
            public IFlowConsoleCollector CreateConsoleCollector(string session, long from, long to) => throw new InvalidOperationException("Unexpected Console collector.");
            public IFlowSnapshotAccess CreateSnapshotAccess(FlowSnapshotResourceState state, Action<FlowSnapshotResourceState, bool> commit, Func<long> clock)
            {
                RequireMainThread();
                if (!LegacyEnabled) throw new InvalidOperationException("Unexpected v1 Snapshot access.");
                throw new InvalidOperationException("Unexpected legacy resource.");
            }
            public void CloseDiagnostics(string run) { RequireMainThread(); }
            public void ReportFailure(string category, string message, Exception error, string scope, bool terminal)
            { RequireMainThread(); Failures.Add(error ?? new InvalidOperationException(message)); FailureObserver?.Invoke(message, error, scope); }
            public void ReportWarning(string category, string message, string scope) { RequireMainThread(); }
            public void ReportDiagnosticFailure(Exception error) { RequireMainThread(); Failures.Add(error); }
        }

        private sealed class ReportCodec : IFlowReportCodec
        {
            public string EncodeEvent(FlowReportEvent value) => Json<FlowReportEvent>.Write(value);
            public FlowReportEvent DecodeEvent(string json) => Json<FlowReportEvent>.Read(json);
            public string EncodeSummary(FlowReportSummary value, bool pretty) => Json<FlowReportSummary>.Write(value);
            public FlowReportSummary DecodeSummary(string json) => Json<FlowReportSummary>.Read(json);
            public string EncodeConsolePolicy(FlowConsolePolicyDocument value) => Json<FlowConsolePolicyDocument>.Write(value);
        }
        private static class Json<T>
        {
            internal static string Write(T value)
            {
                using var stream = new MemoryStream();
                new DataContractJsonSerializer(typeof(T)).WriteObject(stream, value);
                return Encoding.UTF8.GetString(stream.ToArray());
            }
            internal static T Read(string json)
            {
                using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
                return (T)new DataContractJsonSerializer(typeof(T)).ReadObject(stream);
            }
        }

    }
}
#endif
