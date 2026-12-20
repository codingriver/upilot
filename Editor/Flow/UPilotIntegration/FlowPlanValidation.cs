using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    public static class FlowPlanValidation
    {
        // Wire provenance never enters the executable plan or its hash.
        internal sealed class TimingInput
        {
            internal bool cleanupSpecified;
            internal bool fieldTypesValid = true;
        }

        /// <summary>Checks JSON token types before JsonUtility can coerce them.</summary>
        public static FlowStepValidation Parse(string json, out FlowStepPlan plan) =>
            Parse(json, out plan, out _);

        internal static FlowStepValidation Parse(string json, out FlowStepPlan plan,
            out Dictionary<int, TimingInput> timingInputs)
        {
            plan = null;
            timingInputs = new Dictionary<int, TimingInput>();
            var result = new FlowStepValidation { budgetPreview = new FlowStepBudgetPreview { complete = false } };
            try
            {
                var root = FlowStepJsonCodec.ParseJson(json);
                if ((string)root.Attribute("type") != "object" || (string)root.Element("steps")?.Attribute("type") != "array")
                    return ParseFailure("Plan must contain a steps array.");
                if (root.Element("version") != null
                    && ((string)root.Element("version").Attribute("type") != "number" || root.Element("version").Value != "1"))
                    FlowCatalogApi.Add(result.diagnostics, "STEP_PLAN_VERSION_INVALID", "Expected numeric version 1.");
                if (root.Element("logPolicy") != null && (string)root.Element("logPolicy").Attribute("type") != "array")
                {
                    FlowCatalogApi.Add(result.diagnostics, "STEP_FIELD_TYPE_INVALID", "logPolicy must be an array.");
                    root.Element("logPolicy").Remove();
                }
                int index = 0;
                foreach (var element in root.Element("steps").Elements())
                {
                    var timing = new TimingInput { cleanupSpecified = element.Element("cleanupTimeoutSeconds") != null };
                    timingInputs.Add(index, timing);
                    if ((string)element.Attribute("type") != "object")
                    {
                        timing.fieldTypesValid = false;
                        FlowCatalogApi.Add(result.diagnostics, "STEP_ITEM_INVALID", "Expected a step object.", "", index);
                        element.RemoveNodes();
                        element.SetAttributeValue("type", "object");
                    }
                    foreach (var name in new[] { "instanceId", "stepId", "arguments", "phase" })
                        if (element.Element(name) != null && (string)element.Element(name).Attribute("type") != "string")
                        {
                            FlowCatalogApi.Add(result.diagnostics, "STEP_FIELD_TYPE_INVALID", name + " must be a string.", "", index);
                            element.Element(name).Remove();
                        }
                    foreach (var name in new[] { "timeoutSeconds", "pollIntervalSeconds", "cleanupTimeoutSeconds" })
                        if (element.Element(name) != null && (string)element.Element(name).Attribute("type") != "number")
                        {
                            timing.fieldTypesValid = false;
                            FlowCatalogApi.Add(result.diagnostics, "STEP_FIELD_TYPE_INVALID", name + " must be a number.", "", index);
                            element.Element(name).Remove();
                        }
                    if (element.Element("allowSkipped") != null && (string)element.Element("allowSkipped").Attribute("type") != "boolean")
                    {
                        FlowCatalogApi.Add(result.diagnostics, "STEP_FIELD_TYPE_INVALID", "allowSkipped must be boolean.", "", index);
                        element.Element("allowSkipped").Remove();
                    }
                    var gizmos = element.Element("gizmos");
                    if (gizmos != null && ((string)gizmos.Attribute("type") != "object"
                        || gizmos.Elements().Any(e => (e.Name.LocalName != "scene" && e.Name.LocalName != "game")
                            || (string)e.Attribute("type") != "boolean")))
                    {
                        FlowCatalogApi.Add(result.diagnostics, "STEP_GIZMOS_INVALID",
                            "gizmos must be an object containing only boolean scene/game fields.", "", index);
                        gizmos.Remove();
                    }
                    index++;
                }
                result.ok = result.diagnostics.Count == 0;
                // The sanitized copy is only for aggregating later diagnostics, never for starting an invalid plan.
                plan = JsonUtility.FromJson<FlowStepPlan>(FlowStepJsonCodec.WriteJson(root));
            }
            catch (Exception ex) { return ParseFailure(ex.Message); }
            return result;
        }

        private static FlowStepValidation ParseFailure(string message)
        {
            var result = FlowStepValidation.Invalid("STEP_PLAN_INVALID", message);
            result.budgetPreview = new FlowStepBudgetPreview { complete = false };
            return result;
        }

        public static FlowStepValidation Validate(FlowStepPlan plan, FlowStepDiscovery registry) =>
            Validate(plan, registry, null);

        internal static FlowStepValidation Validate(FlowStepPlan plan, FlowStepDiscovery registry,
            IReadOnlyDictionary<int, TimingInput> timingInputs)
        {
            // Preserve the original JsonUtility normalization and original-null provenance at this legacy boundary.
            bool validShape = plan != null && plan.version == 1 && plan.steps != null && plan.steps.Length > 0;
            var snapshot = validShape ? FlowJson.Copy(plan) : plan;
            var request = new CodingRiver.UPilot.Flow.FlowStepValidationRequest
            {
                plan = FlowJson.Copy(snapshot),
                originalArgumentsWereNull = validShape ? plan.steps.Select(item => item?.arguments == null).ToArray() : null,
                timingInputs = timingInputs?.ToDictionary(pair => pair.Key, pair => new CodingRiver.UPilot.Flow.FlowTimingInput
                { cleanupSpecified = pair.Value.cleanupSpecified, fieldTypesValid = pair.Value.fieldTypesValid }),
            };
            return FlowJson.Copy(registry.CoreRegistry.ValidatePlan(request, new FlowUnityPlanValidationHost(snapshot)));
        }
    }
}
