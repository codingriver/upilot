using System;
using System.Collections.Generic;
using System.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    /// <summary>Pure v1 validation, ordering and fixed-budget calculation; no execution, Unity API or persistence.</summary>
    public static class FlowStepPlanValidator
    {
        public static FlowStepValidation Validate(FlowStepValidationRequest request, IFlowStepRegistry registry, IFlowPlanValidationHost host)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (registry == null) throw new ArgumentNullException(nameof(registry));
            if (host == null) throw new ArgumentNullException(nameof(host));
            var plan = request.plan;
            var timingInputs = request.timingInputs;
            var result = new FlowStepValidation { budgetPreview = new FlowStepBudgetPreview() };
            result.diagnostics.AddRange(registry.Diagnostics);
            if (plan == null || plan.version != 1 || plan.steps == null || plan.steps.Length == 0)
            {
                Add(result.diagnostics, "STEP_PLAN_INVALID", "A nonempty version 1 plan is required.");
                result.budgetPreview.complete = false;
                result.ok = false; return result;
            }
            if (request.originalArgumentsWereNull != null && request.originalArgumentsWereNull.Length != plan.steps.Length)
                throw new ArgumentException("Arguments provenance must match the frozen plan length.", nameof(request));
            var snapshot = plan.Copy();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            bool finallySeen = false;
            int captureStarts = 0;
            for (int index = 0; index < snapshot.steps.Length; index++)
            {
                var item = snapshot.steps[index];
                void Error(string code, string text) => Add(result.diagnostics, code, text, item?.instanceId, index);
                if (item == null) { Error("STEP_ITEM_INVALID", "Null step."); result.budgetPreview.complete = false; continue; }
                if (string.IsNullOrWhiteSpace(item.instanceId) || !ids.Add(item.instanceId))
                    Error("STEP_INSTANCE_INVALID", "instanceId must be unique and nonempty.");
                bool nullArguments = request.originalArgumentsWereNull == null ? plan.steps[index]?.arguments == null : request.originalArgumentsWereNull[index];
                if (nullArguments) Error("STEP_ARGUMENTS_INVALID", "arguments must be a string.");
                if (item.phase != "Normal" && item.phase != "Finally") Error("STEP_PHASE_INVALID", "Use Normal or Finally.");
                if (finallySeen && item.phase == "Normal") Error("STEP_FINALLY_ORDER_INVALID", "Finally must be a contiguous suffix.");
                finallySeen |= item.phase == "Finally";
                if (item.stepId == "upilot.console_capture_start")
                {
                    captureStarts++;
                    if (captureStarts > 1 || index != 0 || item.phase != "Normal")
                        Error("STEP_CAPTURE_ORDER_INVALID", "Capture must start exactly once as the first Normal item.");
                }
                if (!registry.TryGet(item.stepId, out var descriptor))
                { Error("STEP_NOT_FOUND", "Step is missing or has an invalid registration: " + item.stepId); result.budgetPreview.complete = false; continue; }
                double timeout = item.timeoutSeconds == -1 ? descriptor.timeoutSeconds : item.timeoutSeconds;
                double interval = item.pollIntervalSeconds == -1 ? descriptor.pollIntervalSeconds : item.pollIntervalSeconds;
                if (!Finite(timeout) || timeout <= 0 || !Finite(item.cleanupTimeoutSeconds) || item.cleanupTimeoutSeconds <= 0
                    || !Finite(interval) || interval < 0)
                {
                    Error("STEP_TIMING_INVALID", "Timeouts must be finite and positive; polling must be nonnegative.");
                    result.budgetPreview.complete = false;
                }
                else
                {
                    result.budgetSeconds += timeout + item.cleanupTimeoutSeconds;
                    FlowTimingInput timing = null;
                    bool hasInput = timingInputs != null && timingInputs.TryGetValue(index, out timing);
                    if (timingInputs != null && (!hasInput || !timing.fieldTypesValid)) result.budgetPreview.complete = false;
                    else result.budgetPreview.steps.Add(new FlowStepBudgetPreviewItem
                    {
                        index = index, instanceId = item.instanceId, stepId = item.stepId, phase = item.phase,
                        executionSeconds = timeout, cleanupSeconds = item.cleanupTimeoutSeconds, pollIntervalSeconds = interval,
                        executionSource = item.timeoutSeconds == -1 ? "RegisteredDefault" : "PlanOverride",
                        cleanupSource = !hasInput ? "PlanValue" : timing.cleanupSpecified ? "PlanOverride" : "FrameworkDefault",
                        pollSource = item.pollIntervalSeconds == -1 ? "RegisteredDefault" : "PlanOverride",
                    });
                }
                if (item.arguments == null) continue;
                try
                {
                    foreach (var diagnostic in host.ValidateArguments(snapshot, index, descriptor, () => registry.Create(item.stepId)))
                    {
                        var copy = diagnostic.Copy();
                        copy.index = index; copy.subjectId = item.instanceId;
                        result.diagnostics.Add(copy);
                    }
                }
                catch (FormatException ex)
                {
                    Error("STEP_VALIDATION_INVALID", ex.Message);
                    host.ReportValidationException(ex, item.instanceId, index);
                }
                catch (Exception ex)
                {
                    Error("STEP_VALIDATION_EXCEPTION", ex.GetBaseException().Message);
                    host.ReportValidationException(ex, item.instanceId, index);
                }
            }
            result.diagnostics.AddRange(host.ValidateLogPolicy(snapshot.logPolicy));
            result.budgetSeconds += 60;
            if (!Finite(result.budgetSeconds))
            {
                Add(result.diagnostics, "STEP_TIMING_INVALID", "The total plan budget is not finite.");
                result.budgetPreview.complete = false;
            }
            result.ok = result.diagnostics.All(diagnostic => diagnostic.severity != "error");
            return result;
        }

        private static bool Finite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);
        private static void Add(ICollection<FlowDiagnostic> diagnostics, string code, string message, string subjectId = "", int index = -1) =>
            diagnostics.Add(new FlowDiagnostic { code = code, message = message, subjectId = subjectId ?? "", index = index });
    }
}
