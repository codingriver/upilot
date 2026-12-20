using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using System.Runtime.CompilerServices;
using CodingRiver.UPilot.Flow.Editor;
using NUnit.Framework;
using NUnit.Framework.Internal;
using UnityEditor;
using UnityEditor.TestTools.TestRunner.Api;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Flow.Providers.UIToolkitTestFramework
{
    /// <summary>Explicit original UnityTest call boundary; never starts or replaces a Runner.</summary>
    public static class FlowNUnit
    {
        // Consume this IEnumerator through the original UnityTest, not manually from Editor.Update.
        // This caller contract is not a sandbox against deliberate reflection/manual enumeration.
        public static IEnumerator Run(IFlowContinuationClient client) => new Continuation(client);
        private sealed class Continuation : IEnumerator, IDisposable
        {
            private readonly IFlowContinuationClient _client;
            private FlowNUnitInvocationProvider.Lease _lease;
            private bool _started, _completed;
            private FlowStartReceipt _originalReceipt;
            internal Continuation(IFlowContinuationClient client) { _client = client ?? throw new ArgumentNullException(nameof(client)); }
            public object Current => null;
            public bool MoveNext()
            {
                if (_completed) return false;
                _lease ??= FlowNUnitInvocationProvider.Capture();
                try
                {
                    FlowContinuationObservation observed;
                    using (_lease.Enter())
                    {
                        if (!_started) { _started = true; observed = _client.StartOnce(); }
                        else observed = _client.ContinueOriginal();
                    }
                    if (observed == null || observed.Receipt == null)
                        throw new InvalidOperationException("FLOW_NUNIT_ORIGINAL_RECEIPT_REQUIRED");
                    if (string.IsNullOrEmpty(observed.Receipt.SuiteRunId) || string.IsNullOrEmpty(observed.Receipt.OperationId)
                        || _originalReceipt != null && (_originalReceipt.SuiteRunId != observed.Receipt.SuiteRunId
                            || _originalReceipt.OperationId != observed.Receipt.OperationId))
                        throw new InvalidOperationException("FLOW_NUNIT_ORIGINAL_RECEIPT_CHANGED");
                    _originalReceipt ??= observed.Receipt;
                    if (observed.Unverified) throw new FlowStepException("FLOW_NUNIT_EXECUTION_UNVERIFIED", observed.ErrorCode);
                    if (!observed.Terminal) return true;
                    _completed = true;
                    if (observed.Status != "Succeeded" && observed.Status != "SucceededWithWarnings")
                        throw new FlowStepException("FLOW_NUNIT_EXECUTION_FAILED", observed.Status + ": " + observed.ErrorCode);
                    Dispose(); return false;
                }
                catch (Exception error)
                {
                    Dispose();
                    FlowStepDiagnostics.Capture().Exception(new InvalidOperationException("Flow original NUnit continuation failed.", error));
                    throw;
                }
            }
            public void Reset() => throw new NotSupportedException("FLOW_NUNIT_CONTINUATION_RESET_FORBIDDEN");
            public void Dispose() { _completed = true; _lease?.Revoke(); }
        }
    }

    // Domain-local CLR credentials only; never a second execution owner/lifecycle controller.
    internal sealed partial class FlowNUnitInvocationProvider : IFlowFixtureInvocationProvider, ICallbacks
    {
        internal static readonly FlowNUnitInvocationProvider Instance = new();
        // Assigned only by the InitializeOnLoad registration. A background first Capture cannot name itself main.
        private static int MainThreadId;
        internal static void InitializeOnEditorThread()
        {
            int current = Thread.CurrentThread.ManagedThreadId;
            if (MainThreadId != 0 && MainThreadId != current) throw new InvalidOperationException("FLOW_NUNIT_MAIN_THREAD_REQUIRED");
            MainThreadId = current;
        }
        private static readonly string DomainId = Guid.NewGuid().ToString("N");
        private static readonly Dictionary<IFlowExecutor, BoundLease> Bound = new(ExecutorReferences.Instance);
        private sealed class ExecutorReferences : IEqualityComparer<IFlowExecutor>
        {
            internal static readonly ExecutorReferences Instance = new();
            public bool Equals(IFlowExecutor left, IFlowExecutor right) => ReferenceEquals(left, right);
            public int GetHashCode(IFlowExecutor value) => RuntimeHelpers.GetHashCode(value);
        }
        private static readonly HashSet<Lease> Leases = new();
        [ThreadStatic] private static InvocationScope CurrentFrame;
        private static Lease CurrentInvocation => CurrentFrame != null && CurrentFrame.Active && CurrentFrame.Suppressions == 0
            ? CurrentFrame.Owner : null;
        private sealed class BoundLease
        {
            internal readonly Lease Lease;
            internal readonly FlowInvocationIdentity Identity;
            internal BoundLease(Lease lease, FlowInvocationIdentity identity) { Lease = lease; Identity = identity; }
        }
        internal sealed class Lease
        {
            private readonly ITestExecutionContext _context;
            private readonly TestMethod _method;
            private readonly TestResult _result;
            private readonly string _domain = DomainId;
            private bool _revoked;
            private BoundLease _binding;
            internal string TestId => _method.Id;
            internal bool Alive => !_revoked && _domain == DomainId
                && _context.ExecutionStatus == TestExecutionStatus.Running && !EditorApplication.isPlayingOrWillChangePlaymode
                && ReferenceEquals(_context.CurrentTest, _method) && ReferenceEquals(_context.CurrentResult, _result);
            internal bool MatchesCurrentContext => Alive && ReferenceEquals(TestContext.CurrentTestExecutionContext, _context);
            internal Lease(ITestExecutionContext context, TestMethod method, TestResult result)
            { _context = context; _method = method; _result = result; }
            internal IDisposable Enter()
            {
                RequireMainThread();
                if (!MatchesCurrentContext || CurrentFrame != null)
                    throw new InvalidOperationException("FLOW_NUNIT_EXACT_CONTINUATION_REQUIRED");
                var frame = new InvocationScope(this); CurrentFrame = frame; return frame;
            }
            internal void Bind(IFlowExecutor executor, FlowInvocationIdentity identity)
            {
                if (_binding != null) throw new InvalidOperationException("FLOW_NUNIT_ORIGIN_ALREADY_BOUND");
                if (executor == null || identity == null || string.IsNullOrWhiteSpace(identity.SuiteRunId)
                    || string.IsNullOrWhiteSpace(identity.OperationId) || string.IsNullOrWhiteSpace(identity.PlanHash)
                    || string.IsNullOrWhiteSpace(identity.ServiceLifecycleId) || string.IsNullOrWhiteSpace(identity.EditorIdentity)
                    || identity.DeadlineUtcMs <= 0) throw new InvalidOperationException("FLOW_NUNIT_ORIGINAL_PARENT_REQUIRED");
                _binding = new BoundLease(this, identity); Bound[executor] = _binding;
            }
            internal bool BoundTo(string runId, string operationId)
            {
                if (_binding == null || _binding.Identity.SuiteRunId != runId || _binding.Identity.OperationId != operationId) return false;
                foreach (var value in Bound.Values) if (ReferenceEquals(value, _binding)) return true;
                return false;
            }
            internal void Revoke()
            {
                RequireMainThread(); _revoked = true; Leases.Remove(this);
                foreach (var entry in new List<KeyValuePair<IFlowExecutor, BoundLease>>(Bound))
                    if (ReferenceEquals(entry.Value.Lease, this)) Bound.Remove(entry.Key);
            }
        }
        private sealed class InvocationScope : IDisposable
        {
            internal readonly Lease Owner;
            internal bool Active = true;
            internal int Suppressions;
            internal InvocationScope(Lease owner) { Owner = owner; }
            public void Dispose()
            {
                RequireMainThread();
                Active = false;
                if (ReferenceEquals(CurrentFrame, this)) CurrentFrame = null;
            }
        }
        private sealed class SuppressionScope : IDisposable
        {
            private InvocationScope _frame;
            internal SuppressionScope(InvocationScope frame)
            { _frame = frame; if (frame != null) frame.Suppressions++; }
            public void Dispose()
            {
                RequireMainThread();
                var frame = _frame; _frame = null;
                // A retained scope cannot regrant authority after the original lexical call ended.
                if (frame != null && frame.Active && ReferenceEquals(CurrentFrame, frame)) frame.Suppressions--;
            }
        }
        public IDisposable SuppressInvocation()
        { RequireMainThread(); return new SuppressionScope(CurrentFrame); }
        private static void RequireMainThread()
        {
            if (Thread.CurrentThread.ManagedThreadId != MainThreadId)
                throw new InvalidOperationException("FLOW_NUNIT_MAIN_THREAD_REQUIRED");
        }
        internal static Lease RequireBoundNativeInvocation(string runId, string operationId)
        {
            RequireMainThread(); var lease = CurrentInvocation;
            if (lease == null || !lease.MatchesCurrentContext || !lease.BoundTo(runId, operationId))
                throw new InvalidOperationException("FLOW_NUNIT_ORIGINAL_BOUND_INVOCATION_REQUIRED");
            return lease;
        }
        internal static Lease Capture()
        {
            RequireMainThread();
            var context = TestContext.CurrentTestExecutionContext;
            if (CurrentFrame != null || !(context?.CurrentTest is TestMethod method) || context.CurrentResult == null
                || method.Method.ReturnType.Type != typeof(IEnumerator)
                || method.Method.GetCustomAttributes<UnityTestAttribute>(true).Length == 0
                || context.ExecutionStatus != TestExecutionStatus.Running || EditorApplication.isPlayingOrWillChangePlaymode)
                throw new InvalidOperationException("FLOW_NUNIT_REAL_EDITMODE_UNITYTEST_REQUIRED");
            var lease = new Lease(context, method, context.CurrentResult); Leases.Add(lease); return lease;
        }
        public string CheckStartInvocation()
        {
            RequireMainThread();
            return CurrentInvocation?.MatchesCurrentContext == true ? "" : "FLOW_NUNIT_EXACT_CONTINUATION_REQUIRED";
        }
        public void Bind(IFlowExecutor executor, FlowInvocationIdentity identity)
        {
            string refusal = CheckStartInvocation();
            if (!string.IsNullOrEmpty(refusal)) throw new InvalidOperationException(refusal);
            CurrentInvocation.Bind(executor, identity);
        }
        public FlowInvocationDisposition Check(IFlowExecutor executor, FlowInvocationIdentity identity)
        {
            RequireMainThread();
            if (executor == null || !Bound.TryGetValue(executor, out var binding) || !binding.Identity.Matches(identity)
                || !binding.Lease.Alive) return FlowInvocationDisposition.Revoked;
            if (CurrentInvocation == null) return FlowInvocationDisposition.Deferred;
            return ReferenceEquals(CurrentInvocation, binding.Lease) && binding.Lease.MatchesCurrentContext
                ? FlowInvocationDisposition.Authorized : FlowInvocationDisposition.Revoked;
        }
        public void RequireContinuation(IFlowExecutor executor, string suiteRunId, string operationId)
        {
            RequireMainThread();
            if (executor == null || !Bound.TryGetValue(executor, out var binding)
                || binding.Identity.SuiteRunId != suiteRunId || binding.Identity.OperationId != operationId
                || Check(executor, binding.Identity) != FlowInvocationDisposition.Authorized)
                throw new InvalidOperationException("FLOW_NUNIT_EXACT_CONTINUATION_REQUIRED");
        }
        private static void Revoke(string testId)
        {
            foreach (var lease in new List<Lease>(Leases)) if (testId == null || lease.TestId == testId) lease.Revoke();
        }
        public void RunStarted(ITestAdaptor testsToRun) { }
        public void TestStarted(ITestAdaptor test) { }
        public void TestFinished(ITestResultAdaptor result) { RequireMainThread(); Revoke(result.Test.Id); }
        public void RunFinished(ITestResultAdaptor result) { RequireMainThread(); Revoke(null); }
    }
}
