using System;
using System.Collections.Generic;
using System.Linq;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Detached failure evidence from an authoring adapter, without running a new business callback.</summary>
    internal interface IFlowStepFailureDetails
    {
        FlowStepError ReadFailure(string code);
        Exception OriginalException(string code);
        bool WasFailureReported(string code);
    }

    // Diagnostic classification only. Case acceptance still checks all archived faults and release evidence.
    internal static class FlowBusinessDiagnostic
    {
        internal static bool Matches(IReadOnlyList<string> expected, string code, Exception original)
        {
            if (expected == null || expected.Count == 0 || string.IsNullOrWhiteSpace(code)
                || !expected.Contains(code, StringComparer.Ordinal)) return false;
            if (original != null && (!(original is FlowStepException declared) || declared.Code != code
                || declared.InnerException != null)) return false;
            return !code.EndsWith("_TIMEOUT", StringComparison.Ordinal)
                && !code.EndsWith("_UNVERIFIED", StringComparison.Ordinal)
                && !code.StartsWith("STEP_RESOURCE_", StringComparison.Ordinal);
        }

        internal static string Message(string code, string instanceId, string reason) =>
            $"预期错误已命中 [{code}] occurrence={instanceId}: {reason}";
    }

    internal interface IFlowCallbackDiagnosticContext
    {
        FlowDiagnosticLevel DiagnosticMinimum { get; }
        string DiagnosticInstanceId { get; }
    }

}
