using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;
using CodingRiver.UPilot.Flow.Core;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Pure native plan construction. Compilation, budgets and execution belong to the existing Flow owner.</summary>
    public static class FlowPlanBuilder
    {
        public static string Action(string nodeId, string stepId, string argumentsJson, long? timeoutMs = null, long? cleanupTimeoutMs = null, string fastcapturetarget = null)
        {
            var action = Object(("kind", "Action"), ("nodeId", nodeId), ("stepId", stepId), ("arguments", FlowJsonCodec.ParseJson(argumentsJson)));
            if (fastcapturetarget != null) action.Add("fastcapturetarget", FlowFastCaptureTarget.Normalize(fastcapturetarget));
            if (timeoutMs.HasValue) action.Add("timeoutMs", timeoutMs.Value);
            if (cleanupTimeoutMs.HasValue) action.Add("cleanupTimeoutMs", cleanupTimeoutMs.Value);
            return Json(action);
        }

        /// <summary>Source reference, expanded by official source preparation before validation/start.</summary>
        public static string StepGroup(string nodeId, string path, string argumentsJson = "{}", string bindingsJson = "{}")
            => Json(Object(("kind", "StepGroup"), ("nodeId", nodeId), ("path", path),
                ("arguments", FlowJsonCodec.ParseObject(argumentsJson)), ("bindings", FlowJsonCodec.ParseObject(bindingsJson))));

        /// <summary>Authoring shorthand only. Official source preparation emits one ordinary typed Action per field.</summary>
        public static string AssertFields(string nodeId, string from, string fieldsJson, string scope = "currentCase")
            => Json(Object(("kind", "AssertFields"), ("nodeId", nodeId), ("from", Object(("nodeId", from), ("scope", scope))),
                ("fields", FlowJsonCodec.ParseJson(fieldsJson))));

        public static string Prepare(string actionJson, bool checkOnly = false, string onMatchStartAt = null)
        {
            var node = FlowJsonCodec.ParseObject(actionJson);
            FlowJsonCodec.SetProperty(node, "prepare", Value(checkOnly ? (object)"check" : true));
            if (onMatchStartAt != null) FlowJsonCodec.SetProperty(node, "onMatchStartAt", Value(onMatchStartAt));
            return FlowJsonCodec.WriteJson(node);
        }

        public static string Sequence(string nodeId, params string[] children)
            => Json(Object(("kind", "Sequence"), ("nodeId", nodeId),
                ("children", (children ?? throw new ArgumentNullException(nameof(children))).Select(FlowJsonCodec.ParseObject).ToArray())));

        public static FlowPlanRequest SingleCase(string name, string normalJson, string finallyJson, long totalBudgetMs,
            string caseId = "case", string selectionId = "case/default", long? finallyTimeoutMs = null, long? caseTimeoutMs = null,
            string expectedResult = null, string[] expectedErrorCodes = null)
        {
            var definition = Object(("caseId", caseId), ("normal", FlowJsonCodec.ParseObject(normalJson)),
                ("finally", FlowJsonCodec.ParseObject(finallyJson)));
            if (finallyTimeoutMs.HasValue) definition.Add("finallyTimeoutMs", finallyTimeoutMs.Value);
            if (caseTimeoutMs.HasValue) definition.Add("caseTimeoutMs", caseTimeoutMs.Value);
            if (expectedResult != null) definition.Add("expectedResult", expectedResult);
            if (expectedErrorCodes != null) definition.Add("expectedErrorCodes", expectedErrorCodes);
            return new(Json(Object(("format", "upilot.flow"), ("schemaVersion", 2), ("name", name),
                ("budget", Object(("totalMs", totalBudgetMs))),
                ("caseDefinitions", new[] { definition }),
                ("selection", new[] { Object(("selectionId", selectionId), ("caseId", caseId), ("inputs", Object())) }))));
        }

        /// <summary>Serializes explicit JSON values, including strict JSON subtrees; never expands templates.</summary>
        public static string Json(object value) => FlowJsonCodec.WriteJson(Value(value));

        public static Dictionary<string, object> Object(params (string key, object value)[] fields)
            => fields.ToDictionary(field => field.key, field => field.value, StringComparer.Ordinal);

        private static XElement Value(object value)
        {
            if (value is XElement json) return new XElement(json);
            if (value == null) return new XElement("root", new XAttribute("type", "null"));
            if (value is string text) return new XElement("root", new XAttribute("type", "string"), text);
            if (value is bool boolean) return new XElement("root", new XAttribute("type", "boolean"), boolean ? "true" : "false");
            if (value is IDictionary dictionary)
            {
                var result = FlowJsonCodec.ParseObject("{}");
                foreach (DictionaryEntry entry in dictionary)
                {
                    if (!(entry.Key is string key)) throw new ArgumentException("FLOW_PLAN_JSON_STRING_KEY_REQUIRED");
                    FlowJsonCodec.SetProperty(result, key, Value(entry.Value));
                }
                return result;
            }
            if (value is IEnumerable items)
                return new XElement("root", new XAttribute("type", "array"), items.Cast<object>().Select(item => {
                    var child = Value(item); child.Name = "item"; child.Attribute("item")?.Remove(); return child;
                }));
            if (value is byte || value is sbyte || value is short || value is ushort || value is int || value is uint
                || value is long || value is ulong || value is float || value is double || value is decimal)
                return FlowJsonCodec.ParseJson(Convert.ToString(value, CultureInfo.InvariantCulture));
            throw new ArgumentException("FLOW_PLAN_JSON_VALUE_UNSUPPORTED: " + value.GetType().FullName);
        }
    }
}
