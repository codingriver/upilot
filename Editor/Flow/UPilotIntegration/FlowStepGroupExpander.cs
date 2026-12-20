using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Xml.Linq;
using CodingRiver.UPilot.Flow.Yaml;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Expands project-local templates once during source preparation. Never executes Steps.</summary>
    public sealed partial class FlowStepGroupExpander
    {
        private readonly string _project;
        private readonly CancellationToken _token;
        private readonly Func<string, string> _resolvePackageGroup;
        private readonly IFlowStepRegistry _registry;
        private readonly Dictionary<string, HashSet<string>> _exportProducers = new(StringComparer.Ordinal);
        private readonly Dictionary<string, XElement> _definitions = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _chain = new();
        private readonly Dictionary<string, XElement> _exports = new(StringComparer.Ordinal);
        private XElement _plan, _sourceMap, _case;
        private int _nodes;
        private long _bytes;

        public FlowStepGroupExpander(string projectRoot, CancellationToken token = default, IFlowStepRegistry registry = null)
            : this(projectRoot, token, registry, null) { }
        internal FlowStepGroupExpander(string projectRoot, CancellationToken token, IFlowStepRegistry registry, Func<string, string> resolvePackageGroup)
        { _project = Path.GetFullPath(projectRoot); _token = token; _registry = registry; _resolvePackageGroup = resolvePackageGroup; }

        public string Expand(string json)
        {
            _token.ThrowIfCancellationRequested();
            _plan = FlowStepJsonCodec.ParseObject(json);
            if (!P(_plan, "caseDefinitions")?.DescendantsAndSelf().Any(item => Name(item) == "kind" && (item.Value == "StepGroup" || item.Value == "AssertFields")) ?? true) return json;
            _sourceMap = P(_plan, "sourceMap") ?? Obj();
            foreach (var definition in P(_plan, "caseDefinitions")?.Elements() ?? Enumerable.Empty<XElement>())
            {
                _case = definition;
                foreach (string phase in new[] { "normal", "finally" })
                {
                    var node = P(definition, phase);
                    if (node != null) Put(definition, phase, ExpandNode(node, 0));
                }
            }
            foreach (var definition in P(_plan, "caseDefinitions")?.Elements() ?? Enumerable.Empty<XElement>())
                foreach (string phase in new[] { "normal", "finally" })
                    RewriteNodeOperands(P(definition, phase), ResolveExport);
            ValidateExports();
            AddSourceLocations();
            if (_sourceMap.HasElements) Put(_plan, "sourceMap", _sourceMap);
            string expanded = FlowStepJsonCodec.WriteJson(_plan);
            if (Encoding.UTF8.GetByteCount(expanded) > 8 * 1024 * 1024) Fail("LIMIT", "$", "Expanded plan exceeds 8 MiB.");
            return expanded;
        }

        private XElement ExpandNode(XElement node, int depth)
        {
            _token.ThrowIfCancellationRequested();
            if (depth > 64 || ++_nodes > 10000) Fail("LIMIT", "$", "Expanded depth/node limit exceeded.");
            string kind = Text(node, "kind");
            if (kind == "StepGroup") return ExpandGroup(node, depth);
            var result = kind == "AssertFields" ? LowerAssertFields(node) : new XElement(node);
            foreach (var child in ChildNodes(result).ToArray()) child.ReplaceWith(Rename(ExpandNode(child, depth + 1), child));
            return result;
        }

        private XElement ExpandGroup(XElement call, int depth)
        {
            Fields(call, "kind", "nodeId", "path", "arguments", "bindings");
            string id = Text(call, "nodeId"), path = NormalizePath(Text(call, "path"));
            foreach (string field in new[] { "arguments", "bindings" })
                if (P(call, field) is XElement supplied) FlowStepJsonCodec.RequireType(supplied, "object");
            if (string.IsNullOrWhiteSpace(id)) Fail("ID_REQUIRED", path, "StepGroup requires a nodeId.");
            if (_chain.Contains(path, StringComparer.OrdinalIgnoreCase))
                Fail("CYCLE", path, string.Join(" -> ", _chain.Concat(new[] { path })));
            _chain.Add(path);
            try
            {
                var definition = ReadDefinition(path);
                var schema = P(definition, "parametersSchema") ?? FlowStepJsonCodec.ParseObject("{\"type\":\"object\",\"additionalProperties\":false}");
                var properties = P(schema, "properties") ?? Obj();
                var values = new Dictionary<string, XElement>(StringComparer.Ordinal);
                foreach (var field in properties.Elements())
                    if (P(field, "default") is XElement fallback) values[Name(field)] = Literal(fallback);
                foreach (var field in (P(definition, "parameterDefaults") ?? Obj()).Elements()) values[Name(field)] = Literal(field);
                foreach (var field in (P(call, "arguments") ?? Obj()).Elements()) values[Name(field)] = Literal(field);
                foreach (var field in (P(call, "bindings") ?? Obj()).Elements()) values[Name(field)] = new XElement(field);
                foreach (string key in values.Keys)
                    if (P(properties, key) == null) Fail("PARAMETER_UNKNOWN", path, "Undeclared parameter: " + key);
                foreach (var required in P(schema, "required")?.Elements() ?? Enumerable.Empty<XElement>())
                    if (!values.ContainsKey(required.Value)) Fail("PARAMETER_REQUIRED", path, "Missing parameter: " + required.Value);
                ValidateParameters(schema, values, path);
                var usedParameters = new HashSet<string>(StringComparer.Ordinal);
                var children = new XElement(DefinitionSteps(definition, path));
                // Materialize local assertion IDs and operands before the existing prefix/parameter pass.
                foreach (var item in Nodes(children.Elements()).Where(n => Text(n, "kind") == "AssertFields").ToArray())
                    item.ReplaceWith(Rename(LowerAssertFields(item), item));
                var localIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (var node in Nodes(children.Elements()))
                {
                    string local = Text(node, "nodeId");
                    if (string.IsNullOrWhiteSpace(local) || !localIds.Add(local)) Fail("NODE_DUPLICATE", path, "Duplicate or empty local nodeId: " + local);
                }
                string Prefix(string local)
                {
                    if (!localIds.Contains(local)) Fail("REFERENCE_UNKNOWN", path, "Unknown local nodeId: " + local);
                    return id + "/" + local;
                }
                XElement Bind(XElement operand)
                {
                    if (P(operand, "input") is XElement input)
                    {
                        string key = Text(input, "name");
                        if (!values.TryGetValue(key, out var bound)) Fail("PARAMETER_UNBOUND", path, "Unbound group parameter: " + key);
                        usedParameters.Add(key);
                        var constrained = new XElement(bound);
                        var constraints = new XElement(P(bound, "constraints") ?? new XElement("root", new XAttribute("type", "array")));
                        constraints.Add(Rename(P(properties, key), new XElement("item")));
                        Put(constrained, "constraints", constraints);
                        return constrained;
                    }
                    var copy = new XElement(operand);
                    if (P(copy, "output") is XElement output) Put(output, "nodeId", Str(Prefix(Text(output, "nodeId"))));
                    return copy;
                }
                foreach (var node in Nodes(children.Elements()))
                {
                    string local = Text(node, "nodeId");
                    Put(node, "nodeId", Str(Prefix(local)));
                    var target = P(node, "onMatchStartAt");
                    if (target != null && target.Value != "$end") target.Value = Prefix(target.Value);
                    RewriteDirectOperands(node, Bind);
                    Put(_sourceMap, id + "/" + local, Obj(("sourcePath", Str(path))));
                }
                foreach (var alias in (P(definition, "outputs") ?? Obj()).Elements())
                {
                    var output = P(alias, "output") ?? alias;
                    var rewritten = Bind(Obj(("output", new XElement(output))));
                    _exports.Add(id + "/" + Name(alias), rewritten);
                }
                var expanded = children.Elements().Select(child => ExpandNode(child, depth + 1)).ToArray();
                foreach (var parameter in values.Where(pair => P(pair.Value, "output") != null))
                    if (!usedParameters.Contains(parameter.Key)) Fail("PARAMETER_UNUSED", path, "Output-bound parameter is unused: " + parameter.Key);
                _exportProducers[id] = new HashSet<string>(GuaranteedActions(expanded).Select(node => Text(node, "nodeId")), StringComparer.Ordinal);
                Put(_sourceMap, id, Obj(("sourcePath", Str(path))));
                return Obj(("kind", Str("Sequence")), ("nodeId", Str(id)),
                    ("children", new XElement("root", new XAttribute("type", "array"), expanded.Select(child => Rename(child, new XElement("item"))))));
            }
            catch (FlowArgumentValidationException) { throw; }
            catch (Exception error) when (error is IOException || error is FormatException || error is ArgumentException)
            { throw new FlowArgumentValidationException("FLOW_STEPGROUP_INVALID", path, string.Join(" -> ", _chain) + ": " + error.Message); }
            finally { _chain.RemoveAt(_chain.Count - 1); }
        }

        private void ValidateParameters(XElement schema, Dictionary<string, XElement> values, string path)
        {
            var rows = FlowSuiteSource.Read(_plan, out _)?.Elements().Where(row => Text(row, "caseId") == Text(_case, "caseId")).ToArray()
                ?? Array.Empty<XElement>();
            foreach (var row in rows.Length == 0 ? new[] { Obj() } : rows)
            {
                var inputs = new XElement(P(_case, "parameterDefaults") ?? Obj());
                foreach (var input in (P(row, "inputs") ?? Obj()).Elements()) Put(inputs, Name(input), input);
                var known = Obj();
                var deferred = new HashSet<string>(StringComparer.Ordinal);
                foreach (var pair in values)
                {
                    var operand = pair.Value;
                    if (operand.Elements().Count(item => Name(item) != "constraints") != 1) Fail("BINDING_INVALID", path, "Exactly one input/literal/output is required.");
                    XElement value = P(operand, "literal");
                    if (P(operand, "input") is XElement input)
                        value = P(inputs, Text(input, "name")) ?? throw new FlowArgumentValidationException(
                            "FLOW_STEPGROUP_INPUT_UNBOUND", path, "Case input is absent: " + Text(input, "name"));
                    if (value != null) Put(known, pair.Key, value);
                    else if (P(operand, "output") != null) deferred.Add(pair.Key);
                    else Fail("BINDING_INVALID", path, "Unknown binding kind.");
                }
                var partial = new XElement(schema);
                var required = P(partial, "required");
                foreach (var item in required?.Elements().Where(item => deferred.Contains(item.Value)).ToArray() ?? Array.Empty<XElement>()) item.Remove();
                FlowSchemaApi.Validate(known, partial, path + ".arguments");
            }
        }

        private XElement ResolveExport(XElement operand)
        {
            var copy = new XElement(operand);
            for (int count = 0; P(copy, "output") is XElement output; count++)
            {
                if (count > 64) Fail("OUTPUT_CYCLE", "$", "Output alias cycle.");
                string pointer = Text(output, "path");
                if (!pointer.StartsWith("/", StringComparison.Ordinal)) break;
                int end = pointer.IndexOf('/', 1);
                string alias = (end < 0 ? pointer.Substring(1) : pointer.Substring(1, end - 1)).Replace("~1", "/").Replace("~0", "~");
                if (!_exports.TryGetValue(Text(output, "nodeId") + "/" + alias, out var target)) break;
                string scope = Text(output, "scope");
                var constraints = P(copy, "constraints");
                copy = new XElement(target);
                if (constraints != null) Put(copy, "constraints", constraints);
                var resolved = P(copy, "output");
                Put(resolved, "scope", Str(scope));
                if (end >= 0) Put(resolved, "path", Str(Text(resolved, "path") + pointer.Substring(end)));
            }
            return copy;
        }

        private string NormalizePath(string path)
        {
            if (Path.IsPathRooted(path) || path.Contains(":") || path.IndexOfAny(new[] { '*', '?' }) >= 0
                || !(path.EndsWith(".stepgroup.json", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".stepgroup.yaml", StringComparison.OrdinalIgnoreCase)))
                Fail("PATH_INVALID", path, "Use a project-relative .stepgroup.json/.yaml path.");
            if (_resolvePackageGroup != null && path.Replace('\\', '/').StartsWith("Packages/", StringComparison.Ordinal))
                return PackageGroupPath(path, physical: false); // Reject traversal before resolving a registered logical root.
            string absolute = Path.GetFullPath(Path.Combine(_project, path));
            if (!absolute.StartsWith(_project.TrimEnd('\\', '/') + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                Fail("PATH_INVALID", path, "Reference escapes the project root.");
            string logical = absolute.Substring(_project.TrimEnd('\\', '/').Length + 1).Replace('\\', '/');
            if (_resolvePackageGroup != null && logical.StartsWith("Packages/", StringComparison.Ordinal))
                Fail("PATH_INVALID", path, "Use the explicit registered Packages/<name> path without traversal.");
            return logical;
        }

        private string PackageGroupPath(string path, bool physical)
        {
            try { return physical ? _resolvePackageGroup(path) : FlowSourcePaths.Normalize(_project, path); }
            catch (Exception error) when (error is ArgumentException || error is IOException)
            { throw new FlowArgumentValidationException("FLOW_STEPGROUP_PATH_INVALID", path, "Invalid registered package StepGroup path: " + path, error); }
        }

        internal (string Path, XElement Steps) ReadPreviewSteps(string requested)
        {
            _token.ThrowIfCancellationRequested();
            string path = NormalizePath(requested);
            return (path, DefinitionSteps(ReadDefinition(path), path));
        }

        private static XElement DefinitionSteps(XElement definition, string path)
        {
            var steps = P(definition, "steps");
            if ((string)steps?.Attribute("type") != "array") Fail("STEPS_REQUIRED", path, "steps must be an array.");
            return steps;
        }

        private XElement ReadDefinition(string path)
        {
            if (_definitions.TryGetValue(path, out var cached)) return cached;
            string absolute = _resolvePackageGroup != null && path.StartsWith("Packages/", StringComparison.Ordinal)
                ? PackageGroupPath(path, physical: true) : Path.GetFullPath(Path.Combine(_project, path));
            for (string current = absolute; current != null; current = Path.GetDirectoryName(current))
                if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    Fail("PATH_INVALID", path, "Linked group paths are not supported.");
            using var stream = new FileStream(absolute, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var buffer = new MemoryStream();
            var chunk = new byte[8192]; int size;
            while ((size = stream.Read(chunk, 0, chunk.Length)) != 0)
            {
                _token.ThrowIfCancellationRequested(); _bytes += size;
                if (buffer.Length + size > 4 * 1024 * 1024 || _bytes > 8 * 1024 * 1024) Fail("LIMIT", path, "Group source byte limit exceeded.");
                buffer.Write(chunk, 0, size);
            }
            var root = FlowStepJsonCodec.ParseObject(FlowPlanSourceReader.ReadPreviewJson(buffer.ToArray(), path));
            Fields(root, "schema", "schemaVersion", "parametersSchema", "parameterDefaults", "steps", "outputs");
            if (Text(root, "schema") != "upilot.flow.stepgroup" || P(root, "schemaVersion")?.Value != "1")
                Fail("SCHEMA", path, "Expected upilot.flow.stepgroup schemaVersion 1.");
            foreach (string field in new[] { "parametersSchema", "parameterDefaults", "outputs" })
                if (P(root, field) is XElement value) FlowStepJsonCodec.RequireType(value, "object");
            if (P(root, "parametersSchema") is XElement parameterSchema)
            {
                FlowSchemaApi.Parse(FlowStepJsonCodec.WriteJson(parameterSchema));
                if (Text(parameterSchema, "type") != "object") Fail("PARAMETERS_SCHEMA", path, "Group parameters must be an object.");
            }
            _definitions.Add(path, root);
            return root;
        }

        private static IEnumerable<XElement> GuaranteedActions(IEnumerable<XElement> roots)
        {
            foreach (var node in roots)
            {
                if (Text(node, "kind") == "Action" && (P(node, "prepare") == null || Text(node, "prepare") == "false")
                    && Text(node, "allowSkipped") != "true") yield return node;
                if (Text(node, "kind") == "Sequence")
                    foreach (var action in GuaranteedActions(ChildNodes(node))) yield return action;
            }
        }

        private void ValidateExports()
        {
            var nodes = (P(_plan, "caseDefinitions")?.Elements() ?? Enumerable.Empty<XElement>())
                .SelectMany(definition => Nodes(new[] { P(definition, "normal"), P(definition, "finally") }.Where(node => node != null)))
                .GroupBy(node => Text(node, "nodeId")).ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
            foreach (var pair in _exports)
            {
                string groupId = _exportProducers.Keys.Where(id => pair.Key.StartsWith(id + "/", StringComparison.Ordinal))
                    .OrderByDescending(id => id.Length).First();
                var output = P(ResolveExport(pair.Value), "output");
                string producer = Text(output, "nodeId");
                if (Text(output, "scope") != "currentCase" || !_exportProducers[groupId].Contains(producer))
                    Fail("OUTPUT_NOT_GUARANTEED", pair.Key, "Export must identify a mandatory producer inside the group.");
                FlowStepDescriptor descriptor = null;
                if (_registry == null || !nodes.TryGetValue(producer, out var action)
                    || !_registry.TryGet(Text(action, "stepId"), out descriptor) || descriptor.metadata == null)
                    Fail("OUTPUT_SCHEMA", pair.Key, "Export requires a registered output schema.");
                var schema = FlowSchemaApi.Parse(descriptor.metadata.outputSchema);
                string pointer = Text(output, "path");
                if (!pointer.StartsWith("/", StringComparison.Ordinal)) Fail("OUTPUT_PATH", pair.Key, "Export path must be a property JSON pointer.");
                foreach (string encoded in pointer.Substring(1).Split('/'))
                {
                    if (encoded.Replace("~0", "").Replace("~1", "").Contains("~")) Fail("OUTPUT_PATH", pair.Key, "Invalid pointer escape.");
                    schema = P(P(schema, "properties"), encoded.Replace("~1", "/").Replace("~0", "~"));
                    if (schema == null) Fail("OUTPUT_PATH", pair.Key, "Undeclared export property.");
                }
            }
        }

        private void AddSourceLocations()
        {
            void Visit(XElement node, string location)
            {
                if (node == null) return;
                // Native YAML locations are keyed by source path. Point each lowered child back to its field.
                if (Text(node, "kind") == "Sequence" && P(_sourceMap, location + ".fields[0]") != null)
                {
                    int i = 0;
                    foreach (var child in ChildNodes(node))
                    {
                        var field = P(_sourceMap, location + ".fields[" + i + "]");
                        if (field != null) Put(_sourceMap, location + ".children[" + i + "]", field);
                        i++;
                    }
                }
                if (P(_sourceMap, Text(node, "nodeId")) is XElement source) Put(_sourceMap, location, source);
                foreach (string field in new[] { "children", "then", "else", "probe", "body" })
                {
                    var child = P(node, field);
                    if ((string)child?.Attribute("type") == "array")
                    { int index = 0; foreach (var item in child.Elements()) Visit(item, location + "." + field + "[" + index++ + "]"); }
                    else if (child != null) Visit(child, location + "." + field);
                }
            }
            int caseIndex = 0;
            foreach (var definition in P(_plan, "caseDefinitions").Elements())
            {
                foreach (string phase in new[] { "normal", "finally" }) Visit(P(definition, phase), "caseDefinitions[" + caseIndex + "]." + phase);
                caseIndex++;
            }
        }

        private static IEnumerable<XElement> ChildNodes(XElement node)
        {
            switch (Text(node, "kind"))
            {
                case "Sequence": return P(node, "children")?.Elements() ?? Enumerable.Empty<XElement>();
                case "If": return new[] { P(node, "then"), P(node, "else") }.Where(v => v != null && (string)v.Attribute("type") != "null");
                case "BoundedLoop": return new[] { P(node, "probe"), P(node, "body") }.Where(v => v != null);
                default: return Enumerable.Empty<XElement>();
            }
        }
        private static IEnumerable<XElement> Nodes(IEnumerable<XElement> roots)
        { foreach (var node in roots) { yield return node; foreach (var child in Nodes(ChildNodes(node))) yield return child; } }
        private static void RewriteNodeOperands(XElement node, Func<XElement, XElement> rewrite)
        { if (node == null) return; RewriteDirectOperands(node, rewrite); foreach (var child in ChildNodes(node)) RewriteNodeOperands(child, rewrite); }
        private static void RewriteDirectOperands(XElement node, Func<XElement, XElement> rewrite)
        {
            foreach (var binding in P(node, "bindings")?.Elements().ToArray() ?? Array.Empty<XElement>())
                binding.ReplaceWith(Rename(rewrite(binding), binding));
            void Predicate(XElement predicate)
            {
                if (predicate == null) return;
                foreach (string field in new[] { "left", "right" })
                    if (P(predicate, field) is XElement operand) Put(predicate, field, rewrite(operand));
                Predicate(P(predicate, "arg"));
                foreach (var argument in P(predicate, "args")?.Elements() ?? Enumerable.Empty<XElement>()) Predicate(argument);
            }
            Predicate(P(node, "predicate"));
        }
        private static XElement P(XElement node, string name) => FlowSchemaApi.Property(node, name);
        private static string Name(XElement node) => FlowSchemaApi.Name(node);
        private static string Text(XElement node, string field) => P(node, field)?.Value ?? "";
        private static XElement Str(string text) => new("root", new XAttribute("type", "string"), text);
        private static XElement Obj(params (string Key, XElement Value)[] fields)
        { var result = new XElement("root", new XAttribute("type", "object")); foreach (var field in fields) Put(result, field.Key, field.Value); return result; }
        private static XElement Literal(XElement value) => Obj(("literal", new XElement(value)));
        private static void Put(XElement node, string key, XElement value) => FlowStepJsonCodec.SetProperty(node, key, new XElement(value));
        private static XElement Rename(XElement value, XElement original)
        { var copy = new XElement(value); copy.Name = original.Name; copy.Attribute("item")?.Remove(); if (original.Attribute("item") != null) copy.SetAttributeValue("item", original.Attribute("item").Value); return copy; }
        private static void Fields(XElement value, params string[] fields)
        { FlowStepJsonCodec.RequireType(value, "object"); foreach (var field in value.Elements()) if (!fields.Contains(Name(field))) Fail("FIELD", Name(field), "Unsupported StepGroup field."); }
        private static void Fail(string code, string path, string message) => throw new FlowArgumentValidationException("FLOW_STEPGROUP_" + code, path, message);
    }
}
