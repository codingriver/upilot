using CodingRiver.UPilot.Flow;
using System;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;
using CodingRiver.UPilot.Execution;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    internal sealed class FlowMethodCallArguments
    {
        internal UPilotReflectionService.PreparedSynchronousCall prepared;
        internal bool hasExpected, expectedNull;
        internal FlowValue expected;
        internal string op;
        internal double tolerance;

        internal static FlowMethodCallArguments Parse(string arguments, bool signatureOnly = false)
        {
            var root = FlowCapabilityJson.Object(arguments, "typeName", "methodName", "parameterTypeNames",
                "parameters", "expected", "op", "tolerance");
            var types = root.Element("parameterTypeNames");
            if (types == null) throw new FormatException("parameterTypeNames is required; use [] for no parameters.");
            FlowStepJsonCodec.RequireType(types, "array");
            string[] names = types.Elements().Select(node =>
            {
                FlowStepJsonCodec.RequireType(node, "string"); return node.Value;
            }).ToArray();
            var values = root.Element("parameters");
            string typeName = FlowCapabilityJson.String(root, "typeName", required: true);
            string methodName = FlowCapabilityJson.String(root, "methodName", required: true);
            UPilotReflectionService.PreparedSynchronousCall prepared = null;
            Type returnType;
            if (signatureOnly) returnType = UPilotReflectionService.SynchronousReturnType(typeName, methodName, names);
            else
            {
                if (values == null) throw new FlowArgumentValidationException("STEP_METHOD_ARGUMENT_INVALID", "parameters", "Supply parameters or bind the whole array; use [] for no parameters.");
                FlowStepJsonCodec.RequireType(values, "array");
                prepared = UPilotReflectionService.PrepareSynchronousCall(typeName, methodName, names, FlowCapabilityJson.Json(values));
                returnType = prepared.ReturnType;
            }
            var result = new FlowMethodCallArguments
            {
                prepared = prepared,
                hasExpected = root.Element("expected") != null,
                op = FlowCapabilityJson.String(root, "op", "eq"),
                tolerance = FlowCapabilityJson.Number(root, "tolerance")
            };
            if (!result.hasExpected)
            {
                if (root.Element("op") != null || root.Element("tolerance") != null)
                    throw new FormatException("op and tolerance require expected.");
                return result;
            }
            if (returnType == typeof(string[])) throw new FormatException("Use a typed output binding for a string array. expected is scalar only.");
            if (returnType == typeof(void)) throw new FormatException("A void method cannot have expected.");
            result.expectedNull = (string)root.Element("expected").Attribute("type") == "null";
            if (result.expectedNull)
            {
                if (returnType != typeof(string) || result.op != "eq" || result.tolerance != 0)
                    throw new FormatException("Only string results support expected=null, using eq without a tolerance.");
            }
            else
            {
                result.expected = FlowValue.FromJson(ValueType(returnType), FlowCapabilityJson.Json(root.Element("expected")));
                if (result.op == "approx" && root.Element("tolerance") == null)
                    throw new FormatException("approx requires an explicit tolerance.");
                FlowValueComparer.ValidateComparison(result.expected, result.op, result.tolerance);
            }
            return result;
        }

        internal bool Matches(string valueJson)
        {
            if (!hasExpected) return true;
            bool actualNull = (string)FlowStepJsonCodec.ParseJson(valueJson).Attribute("type") == "null";
            if (actualNull || expectedNull) return actualNull && expectedNull;
            return FlowValueComparer.Matches(FlowValue.FromJson(ValueType(prepared.Method.ReturnType), valueJson),
                expected, op, tolerance);
        }

        private static string ValueType(Type type) => type == typeof(bool) ? "boolean"
            : type == typeof(int) || type == typeof(long) ? "integer"
            : type == typeof(float) || type == typeof(double) ? "number" : "string";
    }

    [Serializable]
    internal sealed class FlowMethodCallEvidence
    {
        public string runId, instanceId, arguments, typeIdentity, signature, returnType, parametersJson;
        public bool intent, returned, sideEffectsMayHaveOccurred, assertionRequested, matched;
        public long observedAtUtcMs;
        public string resultJson, receiptJson, reason, errorCode, exceptionType, exceptionMessage, stackTrace, diagnostic;
    }

    [Serializable] internal sealed class FlowMethodCallPhaseIntent
    {
        public string moduleRevision, evidenceJson;
        public int methodToken;
    }

    [FlowStep("upilot.method_call", Subtitle = "调用指定静态方法", Description = "通过共享 MCP 反射服务调用精确的公开静态同步方法，可选地断言其简单返回值。")]
    public sealed class MethodCallStep : FlowPhasedStepBase, IFlowStepMetadataProvider, IFlowEffectiveArgumentValidator
    {
        public override string Validate(string runId, string instanceId, string contextJson, string arguments)
        {
            try { FlowMethodCallArguments.Parse(arguments); return ValidationOk(); }
            catch (ExecutionContractException ex) { return ValidationError(ex.Code, ex.Message); }
            catch (FormatException ex) { return ValidationError("STEP_METHOD_ARGUMENT_INVALID", ex.Message); }
        }

        private static string EffectiveArguments(string authored, string inputsJson)
        {
            var inputs = FlowStepJsonCodec.ParseObject(string.IsNullOrEmpty(inputsJson) ? "{}" : inputsJson);
            if (!inputs.HasElements) return authored;
            if (inputs.Elements().Any(n => FlowSchemaApi.Name(n) != "parameters"))
                throw new FlowArgumentValidationException("STEP_METHOD_ARGUMENT_INVALID", "bindings", "Only parameters may be bound.");
            var result = FlowStepJsonCodec.ParseObject(authored);
            FlowStepJsonCodec.SetProperty(result, "parameters", new XElement(inputs.Element("parameters")));
            return FlowStepJsonCodec.WriteJson(result);
        }

        public FlowArgumentValidationResult ValidateEffectiveArguments(FlowArgumentValidationRequest request)
        {
            try
            {
                var deferred = request.unresolvedInputNames ?? Array.Empty<string>();
                if (deferred.Any(n => n != "parameters")) throw new FormatException("Only parameters may be bound.");
                FlowMethodCallArguments.Parse(EffectiveArguments(request.argumentsJson, request.resolvedInputsJson),
                    signatureOnly: request.schemaOnly || deferred.Length != 0);
                return new FlowArgumentValidationResult { ok = true, deferredFields = deferred };
            }
            catch (Exception ex) when (ex is ExecutionContractException || ex is FormatException)
            {
                var contract = ex as ExecutionContractException; var field = ex as FlowArgumentValidationException;
                return new FlowArgumentValidationResult { exception = ex, diagnostics = new[] { new FlowDiagnostic {
                    code = contract?.Code ?? field?.Code ?? "STEP_METHOD_ARGUMENT_INVALID", severity = "error",
                    stage = "argumentBusiness", argumentPath = field?.FieldPath ?? (contract == null ? "" : Detail(contract, "argumentPath")), message = ex.Message } } };
            }
        }

        public override void Execute(string runId, string instanceId, string contextJson, string arguments)
        {
            UPilotEditorAutomationService.RequireMutationAllowed();
            arguments = EffectiveArguments(arguments, ReadInputsJson(contextJson));
            var parsed = FlowMethodCallArguments.Parse(arguments);
            var service = UPilotBridge.Instance.ReflectionService;
            if (service == null) throw new FlowStepException("STEP_METHOD_SERVICE_UNAVAILABLE", "The shared reflection service is unavailable.");
            var prepared = parsed.prepared;
            var evidence = new FlowMethodCallEvidence
            {
                runId = runId, instanceId = instanceId, arguments = arguments,
                typeIdentity = prepared.TypeIdentity, signature = prepared.Signature,
                returnType = prepared.ReturnTypeName, parametersJson = prepared.ArgumentsJson,
                intent = true, assertionRequested = parsed.hasExpected, reason = "InvocationIntent",
                observedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            };
            // A failed durable write must prevent the call, including target type initialization.
            SaveCheckpoint(runId, instanceId, JsonUtility.ToJson(evidence));
            if (AcceptedExecution)
            {
                var intent = new FlowMethodCallPhaseIntent { evidenceJson = JsonUtility.ToJson(evidence),
                    moduleRevision = prepared.Method.Module.ModuleVersionId.ToString("D"), methodToken = prepared.Method.MetadataToken };
                ProposePhase(runId, instanceId, "invoke", "editor.method.invoke", JsonUtility.ToJson(intent)); return;
            }
            Invoke(runId, instanceId, parsed, prepared, service, evidence);
        }
        public override void ExecuteCommittedPhase(FlowCommittedPhase phase)
        {
            RequirePhase(phase, "editor.method.invoke");
            var intent = JsonUtility.FromJson<FlowMethodCallPhaseIntent>(phase.PayloadJson);
            var evidence = JsonUtility.FromJson<FlowMethodCallEvidence>(intent.evidenceJson);
            if (evidence.runId != phase.RunId || evidence.instanceId != phase.InstanceId || evidence.arguments != EffectiveArguments(phase.Arguments, ReadInputsJson(phase.ContextJson)))
                throw new FlowStepException("FLOW_PHASE_PAYLOAD_MISMATCH", "Method intent identity differs from its committed occurrence.");
            var parsed = FlowMethodCallArguments.Parse(evidence.arguments); var prepared = parsed.prepared;
            if (prepared.TypeIdentity != evidence.typeIdentity || prepared.Signature != evidence.signature
                || prepared.ReturnTypeName != evidence.returnType || prepared.ArgumentsJson != evidence.parametersJson
                || prepared.Method.Module.ModuleVersionId.ToString("D") != intent.moduleRevision || prepared.Method.MetadataToken != intent.methodToken)
                throw new FlowStepException("STEP_METHOD_IDENTITY_CHANGED", "The exact prepared method changed before dispatch.");
            UPilotEditorAutomationService.RequireMutationAllowed();
            var service = UPilotBridge.Instance.ReflectionService;
            if (service == null) throw new FlowStepException("STEP_METHOD_SERVICE_UNAVAILABLE", "The shared reflection service is unavailable.");
            Invoke(phase.RunId, phase.InstanceId, parsed, prepared, service, evidence);
        }
        private void Invoke(string runId, string instanceId, FlowMethodCallArguments parsed,
            UPilotReflectionService.PreparedSynchronousCall prepared, UPilotReflectionService service, FlowMethodCallEvidence evidence)
        {
            var boundary = new UPilotReflectionService.CallExecutionBoundary();
            ReflectionCallResultPayload result;
            try { result = service.InvokePreparedSynchronousCall(prepared, boundary); }
            catch (Exception ex)
            {
                var error = UPilotReflectionService.CallError(ex, boundary.SideEffectsMayHaveOccurred);
                evidence.sideEffectsMayHaveOccurred = boundary.SideEffectsMayHaveOccurred;
                evidence.errorCode = error.Code; evidence.reason = "InvocationFailed";
                evidence.exceptionType = Detail(error, "exceptionType");
                evidence.exceptionMessage = Detail(error, "exceptionMessage");
                evidence.stackTrace = Detail(error, "stackTrace"); evidence.diagnostic = ex.ToString();
                evidence.observedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                SaveCheckpoint(runId, instanceId, JsonUtility.ToJson(evidence));
                throw new FlowStepException(error.Code, error.Message, error);
            }
            evidence.returned = true;
            evidence.sideEffectsMayHaveOccurred = boundary.SideEffectsMayHaveOccurred;
            evidence.receiptJson = JsonUtility.ToJson(result);
            evidence.resultJson = result.resultValue.valueJson;
            evidence.observedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            evidence.reason = "InvocationReturned";
            // Keep the receipt even if comparison or publishing subsequently fails.
            SaveCheckpoint(runId, instanceId, JsonUtility.ToJson(evidence));
            evidence.matched = parsed.Matches(evidence.resultJson);
            evidence.reason = !parsed.hasExpected ? "InvocationCompleted" : evidence.matched ? "Matched" : "ReturnValueMismatch";
            SaveCheckpoint(runId, instanceId, JsonUtility.ToJson(evidence));
            if (!evidence.matched)
            {
                Fail("STEP_ASSERTION_FAILED", "The method returned but its value did not match expected.", JsonUtility.ToJson(evidence));
                return;
            }
            PublishOutput(runId, instanceId, "value", evidence.resultJson);
            // Preserve the original wire value. A nullable result cannot satisfy a typed binding.
            if (prepared.ReturnType == typeof(string) && evidence.resultJson != "null")
                PublishOutput(runId, instanceId, "stringValue", evidence.resultJson);
            if (prepared.ReturnType == typeof(string[]) && evidence.resultJson != "null")
            {
                var array = FlowStepJsonCodec.ParseJson(evidence.resultJson);
                if (array.Elements().All(item => (string)item.Attribute("type") == "string"))
                    PublishOutput(runId, instanceId, "stringArrayValue", evidence.resultJson);
            }
            PublishOutput(runId, instanceId, "returnType", FlowValue.String(evidence.returnType).valueJson);
            Succeed();
        }

        private static string Detail(ExecutionContractException error, string name) =>
            error.Detail.TryGetValue(name, out var value) ? Convert.ToString(value, CultureInfo.InvariantCulture) : "";

        public FlowStepMetadata DescribeMetadata() => new()
        {
            argumentSchema = "{\"type\":\"object\",\"properties\":{\"typeName\":{\"type\":\"string\"},\"methodName\":{\"type\":\"string\"},"
                + "\"parameterTypeNames\":{\"type\":\"array\",\"items\":{\"type\":\"string\"}},\"parameters\":{\"type\":\"array\",\"items\":{}},"
                + "\"expected\":{},\"op\":{\"type\":\"string\",\"enum\":[\"eq\",\"contains\",\"gt\",\"gte\",\"lt\",\"lte\",\"approx\"]},\"tolerance\":{\"type\":\"number\"}},"
                + "\"required\":[\"typeName\",\"methodName\",\"parameterTypeNames\"],\"additionalProperties\":false}",
            allowedModes = new[] { "edit", "play", "pause" }, requirements = new[] { "authoritativeEditor", "writeAccess" },
            resourceClaims = new[] { "projectMethodInvocation" }, completionKind = "methodReturn", recoverySupport = "unsupported",
            supportsBoundInputs = true, inputSchema = "{\"type\":\"object\",\"properties\":{\"parameters\":{\"type\":\"array\",\"items\":{}}},\"additionalProperties\":false}",
            outputSchema = "{\"type\":\"object\",\"properties\":{\"value\":{},\"stringValue\":{\"type\":\"string\"},\"stringArrayValue\":{\"type\":\"array\",\"items\":{\"type\":\"string\"}},\"returnType\":{\"type\":\"string\"}},\"additionalProperties\":false}"
        };
    }
}
