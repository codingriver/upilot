using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using CodingRiver.UPilot.Flow.Core;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace CodingRiver.UPilot.Flow.Yaml
{
    internal sealed class FlowSourceReadException : FormatException
    {
        internal readonly string Code;
        internal readonly int Line, Column;
        internal FlowSourceReadException(string code, string path, int line, int column)
            : base(code + " at " + path + ":" + line + ":" + column)
        { Code = code; Line = line; Column = column; }
    }
    /// <summary>Bounded JSON-compatible YAML reader. No object construction, alias expansion, IO or execution.</summary>
    public sealed class FlowPlanSourceReader
    {
        private readonly IParser _parser;
        private readonly string _path;
        private readonly XElement _map = Object();
        private int _nodes;
        private static readonly Regex Number = new(@"\A-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?\z", RegexOptions.CultureInvariant);
        private FlowPlanSourceReader(string text, string path)
        { _parser = new Parser(new StringReader(text)); _path = path; _parser.MoveNext(); }
        private static XElement Object() => new("root", new XAttribute("type", "object"));
        private static XElement ScalarValue(string type, string value) => new("root", new XAttribute("type", type), type == "null" ? null : value);
        private static void Put(XElement parent, string key, XElement value) => FlowJsonCodec.SetProperty(parent, key, value);
        private FormatException Error(string code) => new FlowSourceReadException(code, _path,
            checked((int)(_parser.Current?.Start.Line ?? 1)), checked((int)(_parser.Current?.Start.Column ?? 1)));
        private void Take<T>() where T : ParsingEvent
        { if (!(_parser.Current is T)) throw Error("FLOW_YAML_DOCUMENT_SHAPE"); _parser.MoveNext(); }
        private void CheckNode()
        {
            if (_parser.Current is AnchorAlias) throw Error("FLOW_YAML_ALIAS_UNSUPPORTED");
            if (_parser.Current is NodeEvent node && (!node.Anchor.IsEmpty || !node.Tag.IsEmpty))
                throw Error("FLOW_YAML_TAG_OR_ANCHOR_UNSUPPORTED");
        }
        private XElement Read(string path, int depth)
        {
            CheckNode();
            if (depth > 64 || ++_nodes > 100000) throw Error("FLOW_YAML_STRUCTURE_LIMIT");
            var location = Object();
            Put(location, "sourcePath", ScalarValue("string", _path));
            Put(location, "line", ScalarValue("number", _parser.Current.Start.Line.ToString(CultureInfo.InvariantCulture)));
            Put(location, "column", ScalarValue("number", _parser.Current.Start.Column.ToString(CultureInfo.InvariantCulture)));
            Put(_map, path, location);
            if (_parser.Current is Scalar scalar)
            {
                _parser.MoveNext();
                string value = scalar.Value;
                if (scalar.Style != ScalarStyle.Plain) return ScalarValue("string", value);
                if (value == "null" || value == "") return ScalarValue("null", null);
                if (value == "true" || value == "false") return ScalarValue("boolean", value);
                // Retain the original numeric token; never pass through double/decimal.
                return ScalarValue(Number.IsMatch(value) ? "number" : "string", value);
            }
            if (_parser.Current is MappingStart)
            {
                Take<MappingStart>(); var result = Object(); var keys = new HashSet<string>(StringComparer.Ordinal);
                while (!(_parser.Current is MappingEnd))
                {
                    CheckNode();
                    if (!(_parser.Current is Scalar key)) throw Error("FLOW_YAML_MAP_KEY");
                    if (key.Style == ScalarStyle.Plain && (Number.IsMatch(key.Value) || key.Value == "true" || key.Value == "false" || key.Value == "null" || key.Value.Length == 0)) throw Error("FLOW_YAML_STRING_KEY_REQUIRED");
                    if (key.Value == "<<" || !keys.Add(key.Value)) throw Error("FLOW_YAML_DUPLICATE_OR_MERGE_KEY");
                    _parser.MoveNext();
                    Put(result, key.Value, Read(path == "$" ? key.Value : path + "." + key.Value, depth + 1));
                }
                Take<MappingEnd>(); return result;
            }
            if (_parser.Current is SequenceStart)
            {
                Take<SequenceStart>(); var result = new XElement("root", new XAttribute("type", "array")); int index = 0;
                while (!(_parser.Current is SequenceEnd))
                {
                    var item = Read(path + "[" + index++ + "]", depth + 1); item.Name = "item"; result.Add(item);
                }
                Take<SequenceEnd>(); return result;
            }
            throw Error("FLOW_YAML_NODE_UNSUPPORTED");
        }
        /// <summary>Read raw syntax for presentation without compiling or expanding external data.</summary>
        public static string ReadPreviewJson(byte[] bytes, string path)
        {
            if (bytes == null || bytes.Length > 4 * 1024 * 1024) throw new FormatException("FLOW_YAML_INPUT_LIMIT");
            string text = new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF');
            var reader = new FlowPlanSourceReader(text, path);
            reader.Take<StreamStart>(); reader.Take<DocumentStart>(); var root = reader.Read("$", 0);
            reader.Take<DocumentEnd>(); reader.Take<StreamEnd>();
            FlowJsonCodec.RequireType(root, "object");
            return FlowJsonCodec.WriteJson(root);
        }

        public static bool IsNativePlan(byte[] bytes)
        {
            if (bytes == null || bytes.Length > 4 * 1024 * 1024) throw new FormatException("FLOW_YAML_INPUT_LIMIT");
            bool bom = bytes.Length >= 3 && bytes[0] == 239 && bytes[1] == 187 && bytes[2] == 191;
            string text = new UTF8Encoding(false, true).GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0));
            var reader = new FlowPlanSourceReader(text, "");
            reader.Take<StreamStart>(); reader.Take<DocumentStart>(); var root = reader.Read("$", 0);
            reader.Take<DocumentEnd>(); reader.Take<StreamEnd>();
            FlowJsonCodec.RequireType(root, "object");
            var format = root.Elements().SingleOrDefault(e => ((string)e.Attribute("item") ?? e.Name.LocalName) == "format");
            if (format == null) return false;
            if ((string)format.Attribute("type") != "string" || format.Value != "upilot.flow") throw new FormatException("FLOW_FORMAT_UNSUPPORTED");
            return true;
        }
        public static FlowPlanRequest Read(byte[] bytes, string path, string expectedSha256, out string normalizedSourceJson)
        {
            if (bytes == null || bytes.Length > 4 * 1024 * 1024) throw new FormatException("FLOW_YAML_INPUT_LIMIT");
            using var sha = SHA256.Create();
            string hash = string.Concat(sha.ComputeHash(bytes).Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));
            if (hash != expectedSha256) throw new FormatException("FLOW_YAML_SOURCE_HASH_MISMATCH");
            bool bom = bytes.Length >= 3 && bytes[0] == 239 && bytes[1] == 187 && bytes[2] == 191;
            string text = new UTF8Encoding(false, true).GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0));
            var reader = new FlowPlanSourceReader(text, path ?? "");
            reader.Take<StreamStart>(); reader.Take<DocumentStart>(); var root = reader.Read("$", 0);
            reader.Take<DocumentEnd>(); reader.Take<StreamEnd>();
            FlowJsonCodec.RequireType(root, "object");
            if ((string)FlowJsonSchema.Property(root, "format")?.Attribute("type") != "string" || FlowJsonSchema.Property(root, "format").Value != "upilot.flow") throw new FormatException("FLOW_FORMAT_UNSUPPORTED");
            if (root.Elements().Any(e => ((string)e.Attribute("item") ?? e.Name.LocalName) == "source" || ((string)e.Attribute("item") ?? e.Name.LocalName) == "sourceMap"))
                throw new FormatException("FLOW_YAML_SOURCE_METADATA_RESERVED");
            var source = Object();
            foreach (var field in new[] { ("format", "upilot.flow.native-yaml"), ("schemaVersion", "2"), ("path", path ?? ""), ("sha256", hash) })
                Put(source, field.Item1, ScalarValue("string", field.Item2));
            Put(root, "source", source); Put(root, "sourceMap", reader._map);
            var receipt = Object();
            Put(receipt, "sourcePath", ScalarValue("string", path ?? ""));
            Put(receipt, "sourceSha256", ScalarValue("string", hash));
            Put(receipt, "rawBase64", ScalarValue("string", Convert.ToBase64String(bytes)));
            Put(receipt, "hasUtf8Bom", ScalarValue("boolean", bom ? "true" : "false"));
            normalizedSourceJson = FlowJsonCodec.WriteJson(receipt);
            return new FlowPlanRequest(FlowJsonCodec.WriteJson(root));
        }
    }

    public sealed class FlowNativeYamlPlanImporter : IFlowYamlPreparedPlanImport
    {
        private readonly IFlowStepRegistry _registry;
        private readonly FlowYamlPlanImportRequest _source;
        private readonly string _normalized;
        private readonly Exception _error;
        private readonly XElement _locations;
        private readonly Dictionary<string, string> _casePaths = new(StringComparer.Ordinal);
        public bool CanCompile => Request != null;
        public FlowPlanRequest Request { get; }
        public FlowNativeYamlPlanImporter(FlowYamlPlanImportRequest source, IFlowStepRegistry registry, Func<string, string> prepareSource = null)
        {
            _source = source; _registry = registry;
            try
            {
                Request = FlowPlanSourceReader.Read(source.GetSourceBytes(), source.SourcePath, source.ExpectedSourceSha256, out _normalized);
                if (prepareSource != null) Request = new FlowPlanRequest(prepareSource(Request.Json));
                var plan = FlowJsonCodec.ParseObject(Request.Json); _locations = FlowJsonSchema.Property(plan, "sourceMap");
                int index = 0;
                foreach (var definition in FlowJsonSchema.Property(plan, "caseDefinitions")?.Elements() ?? Enumerable.Empty<XElement>())
                {
                    var id = FlowJsonSchema.Property(definition, "caseId");
                    if (id != null && (string)id.Attribute("type") == "string" && !_casePaths.ContainsKey(id.Value)) _casePaths.Add(id.Value, "caseDefinitions[" + index + "]");
                    index++;
                }
            }
            catch (Exception error) when (error is FormatException || error is YamlException || error is DecoderFallbackException)
            { _error = error; }
        }
        public FlowYamlPlanImportResult Compile(IFlowPlanCompilerService compiler, IFlowPlanValidationHost host)
        {
            var compilation = CanCompile ? compiler.Compile(Request, _registry, host) : null;
            FlowYamlPlanImportDiagnostic Diagnostic(FlowCompileDiagnostic diagnostic)
            {
                string path = diagnostic.Path;
                foreach (var pair in _casePaths.OrderByDescending(p => p.Key.Length))
                    if (path == pair.Key || path.StartsWith(pair.Key + ".", StringComparison.Ordinal)) { path = pair.Value + path.Substring(pair.Key.Length); break; }
                var position = _locations == null ? null : FlowJsonSchema.Property(_locations, path);
                while (position == null && path.Length > 0)
                {
                    int end = Math.Max(path.LastIndexOf('.'), path.LastIndexOf('['));
                    if (end < 0) break; path = path.Substring(0, end); position = FlowJsonSchema.Property(_locations, path);
                }
                int Coordinate(string field) => int.TryParse(FlowJsonSchema.Property(position, field)?.Value, out int value) ? value : 0;
                return new FlowYamlPlanImportDiagnostic(diagnostic.Code, diagnostic.Path, diagnostic.Message, diagnostic.Severity, Coordinate("line"), Coordinate("column"));
            }
            IEnumerable<FlowYamlPlanImportDiagnostic> diagnostics;
            if (_error == null) diagnostics = compilation.Diagnostics.Select(Diagnostic);
            else
            {
                string code = "FLOW_NATIVE_YAML_INVALID"; int line = 0, column = 0;
                if (_error is FlowSourceReadException readFailure)
                { code = readFailure.Code; line = readFailure.Line; column = readFailure.Column; }
                else if (_error is YamlException yamlFailure)
                { line = checked((int)yamlFailure.Start.Line); column = checked((int)yamlFailure.Start.Column); }
                diagnostics = new[] { new FlowYamlPlanImportDiagnostic(code, "$", _error.Message, "error", line, column, _error) };
            }
            return new FlowYamlPlanImportResult(_source.ExpectedSourceSha256, _normalized, null, null, null, Request, compilation, diagnostics);
        }
    }
}
