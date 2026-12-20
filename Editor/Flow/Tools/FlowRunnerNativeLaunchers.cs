using System;
using System.Collections.Generic;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Explicit source adapters to real native test hosts. Never executes Flow steps.</summary>
    public static class FlowRunnerNativeLaunchers
    {
        private static readonly Dictionary<string, Func<FlowRunnerNativeRequest, string>> Launchers = new(StringComparer.Ordinal);
        public static void Register(string sourcePath, Func<FlowRunnerNativeRequest, string> launch)
        {
            if (string.IsNullOrWhiteSpace(sourcePath) || launch == null) throw new ArgumentException("A source and native launcher are required.");
            Launchers.Add(sourcePath.Replace('\\', '/'), launch);
        }
        internal static bool Contains(string sourcePath) => sourcePath != null && Launchers.ContainsKey(sourcePath.Replace('\\', '/'));
        internal static string Launch(string sourcePath, FlowRunnerNativeRequest request) => Launchers[sourcePath.Replace('\\', '/')](request);
    }

    public sealed class FlowRunnerNativeRequest
    {
        private readonly IDisposable _pending;
        public string OperationId { get; }
        public string PlanJson { get; }
        public string PlanHash { get; }
        public string HashFormat { get; }
        public long LaunchDeadlineUtcMs { get; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            + (long)UPilotFlowProjectSettings.instance.RunnerPreparationTimeoutSeconds * 1000;
        internal FlowRunnerNativeRequest(string operationId, FlowSourceValidationResult validation)
        {
            _pending = FlowExecutionService.BeginPendingFlow("native-launch-" + operationId);
            OperationId = operationId; PlanJson = validation.authoredPlanJson;
            PlanHash = validation.planHash; HashFormat = validation.hashFormat;
        }
        private readonly Func<bool> _eligible = FlowExecutionService.CaptureResetEligibility();
        private bool _consumed;
        public IFlowContinuationClient CreateClient()
        {
            if (_consumed) throw new InvalidOperationException("FLOW_RUNNER_NATIVE_REQUEST_ALREADY_CONSUMED");
            _consumed = true;
            _pending.Dispose();
            FlowExecutionService.RequireResetEligibility(_eligible);
            if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= LaunchDeadlineUtcMs)
                throw new TimeoutException("FLOW_RUNNER_NATIVE_LAUNCH_EXPIRED");
            return FlowExecutionService.CreateFlowContinuationClient(OperationId, PlanJson, PlanHash, HashFormat);
        }
    }
}
