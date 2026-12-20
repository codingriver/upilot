using System;
using System.Collections.Generic;
using CodingRiver.UPilot.Flow;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Each v2 AST action supplies its own detached one-action validation context.</summary>
    internal sealed class FlowUnityV2PlanValidationHost : IFlowPlanValidationHost, IFlowEffectiveArgumentValidationHost, IFlowFinallyTimeoutDefaults, IFlowTimeoutDefaults
    {
        public FlowTimeoutDefaults TimeoutDefaults { get; } = UPilotFlowProjectSettings.instance.CaptureTimeoutDefaults();
        public long FinallyTimeoutMs => TimeoutDefaults.FinallyTimeoutMs;
        private readonly FlowUnityPlanValidationHost _common = new(null);
        internal Exception ReportedException { get; private set; }
        private readonly HashSet<(string node, string code)> _reportedArguments = new();
        internal bool HasReportedArgument(string node, string code) => _reportedArguments.Contains((node, code));

        public FlowArgumentValidationResult ValidateEffectiveArguments(FlowStepDescriptor descriptor,
            FlowArgumentValidationRequest request, Func<IFlowStep> createStep, out bool supported)
        {
            using (FlowFieldLimits.From(descriptor.metadata).Enter())
            using (FlowExecutionService.EnterCallback(null, false))
            {
                var step = createStep();
                supported = step is IFlowEffectiveArgumentValidator;
                return supported ? ((IFlowEffectiveArgumentValidator)step).ValidateEffectiveArguments(request) : null;
            }
        }

        public IEnumerable<FlowDiagnostic> ValidateArguments(FlowStepPlan snapshot, int index,
            FlowStepDescriptor descriptor, Func<IFlowStep> createStep)
        {
            // The v1 host captures its plan in its constructor. Reusing a host with no plan,
            // or one built for another node, would pass null/stale context to business Validate.
            var current = new FlowUnityPlanValidationHost(FlowJson.Copy(snapshot), linearContext: false,
                reportArgument: (error, node, position, code) => {
                    _reportedArguments.Add((node, code));
                    ReportValidationException(error, node, position);
                });
            return current.ValidateArguments(snapshot, index, descriptor, createStep);
        }

        public IEnumerable<FlowDiagnostic> ValidateLogPolicy(FlowLogRule[] rules) => _common.ValidateLogPolicy(rules);

        public void ReportValidationException(Exception exception, string instanceId, int index)
        {
            ReportedException = exception;
            _common.ReportValidationException(exception, instanceId, index);
        }
    }
}
