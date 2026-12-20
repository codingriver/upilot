using System;
using System.Collections.Generic;
using System.Linq;
using CodingRiver.UPilot.Flow;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Actual legacy schema/context/callback/log-policy boundary, with no ordering or budget policy.</summary>
    internal sealed class FlowUnityPlanValidationHost : IFlowPlanValidationHost
    {
        private readonly FlowStepRun _context;
        private readonly bool _linearContext;
        private readonly Action<Exception, string, int, string> _reportArgument;

        internal FlowUnityPlanValidationHost(FlowStepPlan snapshot, bool linearContext = true,
            Action<Exception, string, int, string> reportArgument = null)
        {
            _linearContext = linearContext;
            _reportArgument = reportArgument;
            if (snapshot == null || snapshot.steps == null) return;
            _context = new FlowStepRun { plan = snapshot, runId = "", operationId = "" };
            _context.steps.AddRange(snapshot.steps.Select(_ => new FlowStepRecord()));
        }

        public IEnumerable<FlowDiagnostic> ValidateArguments(FlowStepPlan snapshot, int index, FlowStepDescriptor descriptor, Func<IFlowStep> createStep)
        {
            var item = snapshot.steps[index];
            if (descriptor.hasMetadata && descriptor.metadata?.argumentEncoding == "json")
            {
                FlowStepJsonCodec.ValidateArtifactJson(item.arguments);
                FlowSchemaApi.Validate(FlowStepJsonCodec.ParseJson(item.arguments),
                    FlowSchemaApi.Parse(descriptor.metadata.argumentSchema));
            }
            using (FlowFieldLimits.From(descriptor.metadata).Enter())
            using (FlowExecutionService.EnterCallback(null, false))
            {
                string context = FlowStepContextJson.Create(_context, index, true);
                if (!_linearContext) {
                    var nativeContext = FlowStepJsonCodec.ParseObject(context);
                    nativeContext.Element("plan")?.Remove();
                    context = FlowStepJsonCodec.WriteJson(nativeContext);
                }
                var step = createStep();
                FlowStepValidation validation;
                if (step is IFlowEffectiveArgumentValidator effective)
                {
                    var result = effective.ValidateEffectiveArguments(new FlowArgumentValidationRequest { argumentsJson = item.arguments });
                    if (result?.exception != null) ReportValidationException(result.exception, item.instanceId, index);
                    validation = FlowStepJsonCodec.Validation(UnityEngine.JsonUtility.ToJson(result));
                }
                else
                {
                    validation = FlowStepJsonCodec.Validation(step.Validate("", item.instanceId, context, item.arguments));
                    if (!validation.ok && step is IFlowStepFailureDetails details)
                        foreach (var failure in validation.diagnostics.Where(diagnostic => diagnostic.severity == "error"))
                        {
                            var caught = details.OriginalException(failure.code);
                            if (caught == null) continue;
                            if (_reportArgument != null) _reportArgument(caught, item.instanceId, index, failure.code);
                            else ReportValidationException(caught, item.instanceId, index);
                        }
                }
                // Normalize callback DTOs with their original codec before crossing the boundary.
                return validation.diagnostics.Select(diagnostic => FlowJson.Copy(FlowJson.Copy(diagnostic))).ToArray();
            }
        }

        public IEnumerable<FlowDiagnostic> ValidateLogPolicy(FlowLogRule[] rules) =>
            FlowLogPolicyApi.Evaluate(null, null, rules?.Select(FlowJson.Copy))
                .diagnostics.Select(FlowJson.Copy).ToArray();

        public void ReportValidationException(Exception exception, string instanceId, int index) =>
            Logger.WriteDiagnostic(Logger.LogLevel.Exception, "Flow", "Flow validation failed: instanceId=" + instanceId
                + ", index=" + index, (Logger.LogLevel)FlowJournal.ProjectLevel, exception,
                "validation/" + Guid.NewGuid().ToString("N"), true);
    }
}
