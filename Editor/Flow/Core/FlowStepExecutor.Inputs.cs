using System;
using System.Linq;
using System.Xml.Linq;
using System.Security.Cryptography;
using System.Text;

namespace CodingRiver.UPilot.Flow.Core
{
    public sealed partial class FlowStepExecutor
    {
        public static string InputEvidenceHash(string json)
        {
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(json ?? ""))).Replace("-", "").ToLowerInvariant();
        }
        public static void VerifyFrozenInputEvidence(FlowStepRecord record)
        {
            if (!record.inputsFrozen || string.IsNullOrEmpty(record.boundInputsSha256) && string.IsNullOrEmpty(record.boundInputSourcesSha256)) return;
            if (string.IsNullOrEmpty(record.boundInputsSha256) || string.IsNullOrEmpty(record.boundInputSourcesSha256)
                || record.boundInputsSha256 != InputEvidenceHash(record.boundInputsJson)
                || record.boundInputSourcesSha256 != InputEvidenceHash(record.boundInputSourcesJson))
                throw new FormatException("STEP_INPUT_EVIDENCE_INVALID: the frozen input bytes or their provenance do not match.");
        }
        public static void ValidateInputBindings(FlowStepPlan plan, IFlowStepRegistry registry, FlowStepInputBinding[] bindings) => FlowStepInputBindingValidator.Validate(plan, registry, bindings);
    }
}
