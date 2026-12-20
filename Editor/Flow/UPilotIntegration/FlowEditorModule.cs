using CodingRiver.UPilot.Flow;

[assembly: FlowEditorModuleAssembly(typeof(CodingRiver.UPilot.Flow.FlowEditorModule))]

namespace CodingRiver.UPilot.Flow
{
    public sealed class FlowEditorModule : IFlowEditorModule, IFlowResetStateSource, IFlowDeadlineStateSource, IFlowPluginAdmissionSource, IFlowDiagnosticOutput
    {
        public IFlowDefinitionServices Definitions => new Integration.FlowRegistryIntegration();
        public FlowProviderCapability[] ObserveProviderCapabilities() => Editor.FlowFixtureNativeProviders.ObserveCapabilities();
        public void DrawProjectSettings() => UPilotFlowProjectSettingsProvider.DrawGui();
        public void RegisterCommands(object bridge) => new FlowExecutionService((UPilotBridge)bridge).RegisterCommands();
        public FlowStepDiagnostics CaptureDiagnostics(string instanceId, string operationId)
        {
            var callback = FlowExecutionService.DiagnosticContext(operationId);
            return new FlowStepDiagnostics(this, callback?.DiagnosticMinimum ?? FlowJournal.ProjectLevel,
                operationId ?? FlowExecutionService.CallbackOperationId, instanceId ?? callback?.DiagnosticInstanceId);
        }
        public void WriteDiagnostic(FlowStepDiagnostics context, FlowDiagnosticLevel level, string message, System.Exception error)
        {
            string scope = context.OperationId;
            if (!string.IsNullOrEmpty(context.InstanceId)) scope += "/" + context.InstanceId;
            if (!string.IsNullOrEmpty(scope)) message = "[" + scope + "] " + message;
            Logger.WriteDiagnostic((Logger.LogLevel)level, "Flow", message, (Logger.LogLevel)context.Minimum, error, scope);
        }
        public FlowDeadlineSnapshot ObserveFlowDeadline() => FlowExecutionService.ObserveDeadlineSnapshot();
        public FlowResetSnapshot ObserveFlowReset() => FlowExecutionService.ObserveResetBoundary();
        public void ResetActive() => FlowExecutionService.ResetActive();
        public string RequirePluginCallback(string runId, string instanceId) => FlowExecutionService.RequirePluginCallback(runId, instanceId);
        public System.Action CapturePluginOwner(string runId, string instanceId)
        {
            RequirePluginCallback(runId, instanceId);
            return FlowExecutionService.CaptureOriginalAsyncOwner(runId, instanceId);
        }
        public long RemainingPluginMilliseconds(string runId, string instanceId) =>
            FlowExecutionService.RemainingPluginMilliseconds(runId, instanceId);
        public System.Action CapturePluginResourceRelease(string runId, string instanceId) =>
            FlowExecutionService.CapturePluginResourceRelease(runId, instanceId);
        public FlowActivitySnapshot ObserveActivity()
        {
            var snapshot = FlowExecutionService.GetCurrentSnapshot();
            return new FlowActivitySnapshot(snapshot.initialized, snapshot.busy, FlowJson.Copy(snapshot.run));
        }
    }
}
