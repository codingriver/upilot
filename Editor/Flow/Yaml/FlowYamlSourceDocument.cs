using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace CodingRiver.UPilot.Flow.Yaml
{
    internal sealed class FlowYamlImportFailure : Exception
    {
        internal string Code { get; }
        internal string Path { get; }
        internal int Line { get; }
        internal int Column { get; }
        internal FlowYamlImportFailure(string code, string path, string message, int line = 0, int column = 0, Exception inner = null) : base(message, inner)
        { Code = code; Path = path; Line = line; Column = column; }
    }

    /// <summary>Strict source shape and diagnostic coordinates only. No provider or execution API.</summary>
    internal sealed class FlowYamlSourceDocument
    {
        private readonly Dictionary<string, YamlNode> _nodes = new(StringComparer.Ordinal);
        internal FlowYamlSourceDocument(string text)
        {
            var stream = new YamlStream();
            using var reader = new StringReader(text);
            stream.Load(new BoundedParser(new Parser(reader)));
            if (stream.Documents.Count != 1)
            {
                var mark = stream.Documents.Count > 1 ? stream.Documents[1].RootNode.Start : Mark.Empty;
                throw new FlowYamlImportFailure("FLOW_YAML_DOCUMENT_COUNT", "$", "Exactly one YAML document is required.",
                    stream.Documents.Count > 1 ? checked((int)mark.Line) : 1, stream.Documents.Count > 1 ? checked((int)mark.Column) : 1);
            }
            Index(stream.Documents[0].RootNode, "$", 0);
            Object("$", "schemaVersion", "name", "subtitle", "description", "tags", "fixture", "data", "steps", "caseTimeoutMs", "finallyTimeoutMs", "expectedResult", "expectedErrorCodes");
            ScalarOptional("expectedResult");
            if (Present("expectedErrorCodes")) Sequence("expectedErrorCodes", (path, _) => Scalar(path));
            ScalarOptional("caseTimeoutMs"); ScalarOptional("finallyTimeoutMs");
            ScalarOptional("schemaVersion"); ScalarOptional("name"); ScalarOptional("subtitle"); ScalarOptional("description");
            if (Present("tags")) Sequence("tags", (path, _) => Scalar(path));
            if (Present("fixture"))
            {
                Object("fixture", "setup", "teardown", "host_window");
                if (Present("fixture.setup")) Steps("fixture.setup");
                if (Present("fixture.teardown")) Steps("fixture.teardown");
                if (Present("fixture.host_window"))
                {
                    Object("fixture.host_window", "type", "reopen_if_open");
                    ScalarOptional("fixture.host_window.type"); ScalarOptional("fixture.host_window.reopen_if_open");
                }
            }
            if (Present("data"))
            {
                Object("data", "rows", "from_csv", "from_json");
                ScalarOptional("data.from_csv"); ScalarOptional("data.from_json");
                if (Present("data.rows")) Sequence("data.rows", (path, node) => {
                    Require(node is YamlMappingNode, "FLOW_YAML_FIELD_SHAPE", path, "Data rows must be maps.");
                    foreach (var child in ((YamlMappingNode)node).Children) Scalar(Join(path, ((YamlScalarNode)child.Key).Value));
                });
            }
            Steps("steps");
        }
        internal bool Has(string path) => _nodes.ContainsKey(path);
        private bool Present(string path) => _nodes.TryGetValue(path, out var value) && !(value is YamlScalarNode scalar
            && scalar.Style == ScalarStyle.Plain && (string.IsNullOrEmpty(scalar.Value) || scalar.Value == "~" || string.Equals(scalar.Value, "null", StringComparison.OrdinalIgnoreCase)));
        internal FlowYamlSourceLocation Locate(string path)
        {
            if (!_nodes.ContainsKey(path)) path = _nodes.Keys.Where(key => path.StartsWith(key + ".", StringComparison.Ordinal)
                || path.StartsWith(key + "[", StringComparison.Ordinal)).OrderByDescending(key => key.Length).FirstOrDefault() ?? "$";
            var node = _nodes[path];
            return new FlowYamlSourceLocation(path, checked((int)node.Start.Line), checked((int)node.Start.Column));
        }
        internal void Fail(string code, string path, string message)
        {
            var location = Locate(path);
            throw new FlowYamlImportFailure(code, path, message, location.Line, location.Column);
        }
        private void Require(bool value, string code, string path, string message) { if (!value) Fail(code, path, message); }
        private static string Join(string parent, string key)
        {
            bool simple = key.All(character => char.IsLetterOrDigit(character) || character == '_' || character == '-');
            if (simple) return parent == "$" ? key : parent + "." + key;
            string escaped = key.Replace("\\", "\\\\").Replace("'", "\\'");
            return parent + "['" + escaped + "']";
        }
        private void Index(YamlNode node, string path, int depth)
        {
            if (depth > 64 || _nodes.Count >= 10000) throw new FlowYamlImportFailure("FLOW_YAML_STRUCTURE_LIMIT", path, "YAML exceeds structural bounds.", checked((int)node.Start.Line), checked((int)node.Start.Column));
            _nodes.Add(path, node);
            if (node is YamlMappingNode map)
            {
                var keys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var pair in map.Children)
                {
                    if (!(pair.Key is YamlScalarNode key) || string.IsNullOrEmpty(key.Value))
                        throw new FlowYamlImportFailure("FLOW_YAML_MAP_KEY", path, "Mapping keys must be nonempty scalar strings.", checked((int)pair.Key.Start.Line), checked((int)pair.Key.Start.Column));
                    if (!keys.Add(key.Value)) throw new FlowYamlImportFailure("FLOW_YAML_DUPLICATE_KEY", path, "Duplicate YAML mapping key.", checked((int)key.Start.Line), checked((int)key.Start.Column));
                    Index(pair.Value, Join(path, key.Value), depth + 1);
                }
            }
            else if (node is YamlSequenceNode sequence)
                for (int i = 0; i < sequence.Children.Count; i++) Index(sequence.Children[i], path + "[" + i + "]", depth + 1);
        }
        private void Object(string path, params string[] allowed)
        {
            Require(_nodes.TryGetValue(path, out var node) && node is YamlMappingNode, "FLOW_YAML_FIELD_SHAPE", path, "Expected a YAML map.");
            foreach (var pair in ((YamlMappingNode)node).Children)
            {
                string key = ((YamlScalarNode)pair.Key).Value;
                Require(allowed.Contains(key, StringComparer.Ordinal), "FLOW_YAML_UNKNOWN_FIELD", Join(path, key), "Unsupported field cannot be silently discarded.");
            }
        }
        private void Sequence(string path, Action<string, YamlNode> visit)
        {
            Require(_nodes.TryGetValue(path, out var node) && node is YamlSequenceNode, "FLOW_YAML_FIELD_SHAPE", path, "Expected a YAML sequence.");
            var sequence = (YamlSequenceNode)node;
            for (int i = 0; i < sequence.Children.Count; i++) visit(path + "[" + i + "]", sequence.Children[i]);
        }
        private void Scalar(string path) => Require(_nodes.TryGetValue(path, out var node) && node is YamlScalarNode,
            "FLOW_YAML_COMPLEX_VALUE_UNSUPPORTED", path, "A scalar is required; maps/sequences cannot be converted to string values.");
        private void ScalarOptional(string path) { if (Present(path)) Scalar(path); }
        private void Steps(string path)
        {
            Sequence(path, (stepPath, node) => {
                Require(node is YamlMappingNode, "FLOW_YAML_FIELD_SHAPE", stepPath, "A step must be a map.");
                foreach (var pair in ((YamlMappingNode)node).Children)
                {
                    string key = ((YamlScalarNode)pair.Key).Value, propertyPath = Join(stepPath, key);
                    if (key == "if") { if (Present(propertyPath)) Condition(propertyPath); }
                    else if (key == "repeat_while" && Present(propertyPath))
                    {
                        Object(propertyPath, "condition", "steps", "max_iterations");
                        Condition(propertyPath + ".condition"); Steps(propertyPath + ".steps"); ScalarOptional(propertyPath + ".max_iterations");
                    }
                    else Scalar(propertyPath); // Legacy custom action parameters remain scalar and are retained.
                }
            });
        }
        private void Condition(string path)
        {
            Object(path, "exists", "not_exists");
            bool exists = Has(path + ".exists"), missing = Has(path + ".not_exists");
            Require(exists != missing, "FLOW_YAML_CONDITION_EXACTLY_ONE", path, "A condition requires exactly one of exists/not_exists.");
            string child = path + (exists ? ".exists" : ".not_exists"); Scalar(child);
            Require(!string.IsNullOrWhiteSpace(((YamlScalarNode)_nodes[child]).Value), "FLOW_YAML_CONDITION_EXACTLY_ONE", child, "Condition selector cannot be empty.");
        }

        private sealed class BoundedParser : IParser
        {
            private readonly IParser _parser;
            private int _depth, _nodes;
            internal BoundedParser(IParser parser) => _parser = parser;
            public ParsingEvent Current => _parser.Current;
            public bool MoveNext()
            {
                if (!_parser.MoveNext()) return false;
                var current = Current;
                if (current is AnchorAlias || current is NodeEvent anchored && !anchored.Anchor.IsEmpty)
                    throw new FlowYamlImportFailure("FLOW_YAML_ANCHOR_UNSUPPORTED", "$", "Anchors/aliases require a source-provenance contract and are not imported implicitly.", checked((int)current.Start.Line), checked((int)current.Start.Column));
                if (current is NodeEvent tagged && !tagged.Tag.IsEmpty)
                    throw new FlowYamlImportFailure("FLOW_YAML_TAG_UNSUPPORTED", "$", "Explicit YAML tags are unsupported by this import contract.", checked((int)current.Start.Line), checked((int)current.Start.Column));
                if (current is MappingStart || current is SequenceStart) _depth++;
                if (current is MappingEnd || current is SequenceEnd) _depth--;
                if (current is NodeEvent) _nodes++;
                if (_depth > 64 || _nodes > 20000)
                    throw new FlowYamlImportFailure("FLOW_YAML_STRUCTURE_LIMIT", "$", "YAML exceeds parser resource bounds.", checked((int)current.Start.Line), checked((int)current.Start.Column));
                return true;
            }
        }
    }
}
