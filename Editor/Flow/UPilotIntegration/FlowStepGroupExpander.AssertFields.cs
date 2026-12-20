using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowStepGroupExpander
    {
        private int _generatedAssertions;
        private XElement LowerAssertFields(XElement node)
        {
            string id = Text(node, "nodeId");
            void Invalid(string path, string message) => throw new FlowArgumentValidationException(
                "FLOW_ASSERT_FIELDS_INVALID", (id.Length == 0 ? "AssertFields" : id) + path, message);
            void Keys(XElement value, string at, params string[] allowed)
            {
                if ((string)value?.Attribute("type") != "object") Invalid(at, "Expected an object.");
                foreach (var key in value.Elements()) if (!allowed.Contains(Name(key))) Invalid(at + "." + Name(key), "Unknown AssertFields property.");
            }
            string Nonempty(XElement value, string at)
            {
                if ((string)value?.Attribute("type") != "string" || string.IsNullOrWhiteSpace(value.Value)) Invalid(at, "Expected a nonempty string.");
                return value.Value;
            }
            Keys(node, "", "kind", "nodeId", "from", "fields", "timeoutMs", "cleanupTimeoutMs", "pollIntervalMs");
            Nonempty(P(node, "nodeId"), ".nodeId");
            var from = P(node, "from"); string producer, scope = "currentCase";
            if ((string)from?.Attribute("type") == "string") producer = Nonempty(from, ".from");
            else
            {
                Keys(from, ".from", "nodeId", "scope"); producer = Nonempty(P(from, "nodeId"), ".from.nodeId");
                if (P(from, "scope") is XElement s) scope = Nonempty(s, ".from.scope");
            }
            var fields = P(node, "fields");
            if ((string)fields?.Attribute("type") != "array" || !fields.HasElements) Invalid(".fields", "Expected a nonempty ordered array.");
            var children = new XElement("root", new XAttribute("type", "array"));
            var ids = new HashSet<string>(StringComparer.Ordinal) { id }; int index = 0;
            foreach (var field in fields.Elements())
            {
                _token.ThrowIfCancellationRequested();
                string at = ".fields[" + index++ + "]";
                if (index > 256 || ++_generatedAssertions > 10000) Invalid(at, "Assertion expansion limit exceeded.");
                Keys(field, at, "nodeId", "path", "type", "expected", "op", "message", "tolerance");
                string pointer = Nonempty(P(field, "path"), at + ".path"), type = Nonempty(P(field, "type"), at + ".type");
                if (!pointer.StartsWith("/", StringComparison.Ordinal)) Invalid(at + ".path", "Expected a JSON pointer to a producer property.");
                if (!(type == "boolean" || type == "integer" || type == "number" || type == "string" || type == "null")) Invalid(at + ".type", "Unknown assertion type.");
                string child = P(field, "nodeId") is XElement explicitId ? Nonempty(explicitId, at + ".nodeId") : id + pointer;
                if (!ids.Add(child)) Invalid(at + ".nodeId", "Duplicate assertion ID: " + child + ". For a repeated path supply a distinct nodeId.");
                var expected = P(field, "expected");
                if (expected == null) Invalid(at + ".expected", "Expected a scalar literal (including null) or an explicit binding.");
                if ((string)expected.Attribute("type") == "array") Invalid(at + ".expected", "Scalar assertion cannot compare arrays.");
                var operand = (string)expected.Attribute("type") == "object" ? expected : Literal(expected);
                var args = Obj(("op", P(field, "op") ?? Str("eq")));
                foreach (string key in new[] { "message", "tolerance" }) if (P(field, key) is XElement v) Put(args, key, v);
                var output = Obj(("nodeId", Str(producer)), ("scope", Str(scope)), ("path", Str(pointer)));
                var action = Obj(("kind", Str("Action")), ("nodeId", Str(child)), ("stepId", Str("upilot.assert_output." + type)),
                    ("arguments", args), ("bindings", Obj(("actual", Obj(("output", output))), ("expected", operand))));
                foreach (string key in new[] { "timeoutMs", "cleanupTimeoutMs", "pollIntervalMs" }) if (P(node, key) is XElement v) Put(action, key, v);
                action.Name = "item"; children.Add(action);
            }
            return Obj(("kind", Str("Sequence")), ("nodeId", Str(id)), ("children", children));
        }
    }
}
