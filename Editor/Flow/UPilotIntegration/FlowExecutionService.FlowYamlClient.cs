using System;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowExecutionService
    {
        [Serializable] private sealed class ImportedFlowClientPlan
        {
            public bool ok, emptySelection;
            public string authoredPlanJson;
            public ImportedFlowClientValidation flowValidation;
        }
        [Serializable] private sealed class ImportedFlowClientValidation
        { public bool ok; public string planHash, hashFormat; }
        // Keep the public exception type and response body. Only the validating owner can set this receipt.
        internal static readonly object ValidationRejectionReported = new object();
        [Serializable] private sealed class ImportedFlowClientState
        {
            public bool ok, started, terminal;
            public string runId, suiteRunId, operationId, status, phase, error;
            public SuiteStartReceipt startReceipt;
        }

        /// <summary>
        /// Optional presentation observers receive detached public owner snapshots. They acquire no
        /// execution, cleanup, reporting or continuation authority. Available without advanced SDKs.
        /// </summary>
        public static event Action<string> FlowStateObserved;

        /// <summary>
        /// Import once, submit once, and observe the original owner on the Editor thread. Cancellation
        /// is sent once to that owner; observation continues until its verified public terminal state.
        /// When supplied, beforeStart is a required synchronous admission guard after import and
        /// immediately before Start. Its failure propagates without submitting or replaying a plan.
        /// This Task API does not provide an NUnit invocation lease. RequireOfficial plans must use
        /// the original UnityTest and FlowNUnit continuation API instead.
        /// </summary>
        public static async Task<string> RunFlowYamlPlanJsonAsync(string importRequestJson,
            CancellationToken cancellationToken = default, Action<string> stateObserved = null,
            string initialControl = "", Action<string> importObserved = null, Action beforeStart = null)
        {
            RequireMainThread();
            cancellationToken.ThrowIfCancellationRequested();
            using var pending = BeginPendingFlow(Guid.NewGuid().ToString("N"));
            var eligible = CaptureResetEligibility();
            string importedJson = await ImportFlowYamlPlanJsonAsync(importRequestJson, cancellationToken);
            RequireMainThread();
            RequireResetEligibility(eligible);
            var imported = JsonUtility.FromJson<ImportedFlowClientPlan>(importedJson);
            string importScope = Guid.NewGuid().ToString("N");
            try { NotifyFlowObserver(importObserved, importedJson, importScope); }
            finally { CodingRiver.UPilot.Logger.CloseDiagnostics(importScope); }
            if (imported == null || !imported.ok) throw new InvalidOperationException("FLOW_YAML_IMPORT_REJECTED: " + importedJson);
            if (imported.emptySelection) return importedJson;
            if (imported.flowValidation == null || !imported.flowValidation.ok)
                throw new InvalidOperationException("FLOW_YAML_VALIDATION_REQUIRED: " + importedJson);
            return await RunValidatedFlowPlanAsync(imported.authoredPlanJson, imported.flowValidation,
                cancellationToken, stateObserved, initialControl, beforeStart);
        }

        /// <summary>Validate native input once, start once, and observe the same owner used by YAML clients.</summary>
        public static async Task<string> RunFlowPlanJsonAsync(string planJson,
            CancellationToken cancellationToken = default, Action<string> stateObserved = null,
            string initialControl = "", Action beforeStart = null)
        {
            RequireMainThread();
            cancellationToken.ThrowIfCancellationRequested();
            using var pending = BeginPendingFlow("json-client-" + Guid.NewGuid().ToString("N"));
            string validationJson = ValidateFlowJson(planJson);
            var validation = JsonUtility.FromJson<ImportedFlowClientValidation>(validationJson);
            if (validation?.ok != true)
            {
                var rejection = new InvalidOperationException("FLOW_PLAN_VALIDATION_REJECTED: " + validationJson);
                if (validation != null) rejection.Data[ValidationRejectionReported] = true;
                throw rejection;
            }
            return await RunValidatedFlowPlanAsync(planJson, validation, cancellationToken, stateObserved, initialControl, beforeStart);
        }

        private static async Task<string> RunValidatedFlowPlanAsync(string planJson, ImportedFlowClientValidation validation,
            CancellationToken cancellationToken, Action<string> stateObserved, string initialControl, Action beforeStart)
        {
            string operationId = Guid.NewGuid().ToString("N");
            using var pending = BeginPendingFlow(operationId);
            var eligible = CaptureResetEligibility();
            try
            {
                RequireMainThread();
                cancellationToken.ThrowIfCancellationRequested();
                // Required synchronous admission, unlike presentation observers: exceptions prevent Start.
                // No await or notification may separate this final guard from the original Start call.
                beforeStart?.Invoke();
                RequireResetEligibility(eligible);
                cancellationToken.ThrowIfCancellationRequested();
                string stateJson = string.IsNullOrEmpty(initialControl)
                    ? StartFlowJson(operationId, planJson, validation.planHash, validation.hashFormat)
                    : StartControlledFlowJson(operationId, planJson, validation.planHash,
                        validation.hashFormat, Guid.NewGuid().ToString("N"), initialControl);
                var first = JsonUtility.FromJson<ImportedFlowClientState>(stateJson);
                string runId = first?.suiteRunId;
                if (first == null || !first.ok || !first.started || string.IsNullOrEmpty(runId) || first.operationId != operationId)
                    throw new InvalidOperationException("FLOW_START_REJECTED: " + stateJson);
                bool cancellationSent = false;
                while (true)
                {
                    RequireMainThread();
                    var state = JsonUtility.FromJson<ImportedFlowClientState>(stateJson);
                    if (state == null || state.suiteRunId != runId || state.operationId != operationId)
                        throw new InvalidOperationException("FLOW_CLIENT_ORIGINAL_IDENTITY_MISMATCH");
                    NotifyFlowObserver(stateObserved, stateJson, operationId);
                    var observers = FlowStateObserved;
                    if (observers != null)
                        foreach (Action<string> observer in observers.GetInvocationList()) NotifyFlowObserver(observer, stateJson, operationId);
                    if (state.startReceipt?.status == "Unverified")
                        throw new InvalidOperationException("FLOW_ACCEPTANCE_UNVERIFIED: " + stateJson);
                    if (state.terminal) return stateJson;
                    if (cancellationToken.IsCancellationRequested && !cancellationSent)
                    {
                        cancellationSent = true;
                        CancelFlowJson(runId, operationId);
                    }
                    await Task.Yield();
                    RequireResetEligibility(eligible);
                    stateJson = FlowStateJson(runId, operationId);
                }
            }
            finally { CodingRiver.UPilot.Logger.CloseDiagnostics(operationId); }
        }
        /// <summary>Ordinary CLI entry, available without the advanced compatibility assembly.</summary>
        public static void RunFlowYamlPlanFromCommandLine() { _ = RunFlowYamlCliAsync(); }
        private static async Task RunFlowYamlCliAsync()
        {
            int exitCode = 2;
            try
            {
                var args = Environment.GetCommandLineArgs();
                if (Array.Exists(args, value => string.Equals(value, "-quit", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(value, "-batchmode", StringComparison.OrdinalIgnoreCase)))
                    throw new ArgumentException("FLOW_CLI_REQUIRES_INTERACTIVE_EDITOR_WITHOUT_QUIT");
                int index = Array.FindIndex(args, value => string.Equals(value, "-upilotFlow.importRequest", StringComparison.Ordinal));
                if (index < 0 || index + 1 >= args.Length) throw new ArgumentException("FLOW_CLI_IMPORT_REQUEST_FILE_REQUIRED");
                using var pending = BeginPendingFlow("yaml-cli-" + Guid.NewGuid().ToString("N"));
                var eligible = CaptureResetEligibility();
                string path = System.IO.Path.GetFullPath(args[index + 1]);
                string request = await Task.Run(() => System.IO.File.ReadAllText(path));
                RequireResetEligibility(eligible);
                string json = await RunFlowYamlPlanJsonAsync(request);
                var imported = JsonUtility.FromJson<ImportedFlowClientPlan>(json);
                if (imported?.emptySelection == true) exitCode = 0;
                else
                {
                    var state = JsonUtility.FromJson<ImportedFlowClientState>(json);
                    exitCode = state?.terminal == true && (state.status == "Succeeded" || state.status == "SucceededWithWarnings" || state.status == "Skipped")
                        ? 0 : state?.terminal == true && state.status == "Failed" ? 1 : 2;
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception error) { CodingRiver.UPilot.Logger.LogException(error); }
            UnityEditor.EditorApplication.Exit(exitCode);
        }

        private static void NotifyFlowObserver(Action<string> observer, string stateJson, string operationId)
        {
            if (observer == null) return;
            try { observer(stateJson); }
            catch (Exception error) { CodingRiver.UPilot.Logger.ReportFailure("FLOW_OBSERVER", "Public Flow presentation observer failed.", error,
                scope: operationId, fingerprint: observer.Method.DeclaringType?.FullName + "." + observer.Method.Name); }
        }
    }
}
