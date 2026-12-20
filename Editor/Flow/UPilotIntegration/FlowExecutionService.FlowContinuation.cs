using System;
using CodingRiver.UPilot.Flow;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowExecutionService
    {
        /// <summary>Call adapter only. Start remains the existing public C# Flow route.</summary>
        public static IFlowContinuationClient CreateFlowContinuationClient(string operationId, string planJson,
            string expectedPlanHash, string hashFormat) => new FlowContinuationClient(operationId, planJson, expectedPlanHash, hashFormat);
        private sealed class FlowContinuationClient : IFlowContinuationClient
        {
            private readonly string _operation, _planJson, _hash, _format;
            private FlowExecutorHostBinding _original;
            private FlowPlan _plan;
            private FlowStartReceipt _receipt;
            private bool _startInvoked;
            private readonly IDisposable _pending;
            private readonly Func<bool> _eligible = CaptureResetEligibility();
            internal FlowContinuationClient(string operation, string planJson, string hash, string format)
            { _operation = operation; _planJson = planJson; _hash = hash; _format = format; _pending = BeginPendingFlow("continuation-" + operation); }
            public FlowContinuationObservation StartOnce()
            {
                RequireMainThread();
                if (_startInvoked) throw new InvalidOperationException("FLOW_CONTINUATION_START_ALREADY_INVOKED");
                RequireResetEligibility(_eligible);
                _startInvoked = true; // Consume before Start; an unknown side effect cannot be replayed.
                _pending.Dispose();
                _original = s_executor ?? throw new InvalidOperationException("FLOW_EXECUTOR_UNAVAILABLE");
                var validation = ValidateFlowPlan(_planJson, Registry.CoreRegistry, out _plan);
                if (!validation.ok) throw new InvalidOperationException("FLOW_PLAN_INVALID");
                string response = StartFlowJson(_operation, _planJson, _hash, _format);
                var raw = FlowStepJsonCodec.ParseObject(response);
                if (FlowSchemaApi.Property(raw, "started")?.Value == "false")
                {
                    var rejected = JsonUtility.FromJson<StateResult>(response);
                    if (rejected?.handoff != null && !string.IsNullOrEmpty(rejected.handoff.code))
                        throw new FlowHandoffRejectedException(rejected.handoff);
                    throw new InvalidOperationException(string.IsNullOrEmpty(rejected?.code) ? "FLOW_START_REJECTED" : rejected.code);
                }
                _receipt = _original.StartReceipt;
                if (!ReferenceEquals(s_executor, _original) || _receipt == null || _receipt.OperationId != _operation
                    || string.IsNullOrEmpty(_receipt.SuiteRunId)) throw new InvalidOperationException("FLOW_CONTINUATION_ORIGINAL_RECEIPT_REQUIRED");
                return ObserveOriginal();
            }
            private void RequireOriginal()
            {
                RequireMainThread();
                if (!_startInvoked || _original == null || _receipt == null || !ReferenceEquals(s_executor, _original)
                    || !ReceiptMatches(_original.StartReceipt, _receipt.SuiteRunId, _operation))
                    throw new InvalidOperationException("FLOW_CONTINUATION_ORIGINAL_OWNER_CHANGED");
            }
            public FlowContinuationObservation ContinueOriginal()
            {
                RequireOriginal();
                FlowServiceBinding.RequireService<IFlowFixtureInvocationServices>().RequireContinuation(_original.CoreExecutor, _plan, _receipt.SuiteRunId, _operation);
                try { _original.Tick(); }
                finally { RefreshUpdateSubscription(); }
                return ObserveOriginal();
            }
            public FlowContinuationObservation ObserveOriginal()
            {
                RequireOriginal();
                var state = ReadPublicSuite(_receipt.SuiteRunId, _operation);
                return new FlowContinuationObservation(_original.StartReceipt, state.terminal, state.status, state.error);
            }
        }
    }
}
