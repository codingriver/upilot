using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using CodingRiver.UPilot.Flow;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowExecutionService
    {
        private const int FlowYamlMaximumBytes = 4 * 1024 * 1024;
        private const int FlowYamlMaximumWireCharacters = 12 * 1024 * 1024;
        private const string FlowYamlImportContract = "upilot.flow.yaml-import/3";

        private static XElement FlowYamlJson(string json)
        {
            if (string.IsNullOrEmpty(json) || json.Length > FlowYamlMaximumWireCharacters)
                throw new FormatException("FLOW_YAML_WIRE_LIMIT");
            int depth = 0, values = 0;
            bool quoted = false;
            // Allocation guard only. The existing shared codec remains the sole JSON parser.
            for (int index = 0; index < json.Length; index++)
            {
                char current = json[index];
                if (quoted)
                {
                    if (current == '\\') index++;
                    else if (current == '"') quoted = false;
                    continue;
                }
                if (current == '"') { quoted = true; continue; }
                if (current == '{' || current == '[') { depth++; values++; }
                else if (current == '}' || current == ']') depth--;
                else if (current == ',' || current == ':') values++;
                if (depth > 64 || values > 100000) throw new FormatException("FLOW_YAML_WIRE_LIMIT");
            }
            new UTF8Encoding(false, true).GetByteCount(json);
            FlowStepJsonCodec.ValidateArtifactJson(json);
            return FlowStepJsonCodec.ParseObject(json);
        }
        private static XElement YamlField(XElement parent, string name) => FlowSchemaApi.Property(parent, name);
        private static string YamlJsonValue(XElement value) => FlowStepJsonCodec.WriteJson(
            new XElement("root", new XAttribute("type", (string)value.Attribute("type")), value.Nodes()));
        private static void YamlFields(XElement value, string[] required, params string[] optional)
        {
            FlowStepJsonCodec.RequireType(value, "object");
            var names = value.Elements().Select(FlowSchemaApi.Name).ToArray();
            if (required.Except(names, StringComparer.Ordinal).Any()
                || names.Except(required.Concat(optional), StringComparer.Ordinal).Any())
                throw new FormatException("FLOW_YAML_WIRE_FIELDS");
        }
        private static string YamlText(XElement value, bool empty = false)
        {
            FlowStepJsonCodec.RequireType(value, "string");
            if (!empty && string.IsNullOrWhiteSpace(value.Value)) throw new FormatException("FLOW_YAML_WIRE_STRING_REQUIRED");
            new UTF8Encoding(false, true).GetByteCount(value.Value);
            return value.Value;
        }
        private static long YamlInteger(XElement value, long minimum, long maximum)
        {
            FlowStepJsonCodec.RequireType(value, "number");
            if (!long.TryParse(value.Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long number)
                || number < minimum || number > maximum) throw new FormatException("FLOW_YAML_WIRE_INTEGER_RANGE");
            return number;
        }
        private static string YamlHash(XElement value)
        {
            string hash = YamlText(value);
            if (hash.Length != 64 || !hash.All(ch => ch >= '0' && ch <= '9' || ch >= 'a' && ch <= 'f'))
                throw new FormatException("FLOW_YAML_WIRE_SHA256_REQUIRED");
            return hash;
        }
        private static byte[] YamlBytes(XElement value)
        {
            string encoded = YamlText(value, true);
            if (encoded.Length > ((FlowYamlMaximumBytes + 2) / 3) * 4)
                throw new FormatException("FLOW_YAML_INPUT_LIMIT");
            byte[] bytes = Convert.FromBase64String(encoded);
            if (bytes.Length > FlowYamlMaximumBytes || Convert.ToBase64String(bytes) != encoded)
                throw new FormatException("FLOW_YAML_BASE64_INVALID");
            return bytes;
        }
        private static IReadOnlyDictionary<string, string> YamlMap(XElement value)
        {
            FlowStepJsonCodec.RequireType(value, "object");
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            if (value.Elements().Count() > 256) throw new FormatException("FLOW_YAML_WIRE_MAP_LIMIT");
            foreach (var item in value.Elements())
            {
                string name = FlowSchemaApi.Name(item);
                if (string.IsNullOrWhiteSpace(name)) throw new FormatException("FLOW_YAML_WIRE_STRING_REQUIRED");
                new UTF8Encoding(false, true).GetByteCount(name);
                result.Add(name, YamlText(item));
            }
            return result;
        }
        private static IReadOnlyDictionary<string, string> YamlRunOptions(XElement value)
        {
            FlowStepJsonCodec.RequireType(value, "object");
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            var booleans = new HashSet<string>(new[] { "Headed", "DebugOnFailure", "ScreenshotOnFailure",
                "RequireOfficialHost", "RequireOfficialPointerDriver", "RequireInputSystemKeyboardDriver",
                "EnableVerboseLog", "ContinueOnStepFailure", "Unattended",
                "GenerateSingleReport", "StopOnFirstFailure" }, StringComparer.Ordinal);
            var integers = new HashSet<string>(new[] { "DefaultTimeoutMs", "PauseTimeoutMs",
                "PreStepDelayMs", "CaseIndex", "TotalCases" }, StringComparer.Ordinal);
            var strings = new HashSet<string>(new[] { "LogLevel", "PauseTimeoutPolicy", "ReportOutputPath", "ScreenshotPath",
                "ExecutionSource" }, StringComparer.Ordinal);
            foreach (var item in value.Elements())
            {
                string name = FlowSchemaApi.Name(item), text;
                if (booleans.Contains(name))
                { FlowStepJsonCodec.RequireType(item, "boolean"); text = item.Value; }
                else if (integers.Contains(name))
                {
                    text = YamlInteger(item, name == "PreStepDelayMs" ? 0 : int.MinValue,
                        name == "PreStepDelayMs" ? 60000 : int.MaxValue).ToString(CultureInfo.InvariantCulture);
                }
                else if (strings.Contains(name)) text = YamlText(item, true);
                else throw new FormatException("FLOW_YAML_OPTION_UNKNOWN: " + name);
                result.Add(name, text);
            }
            return result;
        }
        private static FlowYamlPlanFixtureBinding YamlFixture(XElement value)
        {
            if (value == null) return null;
            YamlFields(value, new[] { "groupId", "host", "uiSessionProviderId", "sharedStateSchema",
                "sharedStateDefaults", "acquireMs", "releaseMs" }, "lifecyclePolicy");
            var host = YamlField(value, "host");
            YamlFields(host, new[] { "kind", "typeName", "acquisitionPolicy", "closePolicy" }, "windowHandle");
            if (YamlText(YamlField(host, "kind")) != "EditorWindow") throw new FormatException("FLOW_YAML_FIXTURE_HOST_KIND");
            foreach (string field in new[] { "sharedStateSchema", "sharedStateDefaults" })
                FlowStepJsonCodec.RequireType(YamlField(value, field), "object");
            var policy = YamlField(value, "lifecyclePolicy");
            FlowFixtureLifecyclePolicy lifecycle = null;
            if (policy != null)
            {
                YamlFields(policy, new[] { "version", "providerId", "acquire", "release" });
                lifecycle = new FlowFixtureLifecyclePolicy((int)YamlInteger(YamlField(policy, "version"), 1, 1),
                    YamlText(YamlField(policy, "providerId")), YamlOperations(YamlField(policy, "acquire")),
                    YamlOperations(YamlField(policy, "release")));
            }
            return new FlowYamlPlanFixtureBinding(YamlText(YamlField(value, "groupId")),
                new FlowFixtureHost(YamlText(YamlField(host, "typeName")), YamlText(YamlField(host, "acquisitionPolicy")),
                    YamlText(YamlField(host, "closePolicy")), YamlField(host, "windowHandle") == null ? null : YamlText(YamlField(host, "windowHandle"))),
                YamlText(YamlField(value, "uiSessionProviderId")), YamlJsonValue(YamlField(value, "sharedStateSchema")),
                YamlJsonValue(YamlField(value, "sharedStateDefaults")),
                YamlInteger(YamlField(value, "acquireMs"), 1, long.MaxValue), YamlInteger(YamlField(value, "releaseMs"), 1, long.MaxValue), lifecycle);
        }
        private static IEnumerable<FlowFixtureOperationTemplate> YamlOperations(XElement value)
        {
            FlowStepJsonCodec.RequireType(value, "array");
            if (value.Elements().Count() > 1024) throw new FormatException("FLOW_YAML_WIRE_OPERATIONS_LIMIT");
            return value.Elements().Select(item => {
                YamlFields(item, new[] { "key", "resource", "operation", "arguments" });
                string resource = YamlText(YamlField(item, "resource")), operation = YamlText(YamlField(item, "operation"));
                if (!Enum.TryParse(resource, false, out FlowNativeResourceKind kind) || kind.ToString() != resource
                    || !Enum.IsDefined(typeof(FlowNativeResourceKind), kind)
                    || !Enum.TryParse(operation, false, out FlowNativeResourceOperation action) || action.ToString() != operation
                    || !Enum.IsDefined(typeof(FlowNativeResourceOperation), action)) throw new FormatException("FLOW_YAML_FIXTURE_OPERATION_ENUM");
                FlowStepJsonCodec.RequireType(YamlField(item, "arguments"), "object");
                return new FlowFixtureOperationTemplate(YamlText(YamlField(item, "key")), kind, action,
                    YamlJsonValue(YamlField(item, "arguments")));
            }).ToArray();
        }
        internal static FlowYamlPlanImportRequest DecodeFlowYamlImportJson(string json)
        {
            var root = FlowYamlJson(json);
            YamlFields(root, new[] { "contract", "sourceFormat", "source" });
            if (YamlText(YamlField(root, "contract")) != FlowYamlImportContract
                || YamlText(YamlField(root, "sourceFormat")) != "native-yaml")
                throw new FormatException("FLOW_YAML_IMPORT_CONTRACT_UNSUPPORTED");
            var source = YamlField(root, "source");
            YamlFields(source, new[] { "rawBase64", "sourcePath", "expectedSha256" });
            return new FlowYamlPlanImportRequest(YamlBytes(YamlField(source, "rawBase64")),
                YamlText(YamlField(source, "sourcePath"), true), YamlHash(YamlField(source, "expectedSha256")));
        }
        private static string DecodeFlowYamlImportCommand(string json)
        {
            var message = FlowYamlJson(json);
            var payload = YamlField(message, "payload");
            YamlFields(payload, new[] { "requestJson" });
            return YamlText(YamlField(payload, "requestJson"));
        }
    }
}
