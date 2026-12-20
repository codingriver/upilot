using System;

namespace CodingRiver.UPilot.Flow.Core
{
    public static class FlowStepInputBindingValidator
    {
        public static void Validate(FlowStepPlan plan, IFlowStepRegistry registry, FlowStepInputBinding[] bindings)
        {
            var seen = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
            foreach (var binding in bindings ?? Array.Empty<FlowStepInputBinding>())
            {
                if (binding == null || string.IsNullOrWhiteSpace(binding.inputName) || string.IsNullOrWhiteSpace(binding.outputKey))
                    throw new FormatException("Input binding names are required.");
                int producer = Array.FindIndex(plan.steps, s => s.instanceId == binding.producerInstanceId);
                int consumer = Array.FindIndex(plan.steps, s => s.instanceId == binding.consumerInstanceId);
                if (producer < 0 || consumer < 0 || producer >= consumer)
                    throw new FormatException("Bindings must refer to a preceding Step in the same Case.");
                if (!seen.Add(binding.consumerInstanceId + "\0" + binding.inputName))
                    throw new FormatException("Duplicate consumer input binding.");
                registry.TryGet(plan.steps[consumer].stepId, out var target);
                registry.TryGet(plan.steps[producer].stepId, out var source);
                if (target?.hasMetadata != true || source?.hasMetadata != true
                    || target.metadata?.supportsBoundInputs != true || source.metadata == null)
                    throw new FormatException("The Steps must explicitly declare bound inputs and outputs.");
                var input = FlowJsonSchema.Property(FlowJsonSchema.Property(FlowJsonSchema.Parse(target.metadata.inputSchema), "properties"), binding.inputName);
                var output = FlowJsonSchema.Property(FlowJsonSchema.Property(FlowJsonSchema.Parse(source.metadata.outputSchema), "properties"), binding.outputKey);
                if (input == null || output == null) throw new FormatException("The bound input/output key is not declared.");
                string inputType = FlowJsonSchema.Property(input, "type")?.Value;
                string outputType = FlowJsonSchema.Property(output, "type")?.Value;
                if (inputType != null && outputType != null && inputType != outputType && !(inputType == "number" && outputType == "integer"))
                    throw new FormatException("The bound input/output types do not match.");
            }
        }

    }
}
