using System;
using System.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    public sealed partial class FlowStepExecutor
    {
        // Uses the existing executor's read-only callback scope and original occurrence deadline.
        // No Execute claim, resource preparation or business phase occurs before this succeeds.
        private void V2FreezeActionInputs(FlowStepRecord target, FlowActionBindingResult bound)
        {
            target.boundInputsJson = bound.InputsJson; target.boundInputSourcesJson = bound.SourcesJson;
            target.boundInputsSha256 = FlowExecutionJournal.IsJournal(_acceptedV2.storageFormatVersion) ? "" : bound.InputsSha256;
            target.boundInputSourcesSha256 = FlowExecutionJournal.IsJournal(_acceptedV2.storageFormatVersion) ? "" : bound.SourcesSha256;
            target.inputsFrozen = true;
        }
        private bool V2ValidateActionArguments(FlowActionBindingResult bound)
        {
            bool Reject(string code, Exception error = null, string message = null)
            {
                var failed = FlowExecutionDraft.Create(_acceptedV2);
                V2FreezeActionInputs(failed.activeChild.header.steps[failed.activeChild.header.cursor], bound);
                V2ApplyFailure(failed, code, FlowStepStatus.Failed, error, beforeExecute: true, failureMessage: message);
                QueueV2Parent(failed, "ActionFailure", V2PersistenceDeadline(failed), evidenceOnly: true);
                return false;
            }
            if (_v2Step is IFlowObjectStep objectStep)
            {
                var prepared = V2Invoke("Validate", false, _v2Step.Validate,
                    objectCallback: objectStep.Validate, preparing: bound);
                if (prepared.Error != null) return Reject("FLOW_STEP_VALIDATOR_EXCEPTION", prepared.Error);
                try
                {
                    var validation = FlowStepCallbackCodec.Validation(prepared.Json);
                    if (validation.ok) return true;
                    var objectRejection = validation.diagnostics.First(item => item.severity == "error");
                    return Reject(objectRejection.code, message: objectRejection.message);
                }
                catch (Exception error) { return Reject("FLOW_VALIDATION_CONTRACT", error); }
            }
            if (!(_v2Step is IFlowEffectiveArgumentValidator validator))
            {
                var legacy = V2Invoke("Validate", false, _v2Step.Validate);
                if (legacy.Error != null)
                    return Reject("STEP_VALIDATE_EXCEPTION", legacy.Error);
                var valid = FlowJsonCodec.ParseObject(legacy.Json);
                var ok = FlowJsonSchema.Property(valid, "ok");
                if ((string)ok?.Attribute("type") == "boolean" && ok.Value == "true") return true;
                var first = FlowJsonSchema.Property(valid, "diagnostics")?.Elements()
                    .FirstOrDefault(item => (item.Element("severity")?.Value ?? "error") == "error");
                return Reject(first?.Element("code")?.Value ?? "STEP_VALIDATION_FAILED", message: first?.Element("message")?.Value);
            }
            FlowArgumentValidationResult result = null;
            var callback = V2Invoke("Validate", false, (run, instance, context, arguments) => {
                result = validator.ValidateEffectiveArguments(new FlowArgumentValidationRequest {
                    argumentsJson = arguments, resolvedInputsJson = bound.InputsJson
                });
                return "";
            });
            if (callback.Error != null)
                return Reject("FLOW_STEP_VALIDATOR_EXCEPTION", callback.Error);
            bool consistent = result != null && result.diagnostics != null && result.deferredFields != null
                && result.deferredFields.Length == 0
                && result.diagnostics.All(item => item != null && !string.IsNullOrWhiteSpace(item.code)
                    && !string.IsNullOrWhiteSpace(item.message) && new[] { "error", "warning", "info" }.Contains(item.severity))
                && result.ok == !result.diagnostics.Any(item => item.severity == "error");
            if (!consistent)
                return Reject("FLOW_VALIDATION_CONTRACT");
            if (result.ok) return true;
            var rejection = result.diagnostics.First(item => item.severity == "error");
            return Reject(rejection.code, result.exception, rejection.message);
        }
    }
}
