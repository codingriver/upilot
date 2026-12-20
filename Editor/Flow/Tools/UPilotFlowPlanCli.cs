using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Explicit v2 plan submission. Execution and observation remain owned by the original Flow service.</summary>
    public static class UPilotFlowPlanCli
    {
        [Serializable] private sealed class SubmissionProjection { public bool started; }

        /// <summary>
        /// Unity executeMethod entry. Submit a reviewed plan once and print its original receipt.
        /// The Editor remains running: this entry does not wait for, infer, or report test completion.
        /// </summary>
        public static async void SubmitFromCommandLine()
        {
            try
            {
                string receipt = await SubmitAsync();
                if (JsonUtility.FromJson<SubmissionProjection>(receipt)?.started == true)
                    CodingRiver.UPilot.Logger.Log("Flow", "[UPilot Flow] Submission receipt (observe the original run for its final outcome): " + receipt);
                else CodingRiver.UPilot.Logger.LogError("Flow", "[UPilot Flow] Submission rejected: " + receipt);
            }
            catch (Exception error) { CodingRiver.UPilot.Logger.LogException(error); }
        }

        /// <summary>
        /// Call from the Unity main thread. Read the authored plan off-thread, then submit once with the supplied
        /// operation ID, expected hash and hash format. Callers observe the returned IDs through FlowStateJson.
        /// Legacy YAML/configuration options are rejected rather than silently discarded.
        /// </summary>
        public static async Task<string> SubmitAsync(string[] args = null)
        {
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            args ??= Environment.GetCommandLineArgs();
            foreach (string argument in args)
                if (string.Equals(argument, "-quit", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(argument, "-batchmode", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("FLOW_PLAN_CLI_EDITOR_LIFETIME_UNSUPPORTED: " + argument, nameof(args));
            for (int index = 0; index < args.Length; index++)
            {
                string argument = args[index];
                if (argument == null || !argument.StartsWith("-upilotFlow.", StringComparison.OrdinalIgnoreCase)) continue;
                string key = argument.Substring("-upilotFlow.".Length);
                if (!KnownArgument(key)) throw new ArgumentException("FLOW_PLAN_CLI_OPTION_UNSUPPORTED: " + argument, nameof(args));
                if (values.ContainsKey(key)) throw new ArgumentException("FLOW_PLAN_CLI_OPTION_DUPLICATE: " + argument, nameof(args));
                if (++index >= args.Length || string.IsNullOrWhiteSpace(args[index])
                    || args[index].StartsWith("-upilotFlow.", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("FLOW_PLAN_CLI_VALUE_REQUIRED: " + argument, nameof(args));
                values.Add(key, args[index]);
            }
            foreach (string key in new[] { "planPath", "operationId", "expectedPlanHash", "hashFormat" })
                if (!values.ContainsKey(key)) throw new ArgumentException("FLOW_PLAN_CLI_VALUE_REQUIRED: -upilotFlow." + key, nameof(args));

            using var pending = FlowExecutionService.BeginPendingFlow("cli-" + values["operationId"]);
            var eligible = FlowExecutionService.CaptureResetEligibility();
            string path = Path.GetFullPath(values["planPath"]);
            string json = await Task.Run(() => File.ReadAllText(path, new UTF8Encoding(false, true)));
            FlowExecutionService.RequireResetEligibility(eligible);
            return FlowExecutionService.StartFlowJson(values["operationId"], json, values["expectedPlanHash"], values["hashFormat"]);
        }

        private static bool KnownArgument(string key) =>
            key.Equals("planPath", StringComparison.OrdinalIgnoreCase)
            || key.Equals("operationId", StringComparison.OrdinalIgnoreCase)
            || key.Equals("expectedPlanHash", StringComparison.OrdinalIgnoreCase)
            || key.Equals("hashFormat", StringComparison.OrdinalIgnoreCase);
    }
}
