#if UNITY_EDITOR && UPILOT
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Acceptance
{
    // Targeted framework fixtures. No business Step is invoked outside the official Flow owner.
    public static class FlowBusyAcceptance
    {
        private const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
        private static object Call(string method, params object[] args) =>
            typeof(FlowExecutionService).GetMethod(method, Flags).Invoke(null, args);
        private static T Field<T>(object value, string name) => (T)value.GetType().GetField(name, Flags).GetValue(value);
        private static object Current() => Call("GetCurrentSnapshot");
        internal static void Require(bool value, string message)
        { if (!value) throw new InvalidOperationException("FLOW_BUSY_CONTRACT: " + message); }
        internal static void VerifyLiveBusy() => Require(Field<bool>(Current(), "busy"), "executing Step must be busy");

        internal static string VerifyFenceDecodeIsolation()
        {
            var registry = typeof(FlowExecutionService).GetProperty("Registry", Flags).GetValue(null);
            var type = typeof(FlowExecutionService).Assembly.GetType("CodingRiver.UPilot.Flow.FlowUnityExecutorHost", true);
            var host = (IFlowV2ExecutorHost)Activator.CreateInstance(type, Flags, null, new[] { registry, null, (object)false }, null);
            var fence = new FlowV2SessionFence {
                suiteRunId = "fixture-suite", operationId = "fixture-operation", serviceLifecycleId = "fixture-service",
                editorIdentity = "fixture-editor", commitId = "fixture-commit", storagePhase = "Acceptance", deadlineUtcMs = 10000,
                acceptanceOrigin = new FlowAcceptanceOrigin { suiteRunId = "fixture-suite", operationId = "fixture-operation",
                    serviceLifecycleId = "fixture-service", editorIdentity = "fixture-editor", commitId = "fixture-commit", deadlineUtcMs = 10000 },
                acceptanceCancel = new FlowAcceptanceCancelIntent { intentId = Guid.NewGuid().ToString("N"),
                    suiteRunId = "fixture-suite", operationId = "fixture-operation", commitId = "fixture-commit",
                    deadlineUtcMs = 10000, requestedAtUtcMs = 100 }
            };
            string raw = host.EncodeV2SessionFence(fence);
            Require(ReferenceEquals(raw, host.EncodeV2SessionFence(fence)), "exact successful encoding is reused");
            VerifyFenceEncodingScalars(type, fence);
            VerifyFenceOwnerCache(host, raw);
            var first = host.DecodeV2SessionFence(raw);
            first.deadlineUtcMs = 20000; first.acceptanceOrigin.deadlineUtcMs = 20000;
            first.acceptanceCancel.requestedAtUtcMs = 9000;
            var second = host.DecodeV2SessionFence(raw);
            Require(second.deadlineUtcMs == 10000 && second.acceptanceOrigin.deadlineUtcMs == 10000
                && second.acceptanceCancel.requestedAtUtcMs == 100, "cache must detach base and extension DTOs");
            Require(!ReferenceEquals(first, second) && !ReferenceEquals(first.acceptanceOrigin, second.acceptanceOrigin)
                && host.EncodeV2SessionFence(second) == raw, "exact wire roundtrip and detached returns");
            void Reject(string invalid)
            {
                bool rejected = false;
                try { host.DecodeV2SessionFence(invalid); }
                catch (Exception error) when (error is FormatException || error is System.Xml.XmlException
                    || error is System.Runtime.Serialization.SerializationException) { rejected = true; }
                Require(rejected, "changed malformed JSON must not reuse a previous decoded value");
            }
            Reject(raw.Substring(0, raw.Length - 1) + ",\"revision\":0}");
            Reject(raw.Replace("\"storageFormatVersion\":2", "\"storageFormatVersion\":0"));
            Reject(raw.Replace("\"revision\":0", "\"revision\":true"));
            Reject(raw.Replace("\"requestedAtUtcMs\":100", "\"requestedAtUtcMs\":10000"));
            Reject(raw.Replace("\"deadlineUtcMs\":10000", "\"deadlineUtcMs\":0"));
            Reject(raw.Substring(0, raw.Length - 1) + ",\"unexpected\":true}");
            Reject(raw.Substring(0, raw.Length - 1) + ",\"acceptanceOrigin\":{}}");
            Reject(raw.Replace("\"requestedAtUtcMs\":100", "\"requestedAtUtcMs\":\"100\""));
            Reject(new string('x', 65537));
            Require(host.DecodeV2SessionFence(raw).deadlineUtcMs == 10000, "rejection must not mutate the prior valid value");

            fence.acceptanceCancel = null; fence.acceptanceOrigin = null; fence.storagePhase = "ExecuteObservation";
            fence.revision = 2; fence.prepareDispatched = true; fence.writePermitted = true; fence.writeDispatched = true;
            fence.storageFailed = true; fence.storageWorkId = "work"; fence.workerIdentity = "worker";
            fence.terminationReceiptId = "terminated"; fence.preparedSha256 = new string('a', 64); fence.preparedByteCount = 64;
            fence.storageAbort = new FlowStorageAbortReceipt { code = "STEP_STOPPED_IMMEDIATELY", observedCommitId = fence.commitId,
                observedSha256 = fence.preparedSha256, observedByteCount = 64, observedRevision = 2,
                requestedAtUtcMs = 100, terminatedAtUtcMs = 200, releaseDeadlineUtcMs = 1000, reportDeadlineUtcMs = 2000 };
            string aborted = host.EncodeV2SessionFence(fence);
            VerifyFenceEncodingScalars(type, fence);
            fence.storageAbort.releaseDeadlineUtcMs = 1200;
            Require(host.DecodeV2SessionFence(host.EncodeV2SessionFence(fence)).storageAbort.releaseDeadlineUtcMs == 1200,
                "warm encoding observes changed abort extension");
            fence.storageAbort.releaseDeadlineUtcMs = 1000;
            host.DecodeV2SessionFence(aborted).storageAbort.releaseDeadlineUtcMs = 99999;
            Require(host.DecodeV2SessionFence(aborted).storageAbort.releaseDeadlineUtcMs == 1000, "abort extension must be detached");
            Reject(aborted.Replace("\"terminatedAtUtcMs\":200", "\"terminatedAtUtcMs\":20000"));
            fence.storageAbort = null;
            fence.taskTermination = new FlowTaskTerminationReceipt { scope = "Case", status = "Aborted", code = "fixture",
                detail = "fixture", observedCommitId = fence.commitId, observedSha256 = fence.preparedSha256,
                observedByteCount = 64, observedRevision = 2, finishedAtUtcMs = 300 };
            string terminated = host.EncodeV2SessionFence(fence);
            VerifyFenceEncodingScalars(type, fence);
            fence.taskTermination.finishedAtUtcMs = 400;
            Require(host.DecodeV2SessionFence(host.EncodeV2SessionFence(fence)).taskTermination.finishedAtUtcMs == 400,
                "warm encoding observes changed termination extension");
            fence.taskTermination.writerIsolation = "Unknown";
            bool invalidEncoding = false;
            try { host.EncodeV2SessionFence(fence); } catch (FormatException) { invalidEncoding = true; }
            Require(invalidEncoding, "malformed extension cannot borrow a warm encoding");
            fence.taskTermination.writerIsolation = "Terminated"; fence.taskTermination.finishedAtUtcMs = 300;
            Require(host.EncodeV2SessionFence(fence) == terminated, "rejected encoding cannot poison a restored value");
            host.DecodeV2SessionFence(terminated).taskTermination.finishedAtUtcMs = 99999;
            Require(host.DecodeV2SessionFence(terminated).taskTermination.finishedAtUtcMs == 300, "termination extension must be detached");
            Reject(terminated.Replace("\"writerIsolation\":\"Terminated\"", "\"writerIsolation\":\"Unknown\""));
            fence.taskTermination = null; fence.callbackDispatched = true; fence.callbackClaimId = "new-claim";
            fence.deadlineUtcMs = 9000;
            var changed = host.DecodeV2SessionFence(host.EncodeV2SessionFence(fence));
            Require(changed.callbackDispatched && changed.callbackClaimId == "new-claim" && changed.deadlineUtcMs == 9000
                && changed.taskTermination == null && changed.storageAbort == null, "new bytes retain new claims and original supplied deadline");
            Require(host.DecodeV2SessionFence(raw).deadlineUtcMs == 10000, "evicted bytes are revalidated correctly");
            var timer = System.Diagnostics.Stopwatch.StartNew();
            for (int index = 0; index < 64; index++) host.DecodeV2SessionFence(raw);
            return "{\"cachedReads\":64,\"elapsedMs\":" + timer.Elapsed.TotalMilliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + ",\"detachedExtensions\":4,\"malformedRejected\":11,\"liveSessionWrites\":0,\"ownerCacheVerified\":true}";
        }

        private static void VerifyFenceEncodingScalars(Type hostType, FlowV2SessionFence fence)
        {
            var snapshot = hostType.GetMethod("FenceExtensionValues", Flags);
            object[] Read() => (object[])snapshot.Invoke(null, new object[] { fence });
            var original = Read();
            foreach (object extension in new object[] { fence.acceptanceCancel, fence.acceptanceOrigin, fence.storageAbort, fence.taskTermination })
            {
                if (extension == null) continue;
                foreach (var field in extension.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance))
                {
                    object before = field.GetValue(extension);
                    object after = field.FieldType == typeof(string) ? (before == null ? "fixture" : null)
                        : field.FieldType == typeof(int) ? (object)((int)before + 1) : (long)before + 1;
                    try
                    {
                        field.SetValue(extension, after);
                        Require(!original.SequenceEqual(Read()), "encoding snapshot covers exact extension field: " + field.Name);
                    }
                    finally { field.SetValue(extension, before); }
                }
            }
            Require(original.SequenceEqual(Read()), "extension snapshots remain detached after caller mutation");
        }

        private static void VerifyFenceOwnerCache(IFlowV2ExecutorHost codec, string raw)
        {
            var host = new FixtureHost { Fence = raw, Codec = codec, AllowFixtureWrites = true };
            var core = ExecutorServices.CreateExecutor(new EmptyRegistry(), "unused-fence-fixture-" + Guid.NewGuid().ToString("N"),
                host, out var owner, () => 1000);
            using (owner)
            {
                var verify = core.GetType().GetMethod("RequireV2FenceRaw", Flags);
                var save = core.GetType().GetMethod("SaveV2Fence", Flags);
                void Verify(string expected) => verify.Invoke(core, new object[] { expected });
                void Reject(Action action, string code)
                {
                    Exception failure = null;
                    try { action(); } catch (TargetInvocationException error) { failure = error.InnerException; }
                    Require(failure != null && failure.Message.Contains(code), "owner fence rejection: " + code);
                }
                Verify(raw); Verify(raw);
                Require(host.DecodeCalls == 1 && host.EncodeCalls == 1 && host.SessionReads == 2,
                    "canonical reuse must still read Session on every check");
                host.Fence = raw + " ";
                Reject(() => Verify(raw), "FLOW_V2_SESSION_PREDECESSOR_CHANGED");
                Reject(() => Verify(host.Fence), "FLOW_V2_SESSION_PREDECESSOR_INVALID");
                host.Fence = raw;
                var changed = codec.DecodeV2SessionFence(raw);
                changed.callbackClaimId = "new-owner-claim";
                changed.acceptanceCancel = null; changed.acceptanceOrigin = null;
                changed.deadlineUtcMs = 9999;
                host.CorruptFixtureWrite = true;
                Reject(() => save.Invoke(core, new object[] { changed, raw }), "FLOW_V2_FENCE_READBACK_MISMATCH");
                Require(Field<string>(core, "_v2LastFenceRaw") == "", "failed write cannot publish a verified fence");
                Reject(() => Verify(host.Fence), "FLOW_V2_SESSION_PREDECESSOR_INVALID");
                host.Fence = raw; host.CorruptFixtureWrite = false;
                save.Invoke(core, new object[] { changed, raw });
                string accepted = Field<string>(core, "_v2LastFenceRaw");
                int reads = host.SessionReads, decodes = host.DecodeCalls;
                Verify(accepted);
                Require(host.SessionReads == reads + 1 && host.DecodeCalls == decodes,
                    "successful readback primes only exact canonical bytes");
                var observed = codec.DecodeV2SessionFence(accepted);
                Require(observed.deadlineUtcMs == 9999 && observed.callbackClaimId == "new-owner-claim"
                    && observed.acceptanceOrigin == null, "new claims, extension removal and supplied deadline preserved");
                var other = new FixtureHost { Fence = accepted, Codec = codec };
                var replacement = ExecutorServices.CreateExecutor(new EmptyRegistry(), "unused-replacement-" + Guid.NewGuid().ToString("N"),
                    other, out var replacementOwner, () => 1000);
                using (replacementOwner) verify.Invoke(replacement, new object[] { accepted });
                Require(other.DecodeCalls == 1 && other.EncodeCalls == 1, "replacement owner cannot inherit canonical validation");
            }
        }

        internal static string VerifyAdmissionProjection()
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var full = Current();
            double fullMs = timer.Elapsed.TotalMilliseconds;
            timer.Restart();
            var admission = Call("GetAdmissionSnapshot");
            double admissionMs = timer.Elapsed.TotalMilliseconds;
            foreach (string field in new[] { "initialized", "busy" })
                Require(Field<bool>(admission, field) == Field<bool>(full, field), "live admission " + field);
            Require(Field<string>(admission, "error") == Field<string>(full, "error"), "live admission error");
            var expected = Field<FlowStepSuiteRun>(full, "suite");
            var actual = Field<FlowStepSuiteRun>(admission, "suite");
            Require(expected != null && actual != null && expected.planHash == actual.planHash
                && expected.serviceLifecycleId == actual.serviceLifecycleId && expected.terminal == actual.terminal
                && expected.suiteRunId == actual.suiteRunId && expected.operationId == actual.operationId,
                "live accepted owner identity must be unchanged");
            Require(Field<FlowStepRun>(full, "run") != null && Field<FlowPlan>(full, "acceptedPlan") != null
                && Field<object>(full, "responsibility") != null && Field<object>(full, "control") != null
                && Field<object>(full, "occurrences") != null, "full diagnostics must remain available");
            foreach (string field in new[] { "run", "acceptedPlan", "responsibility", "control", "failure", "occurrences", "sourceBatch" })
                Require(Field<object>(admission, field) == null, "admission must not materialize " + field);

            var absent = Call("ObserveAdmission", null, "");
            Require(!Field<bool>(absent, "initialized") && !Field<bool>(absent, "busy")
                && Field<string>(absent, "error") == "STEP_SERVICE_INITIALIZING", "missing owner remains initializing");
            absent = Call("ObserveAdmission", null, "FLOW_INIT_FIXTURE_FAILURE:original detail");
            Require(Field<string>(absent, "error") == "FLOW_INIT_FIXTURE_FAILURE:original detail", "initialization detail preserved");

            var host = new FixtureHost();
            var core = ExecutorServices.CreateExecutor(new EmptyRegistry(), "unused-admission-fixture-" + Guid.NewGuid().ToString("N"),
                host, out var owner, () => 1000);
            using (owner)
            {
                var idle = Call("ObserveAdmission", core, "");
                Require(Field<bool>(idle, "initialized") && !Field<bool>(idle, "busy")
                    && Field<FlowStepSuiteRun>(idle, "suite") == null, "idle projection");
                // Populate only an isolated owner's historical DTOs. No live state or callbacks change.
                var historical = new FlowStepRun { terminal = true };
                for (int index = 0; index < 256; index++) historical.steps.Add(new FlowStepRecord {
                    instanceId = "fixture/" + index, checkpointJson = "{\"payload\":\"" + new string('x', 4096) + "\"}" });
                var suite = new FlowStepSuiteRun { terminal = true, planHash = "original", serviceLifecycleId = "fixture-life" };
                suite.caseRuns = new FlowStepSuiteCaseResult[256];
                for (int index = 0; index < suite.caseRuns.Length; index++)
                    suite.caseRuns[index] = new FlowStepSuiteCaseResult { runId = "history/" + index, detail = new string('x', 4096) };
                core.GetType().GetField("_run", Flags).SetValue(core, historical);
                core.GetType().GetField("_suite", Flags).SetValue(core, suite);
                timer.Restart();
                var projected = Call("ObserveAdmission", core, "");
                double largeProjectionMs = timer.Elapsed.TotalMilliseconds;
                Require(Field<FlowStepRun>(projected, "run") == null, "large history must not enter admission");
                Require(Field<FlowStepSuiteRun>(projected, "suite").caseRuns.Length == 0,
                    "Suite Case history must not enter the scalar identity projection");
                Field<FlowStepSuiteRun>(projected, "suite").planHash = "modified-copy";
                Require(core.SuiteState.planHash == "original", "projection must be detached from owner");
                core.GetType().GetField("_run", Flags).SetValue(core, null);
                core.GetType().GetField("_suite", Flags).SetValue(core, null);
                host.Fence = "{\"storageFormatVersion\":0}";
                owner.BeginRestoreWithSuiteProbe();
                var failed = Call("ObserveAdmission", core, "");
                Require(!Field<bool>(failed, "initialized") && !Field<bool>(failed, "busy")
                    && Field<string>(failed, "error") == "FLOW_V2_RESTORE_UNVERIFIED", "failed restore is not admitted");
                return "{\"fullSnapshotMs\":" + fullMs.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    + ",\"admissionSnapshotMs\":" + admissionMs.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    + ",\"largeHistoryProjectionMs\":" + largeProjectionMs.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    + ",\"historyRecords\":256,\"identityVerified\":true,\"detachedVerified\":true,\"diagnosticsPreserved\":true}";
            }
        }

        [Serializable] private sealed class Observation
        {
            public bool armed, started, finished, passed, idleObserved, requestScopesVerified;
            public string error = "", suiteRunId = "", operationId = "", outcome = "";
            public int samples;
            public List<string> transitions = new();
        }
        private static Observation _observation;
        private static double _deadline;
        private static string _lastTransition;

        // Test-only observer: no dispatch, cancellation, recovery, or executor advancement.
        public static string Arm()
        {
            Require(_observation?.armed != true, "previous observer still active");
            var before = Current();
            Require(Field<bool>(before, "initialized") && !Field<bool>(before, "busy"), "idle initialized owner required");
            IDisposable first = null, second = null;
            try
            {
                first = (IDisposable)Call("BeginPendingFlow", "busy-fixture-a-" + Guid.NewGuid().ToString("N"));
                second = (IDisposable)Call("BeginPendingFlow", "busy-fixture-b-" + Guid.NewGuid().ToString("N"));
                var pending = Current();
                Require(Field<bool>(pending, "busy") && Field<bool>(pending, "requestPending"), "preparation must be busy without an active Case");
                Require(!Field<bool>(Call("GetAdmissionSnapshot"), "busy"), "request must not reject its own admission");
                var window = typeof(FlowManagementWindow);
                var content = (GUIContent)window.GetMethod("ExecutionStatusContent", Flags).Invoke(null, new[] { pending });
                Require(content.text.Contains("运行请求"), "pending UI must not show the previous Case as running");
                Require(!(bool)window.GetMethod("CanInspectExecution", Flags).Invoke(null, new[] { pending }), "pending request must not follow historical Case");
                first.Dispose(); first = null;
                Require(Field<bool>(Current(), "busy"), "remaining request still owns activity");
            }
            finally { first?.Dispose(); second?.Dispose(); }
            Require(!Field<bool>(Current(), "busy"), "all request scopes must release activity");
            _observation = new Observation { armed = true, requestScopesVerified = true };
            _deadline = EditorApplication.timeSinceStartup + 180;
            _lastTransition = null;
            EditorApplication.update += Observe;
            return ReadObservation();
        }

        private static void Observe()
        {
            try
            {
                if (EditorApplication.timeSinceStartup >= _deadline) throw new TimeoutException("FLOW_BUSY_OBSERVATION_DEADLINE");
                var snapshot = Current();
                bool busy = Field<bool>(snapshot, "busy"), pending = Field<bool>(snapshot, "requestPending");
                var suite = Field<FlowStepSuiteRun>(snapshot, "suite");
                var run = Field<FlowStepRun>(snapshot, "run");
                string error = Field<string>(snapshot, "error");
                if (busy) _observation.started = true;
                if (busy && suite?.terminal == true && _observation.suiteRunId.Length == 0)
                    Require(pending, "new acceptance must not present its terminal predecessor as current execution");
                if (suite != null && !suite.terminal && busy && !pending)
                {
                    if (_observation.suiteRunId.Length == 0)
                    { _observation.suiteRunId = suite.suiteRunId; _observation.operationId = suite.operationId; }
                    Require(_observation.suiteRunId == suite.suiteRunId, "observer must retain original Suite");
                }
                string transition = busy + ":" + pending + ":" + suite?.stage + ":" + suite?.cursor + ":" + run?.stage;
                if (transition != _lastTransition)
                {
                    Require(_observation.transitions.Count < 128, "bounded observation limit exceeded");
                    _observation.transitions.Add(transition); _lastTransition = transition;
                }
                _observation.samples++;
                Require(string.IsNullOrEmpty(error), "live executor fault: " + error);
                if (_observation.started && !busy)
                {
                    Require(suite?.suiteRunId == _observation.suiteRunId && suite.terminal,
                        "Busy dropped before the original Suite committed its terminal result");
                    _observation.outcome = suite.status;
                    _observation.idleObserved = true;
                    _observation.passed = true;
                    Finish();
                }
            }
            catch (Exception error)
            {
                _observation.error = error.ToString();
                Debug.LogException(error);
                Finish();
            }
        }
        private static void Finish()
        {
            EditorApplication.update -= Observe;
            _observation.armed = false; _observation.finished = true;
        }
        public static string ReadObservation() => JsonUtility.ToJson(_observation ?? new Observation());
        public static string ReadCurrent() => JsonUtility.ToJson(Current());

        private static IFlowExecutorServices ExecutorServices =>
            (IFlowExecutorServices)typeof(FlowJsonStepBase).Assembly
                .GetType("CodingRiver.UPilot.Flow.FlowServiceBinding", true)
                .GetMethod("RequireService", Flags).MakeGenericMethod(typeof(IFlowExecutorServices))
                .Invoke(null, Array.Empty<object>());

        internal static void VerifyCoreContracts()
        {
            VerifyStorageWake();
            var idleHost = new FixtureHost();
            var idleCore = ExecutorServices.CreateExecutor(new EmptyRegistry(), "unused-idle-fixture-" + Guid.NewGuid().ToString("N"),
                idleHost, out var idleOwner, () => 1000);
            using (idleOwner)
            {
                idleOwner.Tick();
                idleOwner.Tick();
                Require(idleCore.State == null && idleCore.SuiteState == null && !idleCore.Busy
                    && !((IFlowExecutorUpdateSource)idleCore).RequiresTick,
                    "idle owner ticks must not create a run or require further work");
                idleOwner.Dispose();
                idleOwner.Tick();
                Require(idleCore.State == null && idleCore.SuiteState == null && !idleCore.Busy
                    && !((IFlowExecutorUpdateSource)idleCore).RequiresTick && idleHost.Failures.Count == 0,
                    "disposed idle owner observation must remain empty and diagnostic-free");
            }
            var host = new FixtureHost { Fence = "{\"storageFormatVersion\":0}" };
            var core = ExecutorServices.CreateExecutor(new EmptyRegistry(), "unused-busy-fixture-" + Guid.NewGuid().ToString("N"),
                host, out var owner, () => 1000);
            using (owner)
            {
                owner.BeginRestoreWithSuiteProbe();
                Require(core.InitialRecoveryError == "FLOW_V2_RESTORE_UNVERIFIED", "real malformed fence must fail restoration");
                Require(!core.Busy && !core.InitialRecoveryPending, "failed recovery is not an active execution");
                Require(!((IFlowExecutorUpdateSource)core).RequiresTick, "failed restore without worker must stop pumping");
                Require(((IFlowResettableExecutor)core).HasResettableWork, "fault evidence remains resettable");
                Require(host.Failures.Count == 1 && host.Fence == "{\"storageFormatVersion\":0}", "preserve original fault and fence");
                owner.Tick();
                owner.Tick();
                Require(!core.Busy && !((IFlowExecutorUpdateSource)core).RequiresTick
                    && core.InitialRecoveryError == "FLOW_V2_RESTORE_UNVERIFIED" && host.Failures.Count == 1,
                    "failed recovery observation must preserve the original fault without reviving work");
                bool rejected = false;
                try { ((IFlowV2Executor)core).StartAccepted(null, "rejected-busy-fixture"); }
                catch (InvalidOperationException error) { rejected = error.Message == "FLOW_V2_RESTORE_UNVERIFIED"; }
                Require(rejected, "idle failed owner must still reject a new start before reading its plan");
                rejected = false;
                try { owner.BeginRestoreWithSuiteProbe(); }
                catch (InvalidOperationException error) { rejected = error.Message == "FLOW_V2_RESTORE_UNVERIFIED"; }
                Require(rejected && host.Failures.Count == 1, "query/recovery must not revive the failed owner");
            }
            for (int disposed = 0; disposed < 2; disposed++)
            {
                host = new FixtureHost();
                core = ExecutorServices.CreateExecutor(new EmptyRegistry(), "unused-history-fixture-" + Guid.NewGuid().ToString("N"),
                    host, out owner, () => 1000);
                var gate = new TaskCompletionSource<FlowStepSuiteRun>();
                using (owner)
                {
                    owner.SuiteHistoryDispatch = _ => gate.Task;
                    string id = Guid.NewGuid().ToString("N");
                    try
                    {
                        var pending = core.HistoricalSuite(id, "history-fixture");
                        Require(!gate.Task.IsCompleted && pending.stage == "LoadingHistory", "history must actually be suspended");
                        if (disposed != 0) owner.Dispose();
                        Require(!core.Busy && ((IFlowExecutorUpdateSource)core).RequiresTick,
                            "history observation needs Tick without occupying execution");
                        gate.SetCanceled();
                        owner.Tick();
                        Require(!core.Busy && !((IFlowExecutorUpdateSource)core).RequiresTick, "completed observer must stop pumping");
                        Require(core.HistoricalSuite(id, "history-fixture").stage == "HistoryUnverified",
                            "late history failure must remain observable");
                    }
                    finally { gate.TrySetCanceled(); owner.Tick(); }
                }
            }
        }

        private sealed class QueuedFixtureContext : System.Threading.SynchronizationContext
        {
            internal readonly Queue<Action> Pending = new();
            internal bool RejectPost;
            public override void Post(System.Threading.SendOrPostCallback callback, object state)
            {
                if (RejectPost) throw new InvalidOperationException("fixture-post-rejected");
                Pending.Enqueue(() => callback(state));
            }
            internal void Drain()
            {
                int count = Pending.Count;
                for (int index = 0; index < count; index++) Pending.Dequeue()();
            }
        }
        private static void VerifyStorageWake()
        {
            foreach (var stable in new[] { UStatus.EditModeIdle, UStatus.PlayModeIdle, UStatus.PlayModePausedIdle })
            {
                Require(!(bool)Call("DeferUpdateForModeTransition", stable, false, false), "stable EditMode keeps pumping");
                Require(!(bool)Call("DeferUpdateForModeTransition", stable, true, true), "stable PlayMode keeps pumping");
                Require((bool)Call("DeferUpdateForModeTransition", stable, false, true), "native enter request vetoes a stale idle snapshot");
                Require((bool)Call("DeferUpdateForModeTransition", stable, true, false), "native exit request vetoes a stale idle snapshot");
            }
            foreach (var transition in new[] { UStatus.EnteringPlayMode, UStatus.ExitingPlayMode,
                UStatus.DomainReloading, UStatus.CompileDomainReloading, UStatus.PlayModeDomainReloading })
                Require((bool)Call("DeferUpdateForModeTransition", transition, true, true),
                    "native equality cannot override the owner's transition or reload");
            var registry = typeof(FlowExecutionService).GetProperty("Registry", Flags).GetValue(null);
            var type = typeof(FlowExecutionService).Assembly.GetType("CodingRiver.UPilot.Flow.FlowUnityExecutorHost", true);
            var host = Activator.CreateInstance(type, Flags, null, new[] { registry, null, (object)false }, null);
            var previous = System.Threading.SynchronizationContext.Current;
            var context = new QueuedFixtureContext();
            int updates = 0, predicateReads = 0;
            bool original = true;
            try
            {
                System.Threading.SynchronizationContext.SetSynchronizationContext(context);
                type.GetField("StorageReady", Flags).SetValue(host, (Action)(() => updates++));
                var capturePost = type.GetMethod("CaptureStoragePost", Flags);
                var post = (Action<Action>)capturePost.Invoke(null, new object[] { context, null });
                var create = type.GetMethod("CreateStorageWake", Flags);
                var wake = (Action)create.Invoke(host, new object[] {
                    (Func<bool>)(() => { predicateReads++; return original; }), post });
                wake(); wake();
                Require(context.Pending.Count == 1 && updates == 0 && predicateReads == 0,
                    "readiness is coalesced and never executes or reads owner state inline");
                context.Drain();
                Require(updates == 1 && predicateReads == 1, "original owner receives one notification");
                wake(); original = false; context.Drain();
                Require(updates == 1, "stale worker notification cannot advance replacement work");
                original = true; wake(); type.GetField("StorageReady", Flags).SetValue(host, null); context.Drain();
                Require(updates == 1, "disposed binding cannot receive a queued wake");
                type.GetField("StorageReady", Flags).SetValue(host, (Action)(() => updates++));
                context.RejectPost = true;
                bool rejected = false;
                try { wake(); } catch (InvalidOperationException error) { rejected = error.Message == "fixture-post-rejected"; }
                Require(rejected && context.Pending.Count == 0 && updates == 1, "failed Post dispatches nothing");
                context.RejectPost = false; wake(); context.Drain();
                Require(updates == 2, "a later independent readiness signal is not lost after Post failure");
                System.Threading.SynchronizationContext.SetSynchronizationContext(null);
                Require(capturePost.Invoke(null, new object[] { null, null }) == null,
                    "unsupported scheduler and missing context preserve ordinary owner pumping");
                Require(type.GetField("ScheduleStorageWake", Flags).GetValue(null) != null,
                    "supported Editor must bind the exact one-shot tick signature");
                int schedules = 0;
                Action scheduled = null;
                Func<EditorApplication.CallbackFunction, double, Action> schedule = (callback, delay) => {
                    Require(delay == 0, "storage readiness has no artificial delay");
                    schedules++; scheduled = callback.Invoke; return () => scheduled = null;
                };
                var immediatePost = (Action<Action>)capturePost.Invoke(null, new object[] { context, schedule });
                var signaled = (Action)create.Invoke(host, new object[] { (Func<bool>)(() => original), immediatePost });
                signaled(); signaled();
                Require(schedules == 1 && updates == 2 && context.Pending.Count == 0,
                    "one-shot tick coalesces without depending on the regular context pump");
                scheduled();
                Require(updates == 3, "signaled tick still enters only the original owner callback");
            }
            finally { System.Threading.SynchronizationContext.SetSynchronizationContext(previous); }
        }

        private sealed class EmptyRegistry : IFlowStepRegistry
        {
            public IReadOnlyList<FlowDiagnostic> Diagnostics => Array.Empty<FlowDiagnostic>();
            public FlowStepDescriptor[] Catalog() => Array.Empty<FlowStepDescriptor>();
            public bool TryGet(string id, out FlowStepDescriptor descriptor) { descriptor = null; return false; }
            public IFlowStep Create(string id) => throw new NotSupportedException();
            public FlowStepValidation ValidatePlan(FlowStepValidationRequest request, IFlowPlanValidationHost host) => throw new NotSupportedException();
        }
        private sealed class FixtureHost : IFlowV2ExecutorHost
        {
            public string Fence = "";
            public IFlowV2ExecutorHost Codec;
            public bool AllowFixtureWrites, CorruptFixtureWrite;
            public int DecodeCalls, EncodeCalls, SessionReads;
            public string CheckAcceptedPlanAdmission(IFlowExecutor executor, FlowPlan plan) => throw new NotSupportedException();
            public string CheckAcceptedObservationAdmission(IFlowExecutor executor, FlowPlan plan) => throw new NotSupportedException();
            public string CheckAcceptedActionAdmission(IFlowExecutor executor, FlowAction action, FlowStepMetadata metadata, bool restoring) => throw new NotSupportedException();
            public Func<bool> CaptureWorkerEligibility(string serviceLifecycleId, string editorIdentity) => throw new NotSupportedException();
            public IFlowV2NativeResources NativeResources => throw new NotSupportedException();
            public string EncodeV2SessionFence(FlowV2SessionFence fence) { EncodeCalls++; return Codec.EncodeV2SessionFence(fence); }
            public FlowV2SessionFence DecodeV2SessionFence(string json) { DecodeCalls++; return Codec.DecodeV2SessionFence(json); }
            public readonly List<Exception> Failures = new();
            public bool IsCompiling => false;
            public void RequireMainThread() { }
            public string CheckPlanAdmission(IFlowExecutor executor, FlowStepPlan plan) => throw new NotSupportedException();
            public string ServiceLifecycleId => "busy-fixture";
            public string ProjectRoot => Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            public string FlowReportsDirectory => ProjectRoot;
            public string DiagnosticObservationSource => "busy-fixture";
            public IFlowReportCodec ReportCodec => throw new NotSupportedException();
            public IFlowGizmosAccess GizmosAccess => throw new NotSupportedException();
            public FlowStepValidation ValidatePlan(FlowStepPlan plan) => throw new NotSupportedException();
            public string CheckCurrentStepAdmission(FlowStepMetadata metadata) => throw new NotSupportedException();
            public string CheckRestoreAdmission(FlowStepMetadata metadata, out bool compilationStarted) => throw new NotSupportedException();
            public IDisposable EnterCallback(IFlowExecutor executor, bool writable, Action onCompilationStarted) => throw new NotSupportedException();
            public Exception CreateStepFailure(string code, string message, Exception exception) => throw new NotSupportedException();
            public FlowStepPlan ClonePlan(FlowStepPlan plan) => throw new NotSupportedException();
            public FlowStepRun CloneRun(FlowStepRun run) => throw new NotSupportedException();
            public string EncodeValidation(FlowStepValidation value) => throw new NotSupportedException();
            public string EncodeGizmos(FlowGizmosObservation value) => throw new NotSupportedException();
            public string EncodeBoundInputSource(FlowBoundInputSource value) => throw new NotSupportedException();
            public string EncodeCompilationDiagnostic(FlowCompilationDiagnostic value) => throw new NotSupportedException();
            public string EncodeFinallyFailureDiagnostic(FlowFinallyFailureDiagnostic value) => throw new NotSupportedException();
            public string EncodeErrors(FlowStepError[] items) => throw new NotSupportedException();
            public IFlowOwnedCapture CreateOwnedCapture(string path, string runId, bool restore) => throw new NotSupportedException();
            public IFlowEvidenceSession BorrowCapture(string sessionId) => throw new NotSupportedException();
            public void VerifyStoppedCapture(IFlowCaptureObservation manifest) => throw new NotSupportedException();
            public string CaptureManifestPath(string sessionId) => throw new NotSupportedException();
            public IFlowConsoleCollector CreateConsoleCollector(string sessionId, long from, long to) => throw new NotSupportedException();
            public IFlowSnapshotAccess CreateSnapshotAccess(FlowSnapshotResourceState state, Action<FlowSnapshotResourceState, bool> commit, Func<long> clock) => throw new NotSupportedException();
            public void CloseDiagnostics(string runId) { }
            public void ReportFailure(string category, string message, Exception exception, string scope, bool terminal) => Failures.Add(exception);
            public void ReportWarning(string category, string message, string scope) => throw new NotSupportedException();
            public void ReportDiagnosticFailure(Exception exception) => Failures.Add(exception);
            public string SerializePlanHashProjection(FlowStepPlan value, int gizmosPolicyVersion) => throw new NotSupportedException();
            public string SerializeStepRun(FlowStepRun value, bool pretty) => throw new NotSupportedException();
            public FlowStepRun DeserializeStepRun(string json) => throw new NotSupportedException();
            public string SerializeSuiteRun(FlowStepSuiteRun value, bool pretty) => throw new NotSupportedException();
            public FlowStepSuiteRun DeserializeSuiteRun(string json) => throw new NotSupportedException();
            public string SerializeSuiteEnvelope(FlowSuiteRunEnvelope value, bool pretty) => throw new NotSupportedException();
            public FlowSuiteRunEnvelope DeserializeSuiteEnvelope(string json) => throw new NotSupportedException();
            public string SerializeSuitePlan(FlowStepSuitePlan value, bool pretty) => throw new NotSupportedException();
            public string SerializeSuiteRequest(FlowStepSuiteRequest value) => throw new NotSupportedException();
            public string SerializeAcceptance(FlowStepSuiteAcceptanceSnapshot value) => throw new NotSupportedException();
            public string SerializeMetadata(FlowStepMetadata value) => throw new NotSupportedException();
            public FlowStepMetadata DeserializeMetadata(string json) => throw new NotSupportedException();
            public string EditorIdentity => "busy-fixture-editor";
            public string GetSessionString(string key, string defaultValue) { SessionReads++; return Fence.Length == 0 ? defaultValue : Fence; }
            public void SetSessionString(string key, string value)
            {
                if (!AllowFixtureWrites) throw new InvalidOperationException("Fixture must not change fences");
                Fence = value + (CorruptFixtureWrite ? " " : "");
            }
            public void EraseSessionString(string key) => throw new InvalidOperationException("Fixture must not erase fences");
        }
    }
    [FlowStep("acceptance.flow_busy_contract", Subtitle = "验证忙碌执行准入", Description = "验证忙碌状态、恢复失败后的执行准入，以及后台观察行为。")]
    public sealed class FlowBusyContractStep : FlowJsonStepBase
    {
        protected override void Begin(FlowCommittedPhase phase, FlowArgumentReader arguments)
        {
            FlowBusyAcceptance.VerifyLiveBusy();
            FlowBusyAcceptance.VerifyCoreContracts();
            Succeed();
        }
    }
    [FlowStep("acceptance.flow_fence_decode_contract", Subtitle = "验证执行隔离标识解析", Description = "验证按原始字节解析执行隔离标识、所有已分离的扩展数据，以及不写入 Session 的严格拒绝行为。")]
    public sealed class FlowFenceDecodeContractStep : FlowJsonStepBase
    {
        protected override FlowArgumentSchema Outputs => new FlowArgumentSchema().String("observation", maxLength: 2048);
        protected override void Begin(FlowCommittedPhase phase, FlowArgumentReader arguments)
        {
            Output(phase, "observation", FlowBusyAcceptance.VerifyFenceDecodeIsolation());
            Succeed();
        }
    }
    [FlowStep("acceptance.flow_admission_projection_contract", Subtitle = "验证执行准入状态展示", Description = "验证新鲜准入事实、分离的身份数据，以及保留完整诊断且不复制 Case 历史的展示。")]
    public sealed class FlowAdmissionProjectionContractStep : FlowJsonStepBase
    {
        protected override FlowArgumentSchema Outputs => new FlowArgumentSchema().String("observation", maxLength: 2048);
        protected override void Begin(FlowCommittedPhase phase, FlowArgumentReader arguments)
        {
            string result = FlowBusyAcceptance.VerifyAdmissionProjection();
            Output(phase, "observation", result);
            Succeed();
        }
    }
    [FlowStep("acceptance.flow_busy_expected_failure", Subtitle = "触发忙碌验收预期失败", Description = "主动触发业务失败，用于验收忙碌状态下的执行收尾。")]
    public sealed class FlowBusyExpectedFailureStep : FlowJsonStepBase
    {
        protected override void Begin(FlowCommittedPhase phase, FlowArgumentReader arguments)
        {
            FlowBusyAcceptance.VerifyLiveBusy();
            Debug.LogError("FLOW_BUSY_EXPECTED_BUSINESS_FAILURE: deliberate acceptance fixture");
            Fail("FLOW_BUSY_EXPECTED_BUSINESS_FAILURE", "Deliberate business failure; framework must finish and release Busy.");
        }
    }
}
#endif
