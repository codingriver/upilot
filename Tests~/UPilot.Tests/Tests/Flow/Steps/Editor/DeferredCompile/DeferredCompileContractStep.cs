#if UNITY_EDITOR && UPILOT
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using CodingRiver.UPilot.Flow.Core;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Acceptance
{
    [FlowStep("acceptance.deferred_compile_contract", Subtitle = "验证延后编译契约", Description = "验证 Unity 延后编译，以及在原始检查点下持续等待的行为。")]
    public sealed class DeferredCompileContractStep : FlowJsonStepBase
    {
        protected override string[] AllowedModes => new[] { "edit", "play", "pause" };
        protected override FlowArgumentSchema Arguments => new FlowArgumentSchema()
            .Boolean("requireDeferred", defaultValue: false).Boolean("requestDeferred", defaultValue: false);
        private const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        private static readonly Type Executor = typeof(FlowStepExecutor);
        private static object Call(object value, string name, params object[] args) =>
            (value as Type ?? value.GetType()).GetMethod(name, Flags).Invoke(value is Type ? null : value, args);
        private static void Set(object value, string field, object data) => value.GetType().GetField(field, Flags).SetValue(value, data);
        private static T Get<T>(object value, string field) => (T)value.GetType().GetField(field, Flags).GetValue(value);
        private static object New(string type, params object[] args) => Activator.CreateInstance(
            Executor.GetNestedType(type, BindingFlags.NonPublic), Flags, null, args, null);
        private static void Check(bool value, string message)
        { if (!value) throw new InvalidOperationException("DEFERRED_COMPILE_CONTRACT: " + message); }

        protected override void Begin(FlowCommittedPhase phase, FlowArgumentReader arguments)
        {
            if (arguments.Boolean("requireDeferred"))
            {
                var status = UStatusService.Current;
                Check(status == UStatus.PlayModeCompileDeferred || status == UStatus.PlayModePausedCompileDeferred,
                    "live continuation requires confirmed deferred compilation: " + status);
                Check(FlowRuntimeState.CanContinueFlow(), "confirmed deferred compilation continues the original Flow");
            }
            VerifyUnityFacts();
            VerifyFlowPolicy();
            VerifyActionWait();
            VerifyDeferredExitAdmission();
            VerifyStorageWait();
            VerifyExitBoundary();
            if (arguments.Boolean("requestDeferred"))
            {
                Check(UStatusService.Current == UStatus.PlayModeIdle && UStatusService.Snapshot.scriptCompilationDuringPlay == 1,
                    "live request requires stable PlayMode and RecompileAfterFinishedPlaying");
                // 此编译请求是用例声明的效果，只从执行器已提交的阶段调用一次。
                UnityEditor.Compilation.CompilationPipeline.RequestScriptCompilation();
            }
            Succeed();
        }

        private static void VerifyUnityFacts()
        {
            string root = Path.GetFullPath(Path.Combine(Application.dataPath, "../.upilot/cache/deferred-compile-fixtures", Guid.NewGuid().ToString("N")));
            long now = 100000;
            var owner = Activator.CreateInstance(typeof(UStatusService), Flags, null,
                new object[] { root, 123, 456L, (Func<long>)(() => ++now) }, null);
            UStatusSnapshot Read() => (UStatusSnapshot)Call(owner, "Read");
            var nativeType = typeof(UStatusService).Assembly.GetType("CodingRiver.UPilot.UStatusNativeCompiler")
                .GetNestedType("Facts", BindingFlags.NonPublic);
            void Sample(bool playing, bool paused, int policy, bool compiling = true, bool nativeAvailable = true)
            {
                var native = nativeAvailable
                    ? Activator.CreateInstance(nativeType, Flags, null, new object[] { compiling, false, false }, null)
                    : Activator.CreateInstance(nativeType);
                Call(owner, "ObserveFacts", playing, paused, playing, compiling, false, policy, false, false, native);
            }
            try
            {
                Sample(true, false, 1);
                Check(Read().status == UStatus.PlayModeCompileDeferred && Read().compileDeferred && Read().unityIsCompiling && !Read().compilerRunning,
                    "deferred native flag retains exact state and raw evidence");
                var facts = Call(UPilotBridge.Instance, "ReadEditorFacts", now, Read());
                Check(!Get<bool>(facts, "Item6"), "Bridge must not project deferred work as actual compilation");
                Sample(true, true, 1);
                Check(Read().status == UStatus.PlayModePausedCompileDeferred && Read().compileDeferred, "paused deferred compile");
                foreach (int policy in new[] { -1, 0, 2 })
                {
                    Sample(true, false, policy);
                    Check(Read().status == UStatus.PlayModeCompiling && !Read().compileDeferred, "other/unknown preference must not authorize deferral");
                }
                Sample(false, false, 1);
                Check(Read().status == UStatus.EditModeCompiling, "EditMode native flag remains busy");
                Sample(true, false, 1);
                Call(owner, "PlayModeChanged", PlayModeStateChange.ExitingPlayMode);
                Check(!Read().compileDeferred && Read().status == UStatus.ExitingPlayMode, "queued request preserves the actual mode transition");
                Sample(true, false, 1, nativeAvailable: false);
                Check(Read().status == UStatus.PlayModeCompiling, "unknown native compiler evidence remains conservative");
                Call(owner, "PlayModeChanged", PlayModeStateChange.EnteredPlayMode);
                Sample(true, false, 1);
                var context = new object();
                Call(owner, "CompilationStarted", context);
                Check(Read().status == UStatus.PlayModeCompiling && !Read().compileDeferred, "observed compiler overrides preference");
                facts = Call(UPilotBridge.Instance, "ReadEditorFacts", now, Read());
                Check(Get<bool>(facts, "Item6"), "Bridge projects actual compilation");
                Call(owner, "AssemblyFinished", "Fixture.dll", Array.Empty<UnityEditor.Compilation.CompilerMessage>());
                Call(owner, "CompilationFinished", context);
                Sample(true, false, 1, false, nativeAvailable: false);
                Check(Read().status == UStatus.PlayModeCompileReloadPending && Read().compileReloadPending, "compiler finished still waits for reload");
                Call(owner, "BeforeReload");
                Check(Read().status == UStatus.CompileDomainReloading, "compile reload remains blocked");
                Call(owner, "AfterReload");
                Sample(false, false, 1, false);
                Check(Read().status == UStatus.EditModeIdle, "reload completion restores fresh EditMode");
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
        }

        private static void VerifyDeferredExitAdmission()
        {
            foreach (UStatus status in Enum.GetValues(typeof(UStatus)))
            {
                bool deferred = status == UStatus.PlayModeCompileDeferred || status == UStatus.PlayModePausedCompileDeferred;
                Check((bool)Call(typeof(UPilotBridge), "IsDeferredPlayModeStop", "playmode.set", true, status) == deferred,
                    "explicit stop exception matches only deferred states: " + status);
                Check(!(bool)Call(typeof(UPilotBridge), "IsDeferredPlayModeStop", "playmode.set", false, status), "play/pause cannot use stop admission");
                Check(!(bool)Call(typeof(UPilotBridge), "IsDeferredPlayModeStop", "other.command", true, status), "other commands remain blocked");
            }
        }

        private static void VerifyFlowPolicy()
        {
            var service = typeof(FlowExecutionService);
            var observationType = service.GetNestedType("AdmissionObservation", BindingFlags.NonPublic);
            var contextType = observationType.GetField("context", Flags).FieldType;
            foreach (UStatus status in Enum.GetValues(typeof(UStatus)))
            {
                bool expected = status == UStatus.EditModeIdle || status == UStatus.EditModePausedIdle
                    || status == UStatus.PlayModeIdle || status == UStatus.PlayModePausedIdle
                    || status == UStatus.PlayModeCompileDeferred || status == UStatus.PlayModePausedCompileDeferred;
                Check((bool)Call(typeof(FlowRuntimeState), "Evaluate", status) == expected, "Flow status policy: " + status);
                string mode = status.ToString().Contains("Paused") ? "pause" : status.ToString().StartsWith("Play") ? "play" : "edit";
                var observation = Activator.CreateInstance(observationType, true);
                var context = Activator.CreateInstance(contextType, true);
                Set(context, "connected", true); Set(context, "authoritative", true); Set(context, "isStale", false);
                Set(context, "uStatusSnapshot", new UStatusSnapshot { status = status });
                Set(context, "playModeState", mode); Set(observation, "currentMode", mode); Set(observation, "context", context);
                // 旧的编译诊断不能推翻权威状态，包括 Unity isCompiling=true 的延期情况。
                Set(context, "isCompiling", true); Set(context, "verificationPending", true); Set(context, "compilePhase", "compiling");
                Set(observation, "isCompiling", true);
                var admission = Call(service, "CheckEditorAdmission", observation);
                Check(Get<bool>(admission, "ok") == expected, "all Flow admission paths share the status policy: " + status);
                if (expected) Check(Get<string>(admission, "code") == "", "allowed status has no compiling refusal");
            }
            Check(!(bool)Call(typeof(FlowRuntimeState), "Evaluate", (UStatus)int.MaxValue), "future statuses fail closed");
            Check(FlowRuntimeState.CanContinueFlow() == (bool)Call(typeof(FlowRuntimeState), "Evaluate", UStatusService.Current),
                "public API uses the fresh authoritative status");
        }

        private static void VerifyActionWait()
        {
            foreach (string refusal in new[] { "STEP_EDITOR_STATE_UNAVAILABLE", "STEP_EDITOR_UPDATING", "STEP_EDITOR_COMPILING", "STEP_MODE_TRANSITION_BUSY" })
            foreach (string stage in new[] { "Pending", "Executing", "Cleaning" })
            foreach (bool restoring in new[] { false, true })
            {
                var host = DispatchProxy.Create<IFlowV2ExecutorHost, AdmissionProxy>();
                var fixture = (AdmissionProxy)(object)host; fixture.Refusal = refusal;
                var registry = DispatchProxy.Create<IFlowStepRegistry, AdmissionProxy>();
                var executor = FlowStepExecutor.Create(registry, Path.Combine(fixture.Project, ".upilot/cache/unused-deferred-action"), host,
                    out var control, () => 100L);
                const string metadata = "{\"declared\":true,\"version\":1,\"argumentEncoding\":\"json\",\"argumentSchema\":{},\"inputSchema\":{},\"outputSchema\":{},"
                    + "\"supportsBoundInputs\":false,\"readOnly\":false,\"requirements\":[],\"allowedModes\":[],\"resourceClaims\":[],\"completionKind\":\"poll\",\"recoverySupport\":\"unsupported\"}";
                var action = new FlowAction("action", "fixture.action", "type", Guid.NewGuid().ToString("D"), "{}", "json", metadata, "{}", 1000, 1000, 100, false);
                var definition = new FlowCase("case", "{}", "{}", new FlowSequence("normal", new FlowNode[] { action }, 0), new FlowSequence("finally", Array.Empty<FlowNode>(), 0), 0);
                var plan = new FlowPlan("fixture", new[] { definition }, new FlowSuite(new[] { new FlowCaseSelection("selection", "case", "{}", 5000) }), "{}", "{}", "{}", 10000, 0, "{}", "hash");
                var record = new FlowStepRecord { instanceId = "original-instance", stage = stage, admissionStartedAtUtcMs = 10,
                    startedAtUtcMs = stage == "Pending" ? 0 : 20, cleanupStartedAtUtcMs = stage == "Cleaning" ? 30 : 0 };
                var parent = new FlowSuiteCheckpointV2 { suite = new FlowStepSuiteRun { cursor = 0, deadlineUtcMs = 10000,
                    serviceLifecycleId = "fixture-service", editorIdentity = "fixture-editor" }, activeChild = new FlowRunCheckpointV2 {
                    control = new FlowControlCheckpoint { caseId = "case" },
                    header = new FlowStepRun { cursor = 0, caseDeadlineUtcMs = 5000, steps = new List<FlowStepRecord> { record } },
                    occurrences = new[] { new FlowOccurrenceCheckpoint { recordIndex = 0, nodeId = "action", occurrenceId = record.instanceId, phase = "Normal" } } } };
                Set(executor, "_acceptedV2", parent); Set(executor, "_v2Plan", plan); Set(executor, "_v2RestoreNeeded", restoring);
                Set(executor, "_v2ExecuteReady", record.instanceId);
                try
                {
                    Call(executor, "V2TickActionCore"); Call(executor, "V2TickActionCore");
                    Check(ReferenceEquals(Get<object>(executor, "_acceptedV2"), parent) && record.stage == stage, "waiting preserves the accepted occurrence");
                    Check(Get<string>(executor, "_v2ExecuteReady") == record.instanceId && Get<bool>(executor, "_v2RestoreNeeded") == restoring,
                        "waiting consumes neither Execute nor Restore");
                    Check(record.admissionStartedAtUtcMs == 10 && record.cleanupStartedAtUtcMs == (stage == "Cleaning" ? 30 : 0), "original action budgets unchanged");
                    Check(Get<object>(executor, "_suiteStorageWork") == null && fixture.Errors.Count == 0, "temporary refusal is not an executor failure");
                    fixture.Compiling = true;
                    bool interrupted = false;
                    try { Call(executor, "V2TickActionCore"); }
                    catch (TargetInvocationException error) when (error.InnerException is InvalidOperationException failure
                        && failure.Message == "STEP_COMPILATION_STARTED") { interrupted = true; }
                    Check(interrupted, "actual compilation still interrupts before any callback");
                }
                finally { Set(executor, "_acceptedV2", null); Set(executor, "_v2Plan", null); control.Dispose(); }
            }
        }

        // Only an isolated Core instance and test-local completed Task are used here.
        // No live lifecycle state, current executor, SessionState or business callback is replaced.
        private static void VerifyStorageWait()
        {
            foreach (string refusal in new[] { "STEP_EDITOR_STATE_UNAVAILABLE", "STEP_EDITOR_UPDATING", "STEP_EDITOR_COMPILING", "STEP_MODE_TRANSITION_BUSY" })
            {
                var host = DispatchProxy.Create<IFlowV2ExecutorHost, AdmissionProxy>();
                var fixture = (AdmissionProxy)(object)host;
                var registry = DispatchProxy.Create<IFlowStepRegistry, AdmissionProxy>();
                var executor = FlowStepExecutor.Create(registry, Path.Combine(fixture.Project, ".upilot/cache/unused-deferred-store"), host,
                    out var control, () => 100L);
                var before = new FlowSuiteCheckpointV2 { commitId = "before", revision = 1,
                    suite = new FlowStepSuiteRun { suiteRunId = "suite", operationId = "operation" } };
                var candidate = new FlowSuiteCheckpointV2 { commitId = "after", revision = 2,
                    suite = new FlowStepSuiteRun { suiteRunId = "suite", operationId = "operation" } };
                int callbacks = 0;
                var transaction = New("V2StorageTransaction");
                Set(transaction, "Performance", new FlowPerformanceLedger(enabled: false)); // No timing samples in this admission-only fixture.
                Set(transaction, "ServiceId", "fixture-service"); Set(transaction, "EditorId", "fixture-editor");
                Set(transaction, "WorkId", "original-work"); Set(transaction, "WorkerId", "original-worker");
                Set(transaction, "PreviousCommitId", "before"); Set(transaction, "Revision", 2L); Set(transaction, "Deadline", 1000L);
                Set(transaction, "PermitIssued", true); Set(transaction, "ExpectedFenceRaw", "");
                Set(transaction, "Fence", new FlowV2SessionFence { suiteRunId = "suite", operationId = "operation" });
                Set(transaction, "AdoptedCallback", (Action)(() => callbacks++));
                var result = New("V2StorageResult"); Set(result, "Candidate", candidate);
                var task = typeof(Task).GetMethod("FromResult").MakeGenericMethod(result.GetType()).Invoke(null, new[] { result });
                Set(transaction, "NativeTask", task);
                Set(transaction, "Termination", New("V2TerminationReceipt", "original-worker", "original-work", 90L));
                var work = New("SuiteStorageWork"); Set(work, "v2", transaction); Set(work, "commitId", "after");
                Set(executor, "_acceptedV2", before); Set(executor, "_suiteStorageWork", work);
                fixture.Refusal = refusal;
                Call(executor, "TickV2SuiteStorage", work, true);
                Call(executor, "TickV2SuiteStorage", work, true);
                Check(!Get<bool>(work, "failed") && ReferenceEquals(Get<object>(executor, "_suiteStorageWork"), work), "temporary refusal must retain original slot: " + refusal);
                Check(ReferenceEquals(Get<object>(executor, "_acceptedV2"), before) && callbacks == 0, "no adoption or callback while busy");
                Check(Get<long>(transaction, "Deadline") == 1000 && ReferenceEquals(Get<object>(transaction, "NativeTask"), task), "same deadline and task");
                fixture.Refusal = null;
                Call(executor, "TickV2SuiteStorage", work, true);
                Check(Get<object>(executor, "_suiteStorageWork") == null && ReferenceEquals(Get<object>(executor, "_acceptedV2"), candidate), "original result adopted after recovery");
                Check(callbacks == 1 && fixture.Errors.Count == 0, "completion callback exactly once, no storage error: callbacks="
                    + callbacks + " errors=" + string.Join("; ", fixture.Errors));
                control.Dispose();
            }
        }

        private static void VerifyExitBoundary()
        {
            var exit = new FlowAction("exit", "upilot.enter_edit_mode", "type", Guid.NewGuid().ToString("D"), "{}", "json", "{}", "{}", 180000, 10000, 100, false);
            FlowSequence Sequence(string id, params FlowNode[] children) => new FlowSequence(id, children, 190000);
            FlowPlan Plan(params FlowNode[] children)
            {
                var definition = new FlowCase("case", "{}", "{}", Sequence("normal"), Sequence("finally", children), 190000);
                return new FlowPlan("fixture", new[] { definition }, new FlowSuite(new[] { new FlowCaseSelection("selection", "case", "{}", 190000) }), "{}", "{}", "{}", 600000, 190000, "{}", "hash");
            }
            var plan = Plan(exit);
            var record = new FlowStepRecord { instanceId = "instance", stage = "Executing", startedAtUtcMs = 1 };
            var occurrence = new FlowOccurrenceCheckpoint { recordIndex = 0, nodeId = "exit", occurrenceId = "instance", phase = "Finally" };
            var receipt = new FlowPhaseCheckpoint { occurrenceId = "instance", operation = "editor.mode.exitPlay", state = "Observed" };
            var parent = new FlowSuiteCheckpointV2 { suite = new FlowStepSuiteRun { cursor = 0 }, activeChild = new FlowRunCheckpointV2 {
                header = new FlowStepRun { cursor = 0, steps = new List<FlowStepRecord> { record } }, occurrences = new[] { occurrence }, phaseReceipts = new[] { receipt } } };
            object Boundary() => Call(Executor, "V2FinalEditModeExit", plan, parent);
            Check(ReferenceEquals(Boundary(), exit), "verified final exit can wait for compilation");
            var cleanup = new FlowAction("cleanup", "fixture.cleanup", "type", Guid.NewGuid().ToString("D"), "{}", "json", "{}", "{}", 1000, 1000, 100, false);
            plan = Plan(Sequence("group", exit, cleanup));
            Check(Boundary() == null, "cleanup after exit inside a StepGroup still has to run");
            plan = Plan(Sequence("group", exit), cleanup);
            Check(Boundary() == null, "cleanup after the StepGroup still has to run");
            plan = Plan(Sequence("group", new FlowIf("if", "{}", exit, null, 190000)));
            Check(Boundary() == null, "a conditional exit is not an unconditional final action");
            plan = Plan(Sequence("group", cleanup, Sequence("inner", exit)));
            Check(ReferenceEquals(Boundary(), exit), "observed final exit inside nested StepGroups can resume");
            occurrence.occurrenceId = "other"; Check(Boundary() == null, "another occurrence cannot use this receipt"); occurrence.occurrenceId = "instance";
            occurrence.loopAncestry = new[] { new FlowLoopCoordinateCheckpoint() }; Check(Boundary() == null, "an exit in a loop cannot resume"); occurrence.loopAncestry = null;
            receipt.state = "IntentCommitted"; Check(Boundary() == null, "unconfirmed exit cannot resume"); receipt.state = "Observed";
            occurrence.phase = "Normal"; Check(Boundary() == null, "business action cannot resume"); occurrence.phase = "Finally";
            parent.fixtureGroups = new[] { new FlowFixtureGroupCheckpoint() }; Check(Boundary() == null, "remaining shared fixture callbacks excluded"); parent.fixtureGroups = null;
            record.error = new FlowStepError { code = "fixture" }; Check(Boundary() == null, "failed exit cannot resume"); record.error = null;
            parent.activeChild.header.cursor = 1;
            Check(Boundary() == null, "a consumed cursor cannot prove an unfinished exit");
            record.stage = "Completed";
            Check(ReferenceEquals(Boundary(), exit), "final capture release and report may outlive the exit cursor");
            parent.suite.terminal = true; Check(Boundary() == null, "terminal run never resumes");
        }
    }

    public class AdmissionProxy : DispatchProxy
    {
        public string Refusal, Fence = "";
        public bool Compiling;
        public readonly List<Exception> Errors = new();
        public string Project => Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
        protected override object Invoke(MethodInfo method, object[] args) => method.Name switch {
            "RequireMainThread" => null,
            "get_ProjectRoot" => Project,
            "get_ServiceLifecycleId" => "fixture-service",
            "get_EditorIdentity" => "fixture-editor",
            "get_IsCompiling" => Compiling,
            "GetSessionString" => Fence,
            "SetSessionString" => Save((string)args[1]),
            "EncodeV2SessionFence" => JsonUtility.ToJson(args[0]),
            "DecodeV2SessionFence" => JsonUtility.FromJson<FlowV2SessionFence>((string)args[0]),
            "CheckAcceptedPlanAdmission" or "CheckAcceptedActionAdmission" or "CheckAcceptedObservationAdmission" => Refusal,
            "ReportDiagnosticFailure" => Error((Exception)args[0]),
            "ReportFailure" => Error((Exception)args[2]),
            _ => throw new NotSupportedException("Unexpected isolated fixture call: " + method.Name)
        };
        private object Save(string value) { Fence = value; return null; }
        private object Error(Exception value) { Errors.Add(value); return null; }
    }
}
#endif
