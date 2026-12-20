using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using CodingRiver.UPilot.Flow.Editor;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.TestTools.TestRunner.Api;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Flow.Providers.UIToolkitTestFramework
{
    internal sealed partial class FlowNUnitInvocationProvider : IFlowManagedFixtureInvocationProvider
    {
        // These are native caller resources, not a Case/Step scheduler. The only pump is
        // the original Core owner's Tick, under the exact real UnityTest credential.
        private sealed class ManagedBinding
        {
            internal readonly FlowInvocationIdentity Identity;
            internal readonly HashSet<string> Groups;
            internal NativeJob Job;
            internal readonly HashSet<string> Released = new(StringComparer.Ordinal);
            internal ManagedBinding(FlowInvocationIdentity identity, string[] groups)
            { Identity = identity; Groups = new HashSet<string>(groups, StringComparer.Ordinal); }
        }
        private static readonly ConditionalWeakTable<IFlowExecutor, ManagedBinding> Managed = new();
        private static NativeJob ActiveJob;
        private static readonly MethodInfo IsRunActive = typeof(TestRunnerApi).GetMethod("IsRunActive",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, Type.EmptyTypes, null);
        private static readonly MethodInfo IsRunning = typeof(TestRunnerApi).GetMethod("IsRunning",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(string) }, null);

        public string CheckManagedStart()
        {
            RequireMainThread();
            if (CurrentInvocation?.MatchesCurrentContext == true) return "";
            if (IsRunActive?.ReturnType != typeof(bool) || IsRunning?.ReturnType != typeof(bool))
                return "FLOW_NUNIT_RUNNER_OBSERVATION_UNAVAILABLE";
            if (EditorApplication.isPlayingOrWillChangePlaymode) return "FLOW_NUNIT_REAL_EDITMODE_UNITYTEST_REQUIRED";
            return ActiveJob != null || (bool)IsRunActive.Invoke(null, null) ? "FLOW_NUNIT_RUNNER_OCCUPIED" : "";
        }

        public void BindManaged(IFlowExecutor executor, FlowInvocationIdentity identity, string[] groupIds)
        {
            RequireMainThread();
            if (Managed.TryGetValue(executor, out var previous))
            {
                if (previous.Identity.Matches(identity) || previous.Job != null && !previous.Job.Released)
                    throw new InvalidOperationException("FLOW_NUNIT_ORIGIN_ALREADY_BOUND");
                Managed.Remove(executor);
            }
            if (CurrentInvocation?.MatchesCurrentContext == true) { Bind(executor, identity); return; }
            string refusal = CheckManagedStart();
            if (!string.IsNullOrEmpty(refusal)) throw new InvalidOperationException(refusal);
            Managed.Add(executor, new ManagedBinding(identity, groupIds));
        }

        private static FlowFixtureGroupSnapshot Needed(ManagedBinding binding, FlowFixtureSnapshot snapshot) =>
            snapshot?.Groups.FirstOrDefault(group => binding.Groups.Contains(group.GroupId)
                && (group.State == "Acquiring" || group.State == "Ready" || group.State == "Releasing"));

        public FlowInvocationDisposition CheckScoped(IFlowExecutor executor, FlowInvocationIdentity identity,
            FlowFixtureSnapshot fixtures)
        {
            RequireMainThread();
            if (!Managed.TryGetValue(executor, out var binding)) return Check(executor, identity);
            if (!binding.Identity.Matches(identity)) return FlowInvocationDisposition.Revoked;
            var job = binding.Job;
            if (job?.Failure != null) return job.Released
                ? FlowInvocationDisposition.Revoked : FlowInvocationDisposition.ReleaseUnverified;
            if (job != null && !job.Released)
            {
                if (job.StopRequested || job.Lease == null) return FlowInvocationDisposition.Deferred;
                return Check(executor, identity);
            }
            var needed = Needed(binding, fixtures);
            if (needed == null) return FlowInvocationDisposition.NotRequired;
            // A released activation can never be reacquired by a stale graph or callback.
            return binding.Released.Contains(needed.ActivationId)
                ? FlowInvocationDisposition.Revoked : FlowInvocationDisposition.Deferred;
        }

        public void Advance(IFlowExecutor executor, FlowInvocationIdentity identity, FlowFixtureSnapshot fixtures,
            bool ending, long now, Action continueOriginalOwner)
        {
            RequireMainThread();
            if (!Managed.TryGetValue(executor, out var binding)) return; // Explicit FlowNUnit caller retains its existing lifetime.
            if (!binding.Identity.Matches(identity)) throw new InvalidOperationException("FLOW_NUNIT_ORIGINAL_PARENT_CHANGED");
            var job = binding.Job;
            if (job != null && !job.Released)
            {
                var original = fixtures?.Groups.SingleOrDefault(group => group.GroupId == job.GroupId
                    && group.ActivationId == job.ActivationId);
                job.StopRequested |= ending || original == null || original.State == "Completed" || original.State == "Unverified";
                long deadline = original?.State == "Acquiring" ? original.AcquireDeadlineUtcMs
                    : original?.ReleaseDeadlineUtcMs > 0 ? original.ReleaseDeadlineUtcMs : identity.DeadlineUtcMs;
                job.ObservationDeadlineUtcMs = deadline;
                if (now >= deadline && !job.Released) job.Fail("FLOW_NUNIT_ORIGINAL_HOST_DEADLINE_EXPIRED");
                try { job.ObserveRelease(); }
                catch (Exception error) { job.Fail("FLOW_NUNIT_ORIGINAL_HOST_RELEASE_UNVERIFIED", error); }
                if (job.Released) binding.Released.Add(job.ActivationId);
                return; // A release and a new dispatch never occur in one owner call.
            }
            if (ending || job?.Failure != null) return;
            var required = Needed(binding, fixtures);
            if (required == null) return;
            if (required.State != "Acquiring" || string.IsNullOrEmpty(required.ActivationId)
                || binding.Released.Contains(required.ActivationId))
                throw new InvalidOperationException("FLOW_NUNIT_ORIGINAL_ACQUIRE_RECEIPT_REQUIRED");
            if (now >= required.AcquireDeadlineUtcMs) throw new TimeoutException("FLOW_NUNIT_ORIGINAL_HOST_DEADLINE_EXPIRED");
            var next = new NativeJob(executor, identity, required, continueOriginalOwner);
            binding.Job = next; // Record once before any native side effect, including an uncertain Execute.
            next.Launch();
        }

        internal static IEnumerator RunManagedHost()
        {
            RequireMainThread();
            var job = ActiveJob ?? throw new InvalidOperationException("FLOW_NUNIT_HOST_REQUEST_REQUIRED");
            if (job.Consumed) throw new InvalidOperationException("FLOW_NUNIT_HOST_REQUEST_ALREADY_CONSUMED");
            job.Consumed = true;
            // Flow owns business log policies and continue-on-failure. This infrastructure
            // host must not let UTF abort the owner on a business Error between yields.
            // Native host exceptions still fail this test; all logs remain visible to Flow.
            bool priorIgnore = LogAssert.ignoreFailingMessages;
            LogAssert.ignoreFailingMessages = true;
            try
            {
                job.Lease = Capture();
                job.Lease.Bind(job.Executor, job.Identity);
                while (!job.StopRequested)
                {
                    using (job.Lease.Enter()) job.ContinueOriginalOwner();
                    if (!job.StopRequested) yield return null;
                }
            }
            finally
            {
                job.Lease?.Revoke();
                LogAssert.ignoreFailingMessages = priorIgnore;
            }
        }

        private sealed class NativeJob : ICallbacks
        {
            internal readonly IFlowExecutor Executor;
            internal readonly FlowInvocationIdentity Identity;
            internal readonly string GroupId, ActivationId;
            internal readonly Action ContinueOriginalOwner;
            internal Lease Lease;
            internal bool Consumed, StopRequested, Released;
            internal string Failure;
            private TestRunnerApi _api;
            private string _runGuid;
            private bool _finished;
            internal long ObservationDeadlineUtcMs;
            private readonly string _receiptKey;
            private readonly FlowStepDiagnostics _diagnostics;
            [Serializable] private sealed class Receipt
            {
                public string suiteRunId, operationId, activationId, runGuid, state, error;
                public long deadlineUtcMs;
            }
            internal NativeJob(IFlowExecutor executor, FlowInvocationIdentity identity, FlowFixtureGroupSnapshot group, Action pump)
            {
                Executor = executor; Identity = identity; GroupId = group.GroupId; ActivationId = group.ActivationId;
                _diagnostics = FlowStepDiagnostics.Capture(operationId: identity.OperationId);
                ContinueOriginalOwner = pump;
                ObservationDeadlineUtcMs = group.AcquireDeadlineUtcMs;
                _receiptKey = "UPilot.Flow.NativeHost." + identity.SuiteRunId + "." + ActivationId;
            }
            private void Save(string state) => SessionState.SetString(_receiptKey, JsonUtility.ToJson(new Receipt {
                suiteRunId = Identity.SuiteRunId, operationId = Identity.OperationId, activationId = ActivationId,
                runGuid = _runGuid ?? "", state = state, error = Failure ?? "", deadlineUtcMs = Identity.DeadlineUtcMs }));
            internal void Launch()
            {
                try
                {
                    string refusal = Instance.CheckManagedStart();
                    if (!string.IsNullOrEmpty(refusal)) throw new InvalidOperationException(refusal);
                    if (SessionState.GetString(_receiptKey, "").Length != 0)
                        throw new InvalidOperationException("FLOW_NUNIT_HOST_DISPATCH_ALREADY_RECORDED");
                    Save("dispatching"); // Domain Reload may observe this receipt, never replay it.
                    ActiveJob = this;
                    _api = ScriptableObject.CreateInstance<TestRunnerApi>();
                    _api.hideFlags = HideFlags.HideAndDontSave;
                    _api.RegisterCallbacks(this);
                    _runGuid = _api.Execute(new ExecutionSettings(new Filter {
                        testMode = UnityEditor.TestTools.TestRunner.Api.TestMode.EditMode,
                        assemblyNames = new[] { typeof(FlowAutomaticNativeHost).Assembly.GetName().Name },
                        testNames = new[] { typeof(FlowAutomaticNativeHost).FullName + ".ContinueAcceptedFlow" }
                    }));
                    if (string.IsNullOrEmpty(_runGuid)) throw new InvalidOperationException("FLOW_NUNIT_HOST_RUN_GUID_MISSING");
                    Save("dispatched");
                }
                catch (Exception error)
                {
                    Fail("FLOW_NUNIT_HOST_DISPATCH_UNCONFIRMED", error);
                    // Execute may have scheduled the test. Keep its original callback/API;
                    // absence of a response is never permission to repeat or destroy it.
                }
            }
            internal void Fail(string code, Exception error = null, string detail = null)
            {
                if (Failure != null) return;
                Failure = code; StopRequested = true;
                Save("unverified");
                string message = code + "; suite=" + Identity.SuiteRunId + "; fixture=" + GroupId + "; nativeRun=" + _runGuid;
                if (detail != null) message += "; " + detail;
                if (error == null) _diagnostics.Error(message);
                else _diagnostics.Exception(error, message);
            }
            internal void ObserveRelease()
            {
                if (Released || !_finished || string.IsNullOrEmpty(_runGuid)) return;
                if ((bool)IsRunning.Invoke(null, new object[] { _runGuid })) return;
                // RunFinished alone precedes native Runner job disposal. Require both.
                TestRunnerApi.UnregisterTestCallback(this);
                if (_api != null) UnityEngine.Object.DestroyImmediate(_api);
                _api = null; Released = true;
                EditorApplication.update -= ObserveFinishedJob;
                if (ReferenceEquals(ActiveJob, this)) ActiveJob = null;
                Save(Failure == null ? "released" : "failed-released");
            }
            public void RunStarted(ITestAdaptor test) { }
            public void TestStarted(ITestAdaptor test) { }
            public void TestFinished(ITestResultAdaptor result) { }
            public void RunFinished(ITestResultAdaptor result)
            {
                RequireMainThread();
                if (!ReferenceEquals(ActiveJob, this)) return;
                _finished = true;
                if (!Consumed || !StopRequested || result.FailCount != 0 || result.PassCount != 1)
                    Fail("FLOW_NUNIT_HOST_FAILED", detail: result.ResultState + "; " + result.Message);
                Save(Failure == null ? "runner-finished" : "unverified");
                // Observe only this native job's physical teardown. No Case/Step pump or
                // renewed timeout here, including when Core has already frozen execution.
                EditorApplication.update += ObserveFinishedJob;
            }
            private void ObserveFinishedJob()
            {
                try
                {
                    if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= ObservationDeadlineUtcMs)
                    {
                        EditorApplication.update -= ObserveFinishedJob;
                        if (!Released) Fail("FLOW_NUNIT_ORIGINAL_HOST_RELEASE_UNVERIFIED");
                        return;
                    }
                    ObserveRelease();
                }
                catch (Exception error)
                {
                    EditorApplication.update -= ObserveFinishedJob;
                    Fail("FLOW_NUNIT_ORIGINAL_HOST_RELEASE_UNVERIFIED", error);
                }
            }
        }
    }

    /// <summary>Thin real UnityTest host. All business scheduling remains in the accepted Flow executor.</summary>
    public sealed class FlowAutomaticNativeHost
    {
        [UnityTest, Explicit("Infrastructure entry selected only by the owning Flow executor.")]
        public IEnumerator ContinueAcceptedFlow() => FlowNUnitInvocationProvider.RunManagedHost();
    }
}
