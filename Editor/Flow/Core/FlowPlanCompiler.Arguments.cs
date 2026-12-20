using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    public sealed partial class FlowPlanCompiler
    {
        private sealed partial class Compilation
        {
            private sealed class ArgumentAction
            {
                internal FlowStepDescriptor Descriptor;
                internal string Arguments, Path, NodeId;
                internal XElement Bindings, ArgumentValues;
            }
            private readonly Dictionary<string, List<ArgumentAction>> _argumentActions = new(StringComparer.Ordinal);
            public readonly List<FlowDeferredArgumentCheck> DeferredChecks = new();
            public Exception ArgumentException;
            public string ValidationCaseId = "", ValidationStepId = "", ValidationPath = "$";
            public string ValidationSelectionId = "", ValidationStage = "syntax";
            private int _argumentCheckCount;
            private string _suiteField = "selection";

            private void CountArgumentCheck(string path) => Require(++_argumentCheckCount <= 10000,
                "FLOW_ARGUMENT_VALIDATION_LIMIT", path, "Argument validation exceeds 10000 bounded checks.");

            public string ArgumentFailurePath(string field)
            {
                if (string.IsNullOrEmpty(field) || field == "$") return ValidationPath;
                if (!field.StartsWith("$", StringComparison.Ordinal)) return field;
                return ValidationPath + field.Substring(1);
            }
            private FlowArgumentValidationResult CheckedArgumentResult(FlowArgumentValidationResult result, string path)
            {
                Require(result != null && result.diagnostics != null && result.deferredFields != null,
                    "FLOW_VALIDATION_CONTRACT", path, "Effective argument validator returned no result.");
                Require(result.diagnostics.All(d => d != null && !string.IsNullOrWhiteSpace(d.code)
                    && !string.IsNullOrWhiteSpace(d.message) && new[] { "error", "warning", "info" }.Contains(d.severity))
                    && result.ok == !result.diagnostics.Any(d => d.severity == "error"),
                    "FLOW_VALIDATION_CONTRACT", path, "Effective argument validation result is inconsistent.");
                if (!result.ok && ArgumentException == null) ArgumentException = result.exception;
                return result;
            }
            private void ValidateSelectionArguments(string selectionId, string caseId, XElement values, XElement row, int rowIndex)
            {
                if (!(_host is IFlowEffectiveArgumentValidationHost host)) return;
                foreach (var action in _argumentActions[caseId])
                {
                    CountArgumentCheck(action.Path);
                    var known = Object(); var unknown = new List<string>();
                    foreach (var binding in action.Bindings.Elements())
                    {
                        string name = FlowJsonSchema.Name(binding);
                        var value = Property(binding, "literal");
                        var input = Property(binding, "input");
                        if (input != null) value = Property(values, Property(input, "name").Value);
                        if (value != null)
                        {
                            foreach (var constraint in Property(binding, "constraints")?.Elements() ?? Enumerable.Empty<XElement>())
                                FlowJsonSchema.Validate(value, constraint, action.Path + ".bindings." + name);
                            FlowJsonCodec.SetProperty(known, name, new XElement(value));
                        }
                        else unknown.Add(name);
                    }
                    ExceptionNodeId = action.NodeId; ValidationStepId = action.Descriptor.stepId;
                    ValidationCaseId = caseId; ValidationPath = action.Path + ".arguments";
                    ValidationSelectionId = selectionId; ValidationStage = "argumentBusiness";
                    var result = CheckedArgumentResult(host.ValidateEffectiveArguments(action.Descriptor.Copy(),
                        new FlowArgumentValidationRequest { argumentsJson = action.Arguments, resolvedInputsJson = Json(known),
                            unresolvedInputNames = unknown.ToArray() }, () => _registry.Create(action.Descriptor.stepId), out bool supported), action.Path);
                    Require(supported, "FLOW_VALIDATION_CONTRACT", action.Path, "Argument validation capability changed during compilation.");
                    Require(!result.ok || result.deferredFields.OrderBy(name => name, StringComparer.Ordinal).SequenceEqual(
                        unknown.OrderBy(name => name, StringComparer.Ordinal), StringComparer.Ordinal),
                        "FLOW_VALIDATION_CONTRACT", action.Path, "Validator must report every unresolved binding exactly once.");
                    foreach (var diagnostic in result.diagnostics)
                        AddArgumentDiagnostic(diagnostic, action.Path, caseId, selectionId, action.NodeId,
                            action.Descriptor.stepId, action.Bindings, row, rowIndex, action.ArgumentValues);
                    if (result.deferredFields.Length > 0) DeferredChecks.Add(new FlowDeferredArgumentCheck {
                        caseId = caseId, selectionId = selectionId, nodeId = action.NodeId,
                        stepId = action.Descriptor.stepId, fields = (string[])result.deferredFields.Clone()
                    });
                }
                ExceptionNodeId = ""; ValidationStepId = ""; ValidationPath = "$";
                ValidationSelectionId = ""; ValidationStage = "definition";
            }
            private void AddArgumentDiagnostic(FlowDiagnostic diagnostic, string path, string caseId,
                string selectionId, string nodeId, string stepId, XElement bindings, XElement row, int rowIndex, XElement argumentValues)
            {
                string field = diagnostic.argumentPath ?? "";
                if (field == "$") field = "";
                else if (field.StartsWith("$.", StringComparison.Ordinal)) field = field.Substring(2);
                string origin = path + ".arguments" + (field.Length == 0 ? "" : "." + field);
                string name = field.Split(new[] { '.', '[' })[0];
                string valueOrigin = field.Length == 0 ? "" : Property(argumentValues, name) != null ? "stepArgument" : "stepDefault";
                var binding = Property(bindings, name);
                if (binding != null)
                {
                    var input = Property(binding, "input");
                    if (input != null)
                    {
                        string inputName = Property(input, "name").Value;
                        origin = Property(row, inputName) != null ? _suiteField + "[" + rowIndex + "].inputs." + inputName
                            : caseId + ".parameterDefaults." + inputName;
                        valueOrigin = Property(row, inputName) != null ? "selectionInput" : "caseDefault";
                        origin += field.Substring(name.Length);
                    }
                    else
                    { origin = path + ".bindings." + name + ".literal" + field.Substring(name.Length); valueOrigin = "bindingLiteral"; }
                }
                Diagnostics.Add(new FlowCompileDiagnostic(diagnostic.code, origin, diagnostic.message, diagnostic.severity,
                    string.IsNullOrEmpty(diagnostic.stage) ? "argumentBusiness" : diagnostic.stage,
                    caseId, selectionId, nodeId, stepId, field, valueOrigin));
            }
        }
    }
}
