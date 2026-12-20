using System;

namespace CodingRiver.UPilot.Flow
{
    public interface IFlowDiagnosticOutput
    {
        FlowStepDiagnostics CaptureDiagnostics(string instanceId, string operationId);
        void WriteDiagnostic(FlowStepDiagnostics context, FlowDiagnosticLevel level, string message, Exception error);
    }

    /// <summary>Framework diagnostic coordinates. Capture before registering asynchronous callbacks.</summary>
    public readonly struct FlowStepDiagnostics
    {
        public readonly string OperationId, InstanceId;
        public readonly FlowDiagnosticLevel Minimum;
        private readonly IFlowDiagnosticOutput _output;

        public FlowStepDiagnostics(IFlowDiagnosticOutput output, FlowDiagnosticLevel minimum, string operationId, string instanceId)
        { _output = output; Minimum = minimum; OperationId = operationId; InstanceId = instanceId; }

        public static FlowStepDiagnostics Capture(string instanceId = null, string operationId = null)
        {
            try
            {
                if (FlowEditorModules.Current is IFlowDiagnosticOutput output)
                    return output.CaptureDiagnostics(instanceId, operationId);
            }
            catch (Exception error)
            {
                // Discovery can fail before the integration is available. Preserve the caller's original failure.
                if (!(error is InvalidOperationException missing && missing.Message == "FLOW_EDITOR_MODULE_MISSING"))
                    WriteToConsole(FlowDiagnosticLevel.Exception, "Flow diagnostic host is unavailable.", error);
            }
            return new FlowStepDiagnostics(null, FlowDiagnosticLevel.Info, operationId, instanceId);
        }

        public void Debug(string message) => Write(FlowDiagnosticLevel.Debug, message);
        public void Info(string message) => Write(FlowDiagnosticLevel.Info, message);
        public void Warning(string message) => Write(FlowDiagnosticLevel.Warning, message);
        public void Error(string message) => Write(FlowDiagnosticLevel.Error, message);
        public void Exception(Exception error, string message = null) =>
            Write(FlowDiagnosticLevel.Exception, message ?? error?.Message ?? "Flow exception", error);

        private void Write(FlowDiagnosticLevel level, string message, Exception error = null)
        {
            if (_output != null)
            {
                try { _output.WriteDiagnostic(this, level, message, error); return; }
                catch (Exception sinkError) { WriteToConsole(FlowDiagnosticLevel.Exception, "Flow diagnostic output failed.", sinkError); }
            }
            if (level >= Minimum || level >= FlowDiagnosticLevel.Error) WriteToConsole(level, message, error);
        }

        private static void WriteToConsole(FlowDiagnosticLevel level, string message, Exception error)
        {
            // Final sink for a standalone module or failed logger. Never re-enter the failing file writer.
            try
            {
                if (error != null) UnityEngine.Debug.LogException(new InvalidOperationException(message, error));
                else if (level >= FlowDiagnosticLevel.Error) UnityEngine.Debug.LogError(message);
                else if (level == FlowDiagnosticLevel.Warning) UnityEngine.Debug.LogWarning(message);
                else UnityEngine.Debug.Log(message);
            }
            catch (Exception) { /* An unavailable Console must not replace a Step result or interrupt its subscribers. */ }
        }

        /// <summary>An accepted callback reports its propagated failure at the executor boundary.</summary>
        public void Rethrowing(Exception error, string message)
        {
            if (_output == null || string.IsNullOrEmpty(OperationId)) Exception(error, message);
        }
    }
}
