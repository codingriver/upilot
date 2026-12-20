using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Xml.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    /// <summary>Strict field-only v2 envelope encoding. Raw shape is checked before DTO construction.
    /// A decoded envelope still requires typed cross-binding and the existing owner's admission/receipt gates.</summary>
    public sealed class FlowV2PersistenceCodec : IFlowV2PersistenceCodec
    {
        private static readonly UTF8Encoding Utf8 = new(false, true);

        public FlowSuiteCheckpointV2 DeserializeSuiteCheckpointUtf8(byte[] utf8)
        {
            if (utf8 == null) throw new ArgumentNullException(nameof(utf8));
            if (utf8.Length > FlowCheckpointJsonPreflight.MaximumUtf8Bytes)
                throw new InvalidDataException("FLOW_CHECKPOINT_JSON_BYTES_LIMIT");
            // One detached byte snapshot supplies the decoder. Never decode through replacement fallback.
            var original = (byte[])utf8.Clone();
            return DeserializeSuiteCheckpoint(Utf8.GetString(original));
        }

        public FlowSuiteCheckpointV2 DeserializeSuiteCheckpoint(string json)
        {
            if (FlowExecutionJournal.IsPointer(json)) return FlowExecutionJournal.Read(json, () => { });
            FlowV2CheckpointSchema.Validate();
            FlowCheckpointJsonPreflight.Validate(json, true);
            // The bounded scanner runs before the existing shared parser allocates XML.
            // No raw JSON is sent through JsonUtility or a second parser/DOM implementation.
            var raw = FlowJsonCodec.ParseJson(json);
            int protocol = RawPhaseProtocol(raw);
            int storage = RawStorageFormat(raw);
            var shape = new Shape(protocol, RawControlFormat(raw), storage);
            shape.Validate(raw, typeof(FlowSuiteCheckpointV2), "$", 0);
            ValidateRawVersions(raw);
            if (RawControlFormat(raw) >= FlowLoopSemantics.ExtendedControlFormatVersion)
                Require(Kind(Property(Property(Property(raw, "activeChild"), "control"), "loopTimings")) == "array",
                    "REQUIRED", "$.activeChild.control.loopTimings");
            if (protocol >= 1)
            {
                Require(Kind(Property(raw, "pause")) == "object", "REQUIRED", "$.pause");
                var child = Property(raw, "activeChild");
                if (Kind(child) != "null")
                {
                    foreach (string name in new[] { "actionRuntime", "phaseReceipts", "resourceReceipts" })
                        Require(Kind(Property(child, name)) == "array", "REQUIRED", "$.activeChild." + name);
                    if (storage == 2)
                        Require(Kind(Property(child, "consolePolicyJson")) == "string", "REQUIRED", "$.activeChild.consolePolicyJson");
                }
            }
            if (protocol >= FlowFixtureGroup.ParentProtocolVersion)
                Require(Kind(Property(raw, "fixtureGroups")) == "array" && Property(raw, "fixtureGroups").Elements().Any(), "REQUIRED", "$.fixtureGroups");
            if (protocol == FlowFixtureGroup.RuntimeParentProtocolVersion)
                foreach (var group in Property(raw, "fixtureGroups").Elements())
                {
                    var runtime = Property(group, "runtime");
                    Require(Kind(runtime) == "object", "REQUIRED", "$.fixtureGroups.runtime");
                    foreach (string name in new[] { "resources", "effects", "unverifiedResourceIds" })
                        Require(Kind(Property(runtime, name)) == "array", "REQUIRED", "$.fixtureGroups.runtime." + name);
                }
            // The complete graph, not only the next object, has passed required-field/type checks.
            var result = (FlowSuiteCheckpointV2)shape.Build(raw, typeof(FlowSuiteCheckpointV2));
            ValidateReferences(result, false);
            FlowDtoGraph.Check(result, FlowPersistenceDtoPolicy.Instance);
            return result;
        }

        public string SerializeSuiteCheckpoint(FlowSuiteCheckpointV2 checkpoint, bool pretty) =>
            SerializeSuiteCheckpointCore(checkpoint, pretty, false);

        // Exclusive transaction ownership is required; public callers retain defensive copying.
        internal string SerializeOwnedSuiteCheckpoint(FlowSuiteCheckpointV2 checkpoint, bool pretty) =>
            SerializeSuiteCheckpointCore(checkpoint, pretty, true);

        private string SerializeSuiteCheckpointCore(FlowSuiteCheckpointV2 checkpoint, bool pretty, bool exclusivelyOwned)
        {
            if (checkpoint == null) throw new ArgumentNullException(nameof(checkpoint));
            if (FlowExecutionJournal.IsJournal(checkpoint.storageFormatVersion)) return FlowExecutionJournal.Pointer(checkpoint, checkpoint.revision);
            // Audit the complete frozen metadata set before the broader legacy graph copier.
            FlowV2CheckpointSchema.Validate();
            FlowSuiteCheckpointV2 original;
            if (exclusivelyOwned)
            {
                FlowDtoGraph.Check(checkpoint, FlowPersistenceDtoPolicy.Instance);
                original = checkpoint;
            }
            else original = FlowDtoGraph.Copy(checkpoint, FlowPersistenceDtoPolicy.Instance);
            ValidateTypedVersions(original);
            var writer = new Writer(pretty, original.phaseProtocolVersion, original.activeChild?.control?.storageFormatVersion ?? 1, original.storageFormatVersion);
            writer.Write(original, typeof(FlowSuiteCheckpointV2), "$", 0);
            string json = writer.Finish();
            // Align emitted resource accounting and strict syntax with the reader entry point.
            FlowCheckpointJsonPreflight.Validate(json, true);
            return json;
        }

        private static void ValidateTypedVersions(FlowSuiteCheckpointV2 value)
        {
            Require((value.storageFormatVersion == 2 || value.storageFormatVersion == 3) && value.suite != null && value.suite.version == 2,
                "VERSION", "$");
            Require(value.storageFormatVersion == 3 || value.acceptedPlan != null, "REQUIRED", "$.acceptedPlan");
            ValidateReferences(value, true);
            Require(value.phaseProtocolVersion >= 0 && value.phaseProtocolVersion <= FlowFixtureGroup.RuntimeParentProtocolVersion, "PHASE_PROTOCOL", "$.phaseProtocolVersion");
            Require(value.phaseProtocolVersion >= FlowFixtureGroup.ParentProtocolVersion
                ? value.fixtureGroups != null && value.fixtureGroups.Length > 0 : value.fixtureGroups == null,
                "PHASE_PROTOCOL", "$.fixtureGroups");
            if (value.fixtureGroups != null)
                foreach (var group in value.fixtureGroups)
                    Require(group != null && (value.phaseProtocolVersion == FlowFixtureGroup.RuntimeParentProtocolVersion
                        ? group.runtime != null && group.runtime.resources != null && group.runtime.effects != null && group.runtime.unverifiedResourceIds != null
                        : group.runtime == null), "PHASE_PROTOCOL", "$.fixtureGroups.runtime");
            if (value.phaseProtocolVersion == 0)
                Require(value.pause == null && (value.activeChild == null || (value.activeChild.actionRuntime == null
                    && value.activeChild.phaseReceipts == null && value.activeChild.resourceReceipts == null && string.IsNullOrEmpty(value.activeChild.consolePolicyJson))),
                    "PHASE_PROTOCOL", "$");
            else
                Require(value.pause != null && (value.activeChild == null || (value.activeChild.actionRuntime != null
                    && value.activeChild.phaseReceipts != null && value.activeChild.resourceReceipts != null && value.activeChild.consolePolicyJson != null)),
                    "REQUIRED", "$");
            Require(value.suite.plan == null && value.suite.acceptanceSnapshot == null, "LEGACY_FIELD", "$.suite");
            if (value.activeChild == null) return;
            var child = value.activeChild;
            Require(child.storageFormatVersion == value.storageFormatVersion && child.header != null && child.header.version == 2
                && child.control != null && (child.control.storageFormatVersion == FlowControlStorageMapper.StorageFormatVersion
                    || child.control.storageFormatVersion == FlowLoopSemantics.ExtendedControlFormatVersion || child.control.storageFormatVersion == FlowLoopSemantics.PrepareControlFormatVersion),
                "VERSION", "$.activeChild");
            Require(child.header.plan == null, "LEGACY_FIELD", "$.activeChild.header.plan");
            Require(child.control.storageFormatVersion == FlowControlStorageMapper.StorageFormatVersion
                ? child.control.loopTimings == null : child.control.loopTimings != null, "VERSION", "$.activeChild.control.loopTimings");
            if (child.control.storageFormatVersion == FlowControlStorageMapper.StorageFormatVersion)
                foreach (var frame in (child.control.frames ?? Array.Empty<FlowControlFrameCheckpoint>())
                    .Concat((child.control.abandonments ?? Array.Empty<FlowControlAbandonmentCheckpoint>())
                        .Where(item => item != null).SelectMany(item => item.frames ?? Array.Empty<FlowControlFrameCheckpoint>())))
                    Require(frame != null && frame.loopStartedAtUtcMs == 0 && frame.loopDeadlineUtcMs == 0,
                        "VERSION", "$.activeChild.control.frames");
        }

        private static void ValidateReferences(FlowSuiteCheckpointV2 value, bool writing)
        {
            var child = value.activeChild;
            if (value.storageFormatVersion == 2)
            {
                Require(value.acceptedPlanRef == null && (child == null || child.consolePolicyRef == null && child.reportSummaryRef == null),
                    "VERSION", "$.acceptedPlanRef");
                return;
            }
            Require(value.phaseProtocolVersion >= 1, "PHASE_PROTOCOL", "$");
            FlowEvidenceJson.ValidateReference(value.acceptedPlanRef);
            if (child == null) return;
            Require((child.consolePolicyRef != null) == (child.header.logSummary != null), "REQUIRED", "$.activeChild.consolePolicyRef");
            if (child.consolePolicyRef != null) FlowEvidenceJson.ValidateReference(child.consolePolicyRef);
            if (child.reportSummaryRef != null) FlowEvidenceJson.ValidateReference(child.reportSummaryRef);
            Require(child.consolePolicyRef == null || child.reportSummaryRef != null, "REQUIRED", "$.activeChild.reportSummaryRef");
            if (writing)
            {
                Require(string.IsNullOrEmpty(child.consolePolicyJson) || child.consolePolicyRef != null, "REQUIRED", "$.activeChild.consolePolicyRef");
                Require(string.IsNullOrEmpty(child.header.reportCommitJson) || child.reportSummaryRef != null, "REQUIRED", "$.activeChild.reportSummaryRef");
            }
        }

        private static int RawStorageFormat(XElement root)
        {
            int format = (int)Integer(Property(root, "storageFormatVersion"), typeof(int), "$.storageFormatVersion");
            Require(format == 2 || format == 3, "VERSION", "$.storageFormatVersion");
            return format;
        }

        private static int RawPhaseProtocol(XElement root)
        {
            var declaration = Property(root, "phaseProtocolVersion");
            if (declaration == null) return 0;
            // Explicit zero is not the historical shape and must not erase new fields on re-encode.
            int protocol = (int)Integer(declaration, typeof(int), "$.phaseProtocolVersion");
            Require(protocol >= 1 && protocol <= FlowFixtureGroup.RuntimeParentProtocolVersion, "PHASE_PROTOCOL", "$.phaseProtocolVersion");
            return protocol;
        }

        private static int RawControlFormat(XElement root)
        {
            var child = Property(root, "activeChild");
            // The closed outer shape check diagnoses a missing activeChild before nested version dispatch.
            if (child == null || Kind(child) == "null") return FlowControlStorageMapper.StorageFormatVersion;
            int format = (int)Integer(Property(Property(child, "control"), "storageFormatVersion"), typeof(int), "$.activeChild.control.storageFormatVersion");
            Require(format == FlowControlStorageMapper.StorageFormatVersion || format == FlowLoopSemantics.ExtendedControlFormatVersion || format == FlowLoopSemantics.PrepareControlFormatVersion,
                "VERSION", "$.activeChild.control.storageFormatVersion");
            return format;
        }

        private static void ValidateRawVersions(XElement root)
        {
            Require(Kind(root) == "object", "REQUIRED", "$");
            var suite = Property(root, "suite");
            int storage = RawStorageFormat(root);
            Require(Kind(suite) == "object" && Kind(Property(root, storage == 3 ? "acceptedPlanRef" : "acceptedPlan")) == "object", "REQUIRED", "$");
            Version(Property(suite, "version"), 2, "$.suite.version");
            var child = Property(root, "activeChild");
            if (Kind(child) == "null") return;
            Require(Kind(child) == "object", "REQUIRED", "$.activeChild");
            var header = Property(child, "header"); var control = Property(child, "control");
            Require(Kind(header) == "object" && Kind(control) == "object", "REQUIRED", "$.activeChild");
            Version(Property(child, "storageFormatVersion"), storage, "$.activeChild.storageFormatVersion");
            Version(Property(header, "version"), 2, "$.activeChild.header.version");
            Version(Property(control, "storageFormatVersion"), RawControlFormat(root),
                "$.activeChild.control.storageFormatVersion");
        }

        private static void Version(XElement value, int expected, string path) =>
            Require(Integer(value, typeof(int), path).Equals(expected), "VERSION", path);

        private static bool IsList(Type type) => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>);
        private static string Kind(XElement value) => (string)value?.Attribute("type");
        private static XElement Property(XElement value, string name) => FlowJsonSchema.Property(value, name);
        private static void Require(bool condition, string code, string path)
        { if (!condition) throw new FormatException("FLOW_CHECKPOINT_JSON_" + code + " at " + path + "."); }

        private static object Integer(XElement raw, Type type, string path)
        {
            Require(Kind(raw) == "number", "TYPE", path);
            string token = raw.Value;
            int start = token.Length > 0 && token[0] == '-' ? 1 : 0;
            Require(start < token.Length && token.Skip(start).All(c => c >= '0' && c <= '9'), "INTEGER", path);
            if (type == typeof(int))
            {
                Require(int.TryParse(token, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int value), "INTEGER", path);
                return value;
            }
            Require(type == typeof(long) && long.TryParse(token, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _),
                "INTEGER", path);
            return long.Parse(token, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        }

        private sealed class Shape
        {
            private readonly Dictionary<Type, FieldInfo[]> _fields = new();
            // One decoder owns the raw tree. Bind each exact field set once, then reuse
            // that validated order during DTO construction after the whole tree passes.
            private sealed class ObjectShape
            {
                internal FieldInfo[] Fields;
                internal XElement[] Values;
            }
            private readonly Dictionary<XElement, ObjectShape> _objects = new();
            private readonly int _protocol;
            private readonly int _controlFormat;
            private readonly int _storageFormat;
            internal Shape(int protocol, int controlFormat, int storageFormat) { _protocol = protocol; _controlFormat = controlFormat; _storageFormat = storageFormat; }
            private int _nodes;
            private long _characters;
            private FieldInfo[] Fields(Type type)
            {
                if (!_fields.TryGetValue(type, out var fields)) _fields.Add(type, fields = FlowV2CheckpointSchema.Fields(type, _protocol, _controlFormat, _storageFormat));
                return fields;
            }

            internal void Validate(XElement raw, Type type, string path, int depth, bool nullOnly = false)
            {
                if (++_nodes > FlowCheckpointJsonPreflight.MaximumNodes || depth > FlowCheckpointJsonPreflight.MaximumDepth)
                    throw new InvalidDataException("FLOW_CHECKPOINT_JSON_GRAPH_LIMIT");
                Require(raw != null, "REQUIRED", path);
                // The shared framework JSON/XML mapping can represent a leading __type member
                // as an XML attribute. It must not disappear from our exact raw field contract.
                Require(!raw.Attributes().Any(attribute => attribute.Name.LocalName == "__type"), "FIELD_SET", path);
                if (nullOnly) { Require(Kind(raw) == "null", "LEGACY_FIELD", path); return; }
                if (Kind(raw) == "null") { Require(!type.IsValueType, "TYPE", path); return; }
                if (type == typeof(string))
                {
                    Require(Kind(raw) == "string", "TYPE", path);
                    FlowCanonicalJson.RequireUnicodeText(raw.Value);
                    _characters += raw.Value.Length;
                    if (_characters > FlowCheckpointJsonPreflight.MaximumStringCharacters)
                        throw new InvalidDataException("FLOW_CHECKPOINT_JSON_STRING_LIMIT");
                    return;
                }
                if (type == typeof(bool)) { Require(Kind(raw) == "boolean" && (raw.Value == "true" || raw.Value == "false"), "TYPE", path); return; }
                if (type == typeof(int) || type == typeof(long)) { Integer(raw, type, path); return; }
                if (type == typeof(FlowStepStatus))
                {
                    var value = Integer(raw, typeof(int), path);
                    Require(FlowV2CheckpointSchema.IsDefinedStatus((int)value), "ENUM", path); return;
                }
                if (type.IsArray || IsList(type))
                {
                    Require(Kind(raw) == "array", "TYPE", path);
                    var items = raw.Elements().ToArray();
                    if (items.Length > FlowCheckpointJsonPreflight.MaximumCollection)
                        throw new InvalidDataException("FLOW_CHECKPOINT_JSON_COLLECTION_LIMIT");
                    Type element = type.IsArray ? type.GetElementType() : type.GetGenericArguments()[0];
                    for (int i = 0; i < items.Length; i++) Validate(items[i], element, path + "[" + i + "]", depth + 1);
                    return;
                }
                Require(Kind(raw) == "object", "TYPE", path);
                var fields = Fields(type);
                var members = new Dictionary<string, XElement>(StringComparer.Ordinal);
                foreach (var member in raw.Elements())
                {
                    string name = FlowJsonSchema.Name(member);
                    Require(!members.ContainsKey(name), "FIELD_SET", path);
                    members.Add(name, member);
                }
                // Explicit additive extension: old accepted artifacts have no host settings.
                if (type == typeof(FlowAcceptedPlanCheckpoint) && !members.ContainsKey("executionSettingsJson"))
                    fields = fields.Where(field => field.Name != "executionSettingsJson").ToArray();
                if (type == typeof(FlowStepSuiteCaseResult) && !members.ContainsKey("executionBlocker"))
                    fields = fields.Where(field => field.Name != "executionBlocker").ToArray();
                if (type == typeof(FlowStepSuiteCaseResult) && !members.ContainsKey("faults"))
                    fields = fields.Where(field => field.Name != "faults").ToArray();
                if (type == typeof(FlowRunCheckpointV2) && !members.ContainsKey("prepareSelections"))
                    fields = fields.Where(field => field.Name != "prepareSelections").ToArray();
                Require(members.Count == fields.Length, "FIELD_SET", path);
                var values = new XElement[fields.Length];
                for (int index = 0; index < fields.Length; index++)
                {
                    var field = fields[index];
                    Require(members.TryGetValue(field.Name, out values[index]), "FIELD_SET", path);
                    Validate(values[index], field.FieldType, path + "." + field.Name, depth + 1,
                        FlowV2CheckpointSchema.IsNullOnly(field));
                }
                _objects.Add(raw, new ObjectShape { Fields = fields, Values = values });
            }

            internal object Build(XElement raw, Type type)
            {
                if (Kind(raw) == "null") return null;
                if (type == typeof(string)) return raw.Value;
                if (type == typeof(bool)) return raw.Value == "true";
                if (type == typeof(int) || type == typeof(long)) return Integer(raw, type, "$");
                if (type == typeof(FlowStepStatus)) return Enum.ToObject(type, Integer(raw, typeof(int), "$"));
                if (type.IsArray || IsList(type))
                {
                    Type element = type.IsArray ? type.GetElementType() : type.GetGenericArguments()[0];
                    var items = raw.Elements().ToArray();
                    if (type.IsArray)
                    {
                        var array = Array.CreateInstance(element, items.Length);
                        for (int i = 0; i < items.Length; i++) array.SetValue(Build(items[i], element), i);
                        return array;
                    }
                    var list = (IList)Activator.CreateInstance(type);
                    foreach (var item in items) list.Add(Build(item, element));
                    return list;
                }
                var instance = Activator.CreateInstance(type);
                var shape = _objects[raw];
                for (int index = 0; index < shape.Fields.Length; index++)
                {
                    var field = shape.Fields[index];
                    field.SetValue(instance, Build(shape.Values[index], field.FieldType));
                }
                return instance;
            }
        }

        private sealed class Writer
        {
            private readonly bool _pretty;
            private readonly StringBuilder _text = new();
            private long _bytes;
            private readonly Dictionary<Type, FieldInfo[]> _fields = new();
            private readonly int _protocol;
            private readonly int _controlFormat;
            private readonly int _storageFormat;
            internal Writer(bool pretty, int protocol, int controlFormat, int storageFormat) { _pretty = pretty; _protocol = protocol; _controlFormat = controlFormat; _storageFormat = storageFormat; }
            internal string Finish() => _text.ToString();

            private void Count(int bytes)
            {
                _bytes += bytes;
                if (_bytes > FlowCheckpointJsonPreflight.MaximumUtf8Bytes)
                    throw new InvalidDataException("FLOW_CHECKPOINT_JSON_BYTES_LIMIT");
            }
            private void Append(char value)
            {
                Count(value < 0x80 ? 1 : value < 0x800 ? 2 : 3); _text.Append(value);
            }
            private void Append(string value) { Count(Utf8.GetByteCount(value)); _text.Append(value); }
            private void Newline(int depth)
            {
                if (!_pretty) return;
                Append('\n'); for (int i = 0; i < depth * 2; i++) Append(' ');
            }
            private void String(string value)
            {
                FlowCanonicalJson.RequireUnicodeText(value); Append('"');
                for (int i = 0; i < value.Length; i++)
                {
                    char current = value[i];
                    switch (current)
                    {
                        case '"': Append("\\\""); break;
                        case '\\': Append("\\\\"); break;
                        case '\b': Append("\\b"); break;
                        case '\f': Append("\\f"); break;
                        case '\n': Append("\\n"); break;
                        case '\r': Append("\\r"); break;
                        case '\t': Append("\\t"); break;
                        default:
                            if (current < 0x20) Append("\\u" + ((int)current).ToString("x4", CultureInfo.InvariantCulture));
                            else if (char.IsHighSurrogate(current))
                            {
                                Count(4); _text.Append(current).Append(value[++i]);
                            }
                            else Append(current);
                            break;
                    }
                }
                Append('"');
            }

            internal void Write(object value, Type declared, string path, int depth, bool nullOnly = false)
            {
                if (nullOnly) { Require(value == null, "LEGACY_FIELD", path); Append("null"); return; }
                if (value == null) { Require(!declared.IsValueType, "TYPE", path); Append("null"); return; }
                Require(value.GetType() == declared, "TYPE", path);
                if (declared == typeof(string)) { String((string)value); return; }
                if (declared == typeof(bool)) { Append((bool)value ? "true" : "false"); return; }
                if (declared == typeof(int)) { Append(((int)value).ToString(CultureInfo.InvariantCulture)); return; }
                if (declared == typeof(long)) { Append(((long)value).ToString(CultureInfo.InvariantCulture)); return; }
                if (declared == typeof(FlowStepStatus))
                {
                    Require(FlowV2CheckpointSchema.IsDefinedStatus((int)(FlowStepStatus)value), "ENUM", path);
                    Append(((int)(FlowStepStatus)value).ToString(CultureInfo.InvariantCulture)); return;
                }
                if (declared.IsArray || IsList(declared))
                {
                    Type element = declared.IsArray ? declared.GetElementType() : declared.GetGenericArguments()[0];
                    Append('['); int index = 0;
                    foreach (var item in (IEnumerable)value)
                    {
                        if (index > 0) Append(','); Newline(depth + 1);
                        Write(item, element, path + "[" + index + "]", depth + 1); index++;
                    }
                    if (index > 0) Newline(depth); Append(']'); return;
                }
                // A record range cannot be represented by the legacy whole-file declaration.
                if (value is FlowReportArtifact artifact)
                    Require(artifact.referenceVersion == 0 && artifact.offset == 0 && string.IsNullOrEmpty(artifact.recordType)
                        && string.IsNullOrEmpty(artifact.recordId) && string.IsNullOrEmpty(artifact.executionCommit)
                        && string.IsNullOrEmpty(artifact.runId) && string.IsNullOrEmpty(artifact.suiteRunId), "VERSION", path);
                if (!_fields.TryGetValue(declared, out var fields)) _fields.Add(declared, fields = FlowV2CheckpointSchema.Fields(declared, _protocol, _controlFormat, _storageFormat));
                if (declared == typeof(FlowStepSuiteCaseResult) && ((FlowStepSuiteCaseResult)value).executionBlocker == null)
                    fields = fields.Where(field => field.Name != "executionBlocker").ToArray();
                if (declared == typeof(FlowStepSuiteCaseResult) && ((FlowStepSuiteCaseResult)value).faults == null)
                    fields = fields.Where(field => field.Name != "faults").ToArray();
                Append('{');
                for (int i = 0; i < fields.Length; i++)
                {
                    var field = fields[i];
                    if (i > 0) Append(','); Newline(depth + 1); String(field.Name); Append(':'); if (_pretty) Append(' ');
                    Write(field.GetValue(value), field.FieldType, path + "." + field.Name, depth + 1,
                        FlowV2CheckpointSchema.IsNullOnly(field));
                }
                if (fields.Length > 0) Newline(depth); Append('}');
            }
        }
    }
}
