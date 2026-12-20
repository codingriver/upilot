using System;
using System.Threading.Tasks;
namespace CodingRiver.UPilot.Flow.Core
{
    public sealed partial class FlowStepExecutor
    {
        private void SuiteDiagnostic(string code, Exception error)
        {
            _host.ReportFailure("Flow", code, error, _suite?.suiteRunId ?? "", true);
            try { _failureDiagnostic?.Invoke(code); } catch (Exception diagnostic) { _host.ReportDiagnosticFailure(diagnostic); }
        }
    }
}
