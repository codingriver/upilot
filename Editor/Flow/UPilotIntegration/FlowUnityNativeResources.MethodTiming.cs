using System;
using System.Collections.Generic;
using System.Linq;

namespace CodingRiver.UPilot.Flow
{
    internal sealed partial class FlowUnityNativeResources
    {
        private readonly Dictionary<string, IFlowMethodTimingLease> _methodTiming = new(StringComparer.Ordinal);

        private readonly Dictionary<string, string> _traceBindings = new(StringComparer.Ordinal);
        [Serializable] private sealed class InterruptedTrace { public string resourceId, binding; public long hits; }
        private static string ReceiptKey(string id) => "UPilot.Flow.Trace.Release/" + id;
        private static IFlowMethodTimingBinding PrepareMethodTiming(FlowNativeResourceRequest request) =>
            request.Kind == FlowNativeResourceKind.MethodTrace
            ? FlowMethodTimingBackend.Require().PrepareTrace(FlowAuthoringServices.ParseValue(request.PayloadJson).String("target"))
            : FlowMethodTimingBackend.Require().Prepare(FlowMethodTimingSpec.Read(FlowAuthoringServices.ParseValue(request.PayloadJson)));

        private FlowNativeResourceObservation ExecuteMethodTiming(FlowCommittedResourcePhase phase, Facts facts, Action checkOriginalOwner)
        {
            var request = phase.Resource;
            facts.terminal = true;
            facts.verified = false;
            if (phase.Operation == FlowNativeResourceOperation.Acquire)
            {
                try
                {
                    checkOriginalOwner();
                    if (_methodTiming.ContainsKey(request.ResourceId))
                    {
                        facts.acquireDispatched = true;
                        throw new FlowStepException("FLOW_METHOD_TIMING_DUPLICATE_ACQUIRE", "不允许重新安装已有计时资源。");
                    }
                    if (request.Kind == FlowNativeResourceKind.MethodTrace)
                        facts.traceTarget = FlowAuthoringServices.ParseValue(request.PayloadJson).String("target");
                    var binding = PrepareMethodTiming(request);
                    if (request.Kind == FlowNativeResourceKind.MethodTrace) facts.traceRequiredCount = binding.RequiredCount;
                    if (binding.Identity != facts.timingBinding)
                        throw new FlowStepException("FLOW_METHOD_TIMING_BINDING_STALE", "原方法或窗口身份已变更。");
                    var lease = binding.Reserve(request.RunId, request.ResourceId);
                    _methodTiming.Add(request.ResourceId, lease);
                    if (request.Kind == FlowNativeResourceKind.MethodTrace) _traceBindings.Add(request.ResourceId,binding.Identity);
                    facts.acquireDispatched = true;
                    lease.Install(checkOriginalOwner);
                    facts.timingInstalledCount = lease.InstalledMethodCount;
                    facts.acquired = facts.verified = true;
                    return Result(facts);
                }
                catch (Exception error)
                {
                    if (request.Kind == FlowNativeResourceKind.MethodTrace && _methodTiming.TryGetValue(request.ResourceId, out var failedLease))
                        facts.timingInstalledCount = failedLease.InstalledMethodCount;
                    if (!facts.acquireDispatched) facts.released = facts.verified = true;
                    return Result(facts, (error as IFlowStepFailure)?.Code ?? "FLOW_METHOD_TIMING_INSTALL_FAILED", error);
                }
            }
            if (phase.Operation != FlowNativeResourceOperation.Release)
                throw new InvalidOperationException("FLOW_METHOD_TIMING_OPERATION_UNSUPPORTED");
            if (!_methodTiming.TryGetValue(request.ResourceId, out var owned))
            {
                // Only the old domain can attest it actually released its own handles. Never reconstruct a hook.
                if (request.Kind == FlowNativeResourceKind.MethodTrace)
                {
                    checkOriginalOwner();
                    var json = UnityEditor.SessionState.GetString(ReceiptKey(request.ResourceId), "");
                    var proof = string.IsNullOrEmpty(json) ? null : UnityEngine.JsonUtility.FromJson<InterruptedTrace>(json);
                    if (proof != null && proof.resourceId == request.ResourceId && proof.binding == facts.timingBinding)
                    {
                        facts.releaseDispatched = facts.released = facts.verified = true;
                        facts.traceHitCount = proof.hits;
                        facts.timingSamplingStatus = "Incomplete";
                        return Result(facts);
                    }
                    return Result(facts, "TRACER_RELEASE_UNVERIFIED");
                }
                return Result(facts, "FLOW_METHOD_TIMING_LEASE_MISSING");
            }
            try
            {
                checkOriginalOwner();
                facts.releaseDispatched = true;
                owned.Release();
                facts.released = facts.verified = true;
                _methodTiming.Remove(request.ResourceId);
                _traceBindings.Remove(request.ResourceId);
                if (facts.acquired && request.Kind == FlowNativeResourceKind.MethodTrace)
                    facts.traceHitCount = owned.TraceCount(out facts.timingSamplingStatus);
                else if (facts.acquired)
                    facts.timingReportJson = owned.FreezeReport(out facts.timingSampleCount, out facts.timingSamplingStatus);
                return Result(facts);
            }
            catch (Exception error)
            {
                return Result(facts, facts.released ? "FLOW_METHOD_TIMING_REPORT_FAILED" : "FLOW_METHOD_TIMING_RELEASE_UNVERIFIED", error);
            }
        }

        public void DisarmMethodTiming(string caseRunId)
        {
            FlowExecutionService.RequireMainThread();
            foreach (var item in _methodTiming)
                if (item.Key.StartsWith(caseRunId + "/resource/MethodTiming/", StringComparison.Ordinal) || item.Key.StartsWith(caseRunId + "/resource/MethodTrace/", StringComparison.Ordinal)) item.Value.Disarm();
        }

        internal void ReleaseMethodTimingOnDispose(bool domainReload = false)
        {
            if (_methodTiming.Count == 0) return;
            FlowExecutionService.RequireMainThread();
            var errors = new List<Exception>();
            foreach (var resource in _methodTiming.ToArray())
            {
                try
                {
                    bool trace = _traceBindings.TryGetValue(resource.Key, out var binding);
                    if (trace) resource.Value.Disarm();
                    resource.Value.Release();
                    if (trace && domainReload)
                        UnityEditor.SessionState.SetString(ReceiptKey(resource.Key), UnityEngine.JsonUtility.ToJson(new InterruptedTrace {
                            resourceId=resource.Key, binding=binding, hits=resource.Value.TraceCount(out _)
                        }));
                    _traceBindings.Remove(resource.Key);
                    _methodTiming.Remove(resource.Key);
                }
                catch (Exception error) { errors.Add(error); }
            }
            if (errors.Count != 0) throw new AggregateException("FLOW_METHOD_TIMING_RELEASE_UNVERIFIED", errors);
        }
    }
}
