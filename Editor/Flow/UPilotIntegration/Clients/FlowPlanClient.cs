using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Typed native plan entry over the ordinary public owner; no per-Case execution or result conversion.</summary>
    public static class FlowPlanClient
    {
        public static async Task<FlowRunResult> RunAsync(FlowPlanRequest request, CancellationToken cancellationToken = default)
        {
            try
            {
                FlowExecutionService.RequireMainThread();
                if (request == null) throw new ArgumentNullException(nameof(request));
                cancellationToken.ThrowIfCancellationRequested();
                string projectRoot = Directory.GetCurrentDirectory();
                string terminal = await FlowClient.RunFlowPlanJsonAsync(request.Json, cancellationToken);
                return FlowRunResult.FromTerminalJson(terminal, projectRoot);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception error) when (!error.Data.Contains(FlowExecutionService.ValidationRejectionReported))
            { CodingRiver.UPilot.Logger.LogException(error); throw; }
        }
    }
}
