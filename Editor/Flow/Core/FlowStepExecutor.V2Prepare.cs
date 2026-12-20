using System;
using System.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    public sealed partial class FlowStepExecutor
    {
        private void V2MatchPrepare(FlowControlState control)
        {
            var frame = control.Frames.Last();
            var sequence = (FlowSequence)V2FindNode(frame.NodeId);
            int entry = 0;
            string errorCode = null;
            try
            {
                V2RequireAdmission(false);
                for (int index = sequence.Children.Count - 1; index >= 0; index--)
                {
                    if (!(sequence.Children[index] is FlowAction action) || action.Prepare == "") continue;
                    if (_clock() >= frame.PrepareDeadlineUtcMs) throw new TimeoutException("FLOW_PREPARE_TIMEOUT");
                    var registry = V2VerifyActionRegistration(action, out var limits);
                    using var fieldLimits = limits.Enter();
                    var scope = new FlowPredicateScope(control.RunId, control.SelectionId, control.CaseId, control.CaseActivationId, "", "", -1);
                    var bound = V2BindingEvaluator.ResolveActionBindings(_v2Plan, action.NodeId, scope,
                        new FlowAcceptedOutputResolver(_v2Plan, _acceptedV2, V2Child.header.cursor));
                    if (!bound.Ok) throw new InvalidOperationException(bound.ErrorCode);
                    var arguments = V2EffectiveArguments(action, bound.InputsJson);
                    var step = registry.Create(action.StepId) as IFlowPrepareStep
                        ?? throw new InvalidOperationException("FLOW_PREPARE_INTERFACE_CHANGED");
                    bool match = V2InvokePrepare(step, new FlowPrepareContext(arguments, control.RunId, control.CaseId, action.NodeId, frame.PrepareDeadlineUtcMs));
                    if (_clock() >= frame.PrepareDeadlineUtcMs) throw new TimeoutException("FLOW_PREPARE_TIMEOUT");
                    if (!match) continue;
                    entry = index + 1;
                    break;
                }
            }
            catch (Exception error)
            {
                errorCode = error is TimeoutException ? "FLOW_PREPARE_TIMEOUT" : "FLOW_PREPARE_MATCH_FAILED";
                V2ReportFailure("Flow", "Prepare matching failed: " + frame.NodeId, error, control.RunId, true);
            }
            if (!_v2SafetyStop && _v2Failure == null && !_suiteStorageDisposed)
                V2Reduce(control, prepareStartAt: entry, prepareError: errorCode);
        }

        private bool V2InvokePrepare(IFlowPrepareStep step, FlowPrepareContext context)
        {
            using var measurement = V2Measure("callbackEnvelope/Prepare");
            RequireOwnerThread();
            if (_callbackActive || _v2Callback != null) throw new InvalidOperationException("STEP_CALLBACK_REENTRANT");
            V2RequireAdmission(false);
            _callbackActive = true; _callbackWritable = false;
            try
            {
                void Check()
                {
                    RequireExecutionEligibility();
                    if (_v2SafetyStop || _v2Failure != null || _suiteStorageDisposed)
                        throw new InvalidOperationException("FLOW_V2_CALLBACK_REVOKED");
                    if (_clock() >= context.DeadlineUtcMs) throw new TimeoutException("FLOW_PREPARE_TIMEOUT");
                }
                void CompilationStarted() => V2FreezeSafety("STEP_COMPILATION_STARTED", "Prepare matching");
                using (_host is IFlowProfiledCallbackHost profiled
                    ? profiled.EnterProfiledCallback(this, false, CompilationStarted, "Prepare")
                    : _host.EnterCallback(this, false, CompilationStarted))
                {
                    Check();
                    long start = _v2Performance.Timestamp();
                    bool result;
                    try { result = step.MatchPrepareState(context); }
                    finally { V2PerformanceSample("callback", "Prepare", start); }
                    Check();
                    return result;
                }
            }
            finally { _callbackActive = false; _callbackWritable = false; }
        }
    }
}
