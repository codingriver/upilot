using System;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Optional JSON authoring adapter. The original executor owns admission, phases, deadlines and cleanup.</summary>
    public abstract class FlowJsonStepBase : FlowPhasedStepBase, IFlowPhaseContinuationStep, IFlowStepMetadataProvider, IFlowEffectiveArgumentValidator
    {
        private FlowArgumentReader _arguments;
        protected string DiagnosticStepId => ((FlowStepAttribute)Attribute.GetCustomAttribute(GetType(), typeof(FlowStepAttribute)))?.Id ?? GetType().Name;
        private int _observation;
        private bool _cleanupRequested, _cleanupFinished;
        private string _cleanupError;

        /// <summary>Pure argument declaration. Required applies to static arguments; bindings are optional overrides.</summary>
        protected virtual FlowArgumentSchema Arguments => new FlowArgumentSchema();
        /// <summary>Side-effect-free output declaration.</summary>
        protected virtual FlowArgumentSchema Outputs => new FlowArgumentSchema();
        /// <summary>Allowed authoritative Editor modes.</summary>
        protected virtual string[] AllowedModes => new[] { "edit", "play", "pause" };
        /// <summary>Required executor capabilities.</summary>
        protected virtual string[] Requirements => new[] { "authoritativeEditor" };
        /// <summary>Whether this occurrence needs a committed release callback during Cleanup.</summary>
        protected virtual bool OwnsTransientResource => false;
        /// <summary>Stable operation prefix for this adapter's phases.</summary>
        protected virtual string PhasePrefix => "flow.json";
        /// <summary>Stable invalid-argument error code.</summary>
        protected virtual string ArgumentInvalidCode => "FLOW_ARGUMENT_INVALID";
        /// <summary>Fallback code for failures without an IFlowStepFailure code.</summary>
        protected virtual string FailureCode => "FLOW_JSON_STEP_FAILED";

        /// <summary>JSON metadata; recovery remains unsupported unless implemented by a different base.</summary>
        public FlowStepMetadata DescribeMetadata()
        {
            var arguments = Arguments;
            return new FlowStepMetadata {
                argumentEncoding = "json", argumentSchema = arguments.ToJson(),
                inputSchema = FlowServiceBinding.DefinitionServices.WriteJson(arguments.Snapshot(includeRequired: false)), outputSchema = Outputs.ToJson(),
                supportsBoundInputs = true, allowedModes = AllowedModes, requirements = Requirements, recoverySupport = "unsupported", readOnly = false
            };
        }
        /// <summary>Additional pure cross-field validation.</summary>
        protected virtual void ValidateArguments(FlowArgumentReader arguments) { }
        /// <summary>Reject a pure business argument constraint with a stable field and error code.</summary>
        protected static void RequireArgument(bool condition, string field, string code, string message) =>
            FlowArgumentChecks.Require(condition, field, code, message);
        protected static void RequireNotBlank(string value, string field, string code = "FLOW_ARGUMENT_BLANK") =>
            FlowArgumentChecks.NotBlank(value, field, code);
        protected static void RequireUnique<T>(System.Collections.Generic.IEnumerable<T> values, string field,
            string code = "FLOW_ARGUMENT_DUPLICATE") => FlowArgumentChecks.Unique(values, field, code);
        protected static void RequireRange(long value, long minimum, long maximum, string field,
            string code = "FLOW_ARGUMENT_RANGE") => FlowArgumentChecks.InRange(value, minimum, maximum, field, code);
        protected static void RequireRange(double value, double minimum, double maximum, string field,
            string code = "FLOW_ARGUMENT_RANGE") => FlowArgumentChecks.InRange(value, minimum, maximum, field, code);
        protected static void RequireOneOf<T>(T value, System.Collections.Generic.IEnumerable<T> choices, string field,
            string code = "FLOW_ARGUMENT_CHOICE") => FlowArgumentChecks.OneOf(value, choices, field, code);

        private FlowArgumentReader ReadCheckedArguments(FlowArgumentValidationRequest request, out string[] deferred)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            var schema = Arguments;
            // Preserve the original authoring contract: required fields must be static arguments.
            schema.Read(request.argumentsJson);
            var arguments = FlowArgumentReader.Merge(request.argumentsJson, request.resolvedInputsJson, schema);
            deferred = (request.unresolvedInputNames ?? Array.Empty<string>()).Distinct(StringComparer.Ordinal).OrderBy(v => v, StringComparer.Ordinal).ToArray();
            foreach (string name in deferred)
                if (name == null || FlowArgumentSchema.Property(FlowArgumentSchema.Property(schema.Snapshot(), "properties"), name) == null)
                    throw new FlowArgumentValidationException(ArgumentInvalidCode, name, "Unresolved binding refers to an undeclared argument.");
            return arguments;
        }
        public FlowArgumentValidationResult ValidateEffectiveArguments(FlowArgumentValidationRequest request)
        {
            string stage = "argumentSchema";
            try
            {
                var arguments = ReadCheckedArguments(request, out var deferred);
                if (!request.schemaOnly && deferred.Length != 0 && this is IFlowTraceInstallStep)
                    throw new FlowArgumentValidationException("TRACER_TARGET_NOT_KNOWN_BEFORE_CASE", deferred[0], "追踪目标必须由字面量或当前测试项输入确定，不能绑定运行时输出。");
                // Never check cross-field rules against fallbacks for an unresolved override.
                if (deferred.Length == 0 && !request.schemaOnly)
                { stage = "argumentBusiness"; ValidateArguments(arguments); }
                return new FlowArgumentValidationResult { ok = true, deferredFields = deferred };
            }
            catch (FormatException error)
            {
                var rejection = error as FlowArgumentValidationException;
                return new FlowArgumentValidationResult { ok = false, exception = error, diagnostics = new[] { new FlowDiagnostic {
                    code = rejection?.Code ?? ArgumentInvalidCode, argumentPath = rejection?.FieldPath ?? "",
                    message = DiagnosticStepId + ".input: " + error.Message, stage = stage
                } } };
            }
        }
        public sealed override string Validate(string runId, string instanceId, string contextJson, string arguments)
        {
            var result = ValidateEffectiveArguments(new FlowArgumentValidationRequest { argumentsJson = arguments });
            return UnityEngine.JsonUtility.ToJson(result);
        }
        public sealed override void Execute(string runId, string instanceId, string contextJson, string arguments)
        {
            _arguments = ReadCheckedArguments(new FlowArgumentValidationRequest {
                argumentsJson = arguments, resolvedInputsJson = ReadInputsJson(contextJson)
            }, out _);
            ValidateArguments(_arguments);
            ProposePhase(runId, instanceId, "begin", PhasePrefix + ".begin", _arguments.ToJson());
        }
        public sealed override void ExecuteCommittedPhase(FlowCommittedPhase phase)
        {
            RequirePhase(phase, phase.Operation, phase.Purpose);
            try
            {
                if (phase.Operation == PhasePrefix + ".release" && phase.Purpose == FlowPhasePurpose.Cleanup)
                { Release(phase); _cleanupFinished = true; return; }
                RequirePhase(phase, phase.Operation);
                if (phase.Operation == PhasePrefix + ".begin") Begin(phase, _arguments);
                else if (phase.Operation == PhasePrefix + ".observe") Observe(phase, _arguments);
                else throw new FlowStepException("FLOW_JSON_PHASE_INVALID", "Unknown JSON step phase.");
            }
            catch (Exception error)
            {
                string code = error is IFlowStepFailure failure && !string.IsNullOrWhiteSpace(failure.Code) ? failure.Code : FailureCode;
                if (phase.Purpose == FlowPhasePurpose.Cleanup) { _cleanupError = code; _cleanupFinished = true; }
                else Fail(code, error.Message, error.ToString());
                try { ReportException(phase, error); }
                catch (Exception sinkError)
                {
                    if (!ReferenceEquals(sinkError, error))
                        FlowStepDiagnostics.Capture(phase.InstanceId).Exception(sinkError, "Flow Step exception reporter failed.");
                }
                RememberFailure(code, error.Message, error.ToString(), error, reported: ReferenceEquals(_reportedException, error));
                _reportedException = null;
            }
        }
        public void PlanNextPhase(FlowPhaseContinuation continuation)
        {
            if (IsRunning) ProposePhase(continuation.PreviousPhase.RunId, continuation.PreviousPhase.InstanceId,
                "observe" + ++_observation, PhasePrefix + ".observe", "{}", FlowPhasePurpose.Business, continuation.PreviousPhase.TicketId);
        }
        /// <summary>Perform the initial business action only after the executor commits its phase.</summary>
        protected abstract void Begin(FlowCommittedPhase phase, FlowArgumentReader arguments);
        /// <summary>Observe or advance business work in the next executor-committed phase.</summary>
        protected virtual void Observe(FlowCommittedPhase phase, FlowArgumentReader arguments) { }
        /// <summary>Release this occurrence's transient resource in the executor's original cleanup budget.</summary>
        protected virtual void Release(FlowCommittedPhase phase) { }
        /// <summary>Return an unverified release through the normal cleanup result, preserving its original fault.</summary>
        protected void FailRelease(string code, string message, Exception failure, bool reported)
        {
            _cleanupError = code;
            RememberFailure(code, message, failure?.ToString() ?? "", failure, reported);
        }
        /// <summary>Overrides that handle the original diagnostic call MarkExceptionReported even when its level is filtered.</summary>
        protected virtual void ReportException(FlowCommittedPhase phase, Exception error)
        {
            var diagnostics = FlowStepDiagnostics.Capture(phase.InstanceId);
            if (phase.Purpose == FlowPhasePurpose.Business && error is FlowStepException declared
                && FlowBusinessDiagnostic.Matches(phase.ExpectedBusinessErrorCodes, declared.Code, error))
                diagnostics.Info(FlowBusinessDiagnostic.Message(declared.Code, phase.InstanceId, error.Message));
            else diagnostics.Exception(error);
            MarkExceptionReported(error);
        }
        /// <summary>Acknowledge the exact exception already handled by this callback. Recording evidence alone needs no acknowledgement.</summary>
        protected void MarkExceptionReported(Exception error) => _reportedException = error;
        private Exception _reportedException;
        public sealed override string Cleanup(string runId, string instanceId, string contextJson, string arguments)
        {
            if (!_cleanupRequested && !OwnsTransientResource) return ResultJson("Succeeded");
            if (!_cleanupRequested) { _cleanupRequested = true; ProposePhase(runId, instanceId, "release", PhasePrefix + ".release", "{}", FlowPhasePurpose.Cleanup); }
            return !_cleanupFinished ? ResultJson("Running") : ResultJson(_cleanupError == null ? "Succeeded" : "Failed", _cleanupError ?? "");
        }
        /// <summary>Validate a raw JSON output against its declared field and publish through the original executor.</summary>
        protected void OutputJson(FlowCommittedPhase phase, string key, string json)
        {
            var services = FlowServiceBinding.DefinitionServices;
            services.ValidateArtifactJson(json);
            var declaration = FlowArgumentSchema.Property(FlowArgumentSchema.Property(Outputs.Snapshot(), "properties"), key);
            if (declaration == null) throw new FlowStepException("FLOW_OUTPUT_UNDECLARED", "Undeclared output: " + key);
            try { services.ValidateSchema(services.ParseJson(json), declaration); }
            catch (FlowArgumentValidationException error)
            {
                throw new FlowArgumentValidationException(error.Code, key, DiagnosticStepId + ".output." + key + ": " + error.Message, error);
            }
            PublishOutput(phase.RunId, phase.InstanceId, key, json);
        }
        /// <summary>Publish a declared Boolean.</summary>
        protected void Output(FlowCommittedPhase phase, string key, bool value) => OutputJson(phase, key, value ? "true" : "false");
        /// <summary>Publish a declared signed integer without precision loss.</summary>
        protected void Output(FlowCommittedPhase phase, string key, long value) => OutputJson(phase, key, value.ToString(CultureInfo.InvariantCulture));
        /// <summary>Publish a declared unsigned integer without precision loss.</summary>
        protected void Output(FlowCommittedPhase phase, string key, ulong value) => OutputJson(phase, key, value.ToString(CultureInfo.InvariantCulture));
        /// <summary>Publish a declared finite number.</summary>
        protected void Output(FlowCommittedPhase phase, string key, double value)
        {
            if (!FlowArgumentSchema.Finite(value)) throw new FormatException("Output must be finite.");
            OutputJson(phase, key, value.ToString("R", CultureInfo.InvariantCulture));
        }
        /// <summary>Publish a declared string with official JSON escaping.</summary>
        protected void Output(FlowCommittedPhase phase, string key, string value)
        {
            if (value == null) throw new ArgumentNullException(nameof(value));
            OutputJson(phase, key, FlowServiceBinding.DefinitionServices.WriteJson(FlowArgumentSchema.Node("root", "string", value)));
        }
    }
}
