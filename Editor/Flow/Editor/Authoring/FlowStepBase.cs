namespace CodingRiver.UPilot.Flow
{
    /// <summary>Optional conveniences only; enforcement belongs to the executor.</summary>
    public abstract class FlowStepBase : IFlowStep, IFlowStepFailureDetails
    {
        private string _result = "{\"status\":\"Running\"}";
        private string _error;
        private FlowStepError _lastFailure;
        private System.Exception _originalException;
        private bool _failureReported;

        FlowStepError IFlowStepFailureDetails.ReadFailure(string code) =>
            _lastFailure != null && _lastFailure.code == code ? new FlowStepError { code = code, message = _lastFailure.message, diagnostic = _lastFailure.diagnostic } : null;
        System.Exception IFlowStepFailureDetails.OriginalException(string code) => _lastFailure != null && _lastFailure.code == code ? _originalException : null;
        bool IFlowStepFailureDetails.WasFailureReported(string code) => _lastFailure != null && _lastFailure.code == code && _failureReported;
        protected bool HasFailed { get; private set; }
        protected bool IsRunning { get; private set; } = true;
        public virtual string Validate(string runId, string instanceId, string contextJson, string arguments) => ValidationOk();
        public abstract void Execute(string runId, string instanceId, string contextJson, string arguments);
        public virtual string Poll(string runId, string instanceId, string contextJson, string arguments) => _result;
        public virtual string GetError(string runId, string instanceId, string contextJson, string errorCode, string arguments) =>
            _error ?? FlowStepJsonCodec.ErrorJson(errorCode);
        public virtual void Cancel(string runId, string instanceId, string contextJson, string arguments) { }
        public virtual string Cleanup(string runId, string instanceId, string contextJson, string arguments) => ResultJson("Succeeded");
        public virtual string Restore(string runId, string instanceId, string contextJson, string arguments) => "{\"status\":\"Unsupported\"}";
        protected void Succeed(bool warnings = false)
        { IsRunning = false; _result = ResultJson(warnings ? "SucceededWithWarnings" : "Succeeded"); }
        protected void Skip() { IsRunning = false; _result = ResultJson("Skipped"); }
        protected void Fail(string code, string message, string diagnostic = "")
            => Fail(code, message, diagnostic, null);
        protected void Fail(string code, string message, string diagnostic, System.Exception exception, bool reported = false)
        {
            var result = ResultJson("Failed", code);
            if (exception != null)
                diagnostic = string.IsNullOrEmpty(diagnostic) ? exception.ToString() : diagnostic + "\n" + exception;
            HasFailed = true;
            _error = FlowStepJsonCodec.ErrorJson(message, diagnostic);
            RememberFailure(code, message, diagnostic, exception, reported);
            IsRunning = false; _result = result;
        }
        protected void RememberFailure(string code, string message, string diagnostic = "", System.Exception exception = null, bool reported = false)
        {
            _lastFailure = new FlowStepError { code = code, message = message, diagnostic = diagnostic };
            _originalException = exception;
            _failureReported = reported;
        }
        protected string CleanupFailure(string code, string message, System.Exception exception = null)
        {
            RememberFailure(code, message, exception?.ToString() ?? "", exception);
            return ResultJson("Failed", code);
        }
        protected string ValidationError(string code, string message, System.Exception exception)
        {
            RememberFailure(code, message, exception.ToString(), exception);
            return ValidationError(code, message);
        }
        protected static string ValidationOk() => "{\"ok\":true}";
        protected static string ValidationError(string code, string message) =>
            FlowStepJsonCodec.ValidationErrorJson(code, message);
        protected static string ResultJson(string status, string errorCode = "") =>
            FlowStepJsonCodec.ResultJson(status, errorCode);
        /// <summary>构造并校验 Restore 协议，不改变当前执行结果或错误缓存。</summary>
        protected static string RestoreResultJson(string status, string errorCode = "") =>
            FlowStepJsonCodec.RestoreResultJson(status, errorCode);
        protected static void SaveCheckpoint(string runId, string instanceId, string checkpointJson) =>
            FlowStepServices.Current.SaveCheckpoint(runId, instanceId, checkpointJson);
        /// <summary>Keep a receipt-write failure separate while the caller propagates its original action error.</summary>
        protected static void TrySaveFailureReceipt(string instanceId, string context, System.Action save)
        {
            try { save(); }
            catch (System.Exception error) { FlowStepDiagnostics.Capture(instanceId).Exception(error, context); }
        }
        protected static void SaveSharedValue(string runId, string instanceId, string key, string valueJson) =>
            FlowStepServices.Current.SaveSharedValue(runId, instanceId, key, valueJson);
        protected static void PublishOutput(string runId, string instanceId, string key, string valueJson) =>
            FlowStepServices.Current.PublishOutput(runId, instanceId, key, valueJson);
        protected static string ReadInputsJson(string contextJson)
        {
            var root = FlowStepJsonCodec.ParseObject(contextJson);
            var inputs = FlowSchemaApi.Property(root, "inputs");
            return inputs == null ? "{}" : FlowStepJsonCodec.WriteJson(new System.Xml.Linq.XElement("root", inputs.Attributes(), inputs.Nodes()));
        }
        protected static void RegisterArtifact(string runId, string instanceId, string kind, string path) =>
            FlowStepServices.Current.RegisterArtifact(runId, instanceId, kind, path);
        /// <summary>在当前可写回调中安全发布并持久登记 UTF-8 文本附件。</summary>
        protected static string WriteTextArtifact(string runId, string instanceId, string kind, string fileName, string content) =>
            FlowStepServices.Current.WriteTextArtifact(runId, instanceId, kind, fileName, content);
        protected static string WriteJsonArtifact(string runId, string instanceId, string kind, string fileName, string rawJson) =>
            FlowStepServices.Current.WriteJsonArtifact(runId, instanceId, kind, fileName, rawJson);
        protected static string BeginSnapshotJson(string runId, string instanceId, string evidenceKey, string arguments) =>
            FlowStepServices.Current.BeginSnapshotJson(runId, instanceId, evidenceKey, arguments);
        protected static string PollSnapshotJson(string runId, string instanceId, string evidenceKey) =>
            FlowStepServices.Current.PollSnapshotJson(runId, instanceId, evidenceKey);
        protected static string CancelSnapshotJson(string runId, string instanceId, string evidenceKey) =>
            FlowStepServices.Current.CancelSnapshotJson(runId, instanceId, evidenceKey);
        protected static string SnapshotErrorJson(string runId, string instanceId, string evidenceKey) =>
            FlowStepServices.Current.SnapshotErrorJson(runId, instanceId, evidenceKey);
    }
}
