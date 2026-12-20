using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using CodingRiver.UPilot.Flow.Core;
using CodingRiver.UPilot.Flow.Yaml;

namespace CodingRiver.UPilot.Flow.Integration
{
    public sealed partial class FlowRegistryIntegration
    {
        private static XElement AggField(XElement value, string name) => FlowJsonSchema.Property(value, name);
        private static string AggText(XElement value) => value?.Value ?? "";
        private static string AggJson(object value) => FlowCanonicalJson.Canonicalize(new FlowYamlCodec().SerializeJsonCompatible(value));
        private static string AggJson(XElement value) => FlowCanonicalJson.Write(value);
        private static Dictionary<string, object> AggMap(params (string Name, object Value)[] fields) =>
            fields.ToDictionary(item => item.Name, item => item.Value, StringComparer.Ordinal);
        private static void AggPut(XElement value, string name, object data) =>
            FlowJsonCodec.SetProperty(value, name, data is string text
                ? new XElement("root", new XAttribute("type", "string"), text)
                : FlowJsonCodec.ParseJson(AggJson(data)));
        private static void AggPutNode(XElement value, string name, XElement data) => FlowJsonCodec.SetProperty(value, name, new XElement(data));
        private static XElement AggArray(IEnumerable<XElement> elements) => new("root", new XAttribute("type", "array"),
            elements.Select(element => new XElement("item", new XAttribute("type", (string)element.Attribute("type")), element.Nodes())));
        private static string AggHash(byte[] bytes)
        {
            using var sha = SHA256.Create();
            return string.Concat(sha.ComputeHash(bytes).Select(value => value.ToString("x2", CultureInfo.InvariantCulture)));
        }
        private static string AggHash(string text) => AggHash(new UTF8Encoding(false, true).GetBytes(text));
        private static bool AggBool(XElement value, string name) => AggField(value, name)?.Value == "true";
        private static long AggLong(XElement value, string name, long fallback = 0) => AggField(value, name) == null ? fallback
            : long.Parse(AggField(value, name).Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        private static Dictionary<string, string> AggStringMap(XElement value) => value == null ? new(StringComparer.Ordinal)
            : value.Elements().ToDictionary(item => FlowJsonSchema.Name(item), item => item.Value, StringComparer.Ordinal);
        private static FlowYamlPlanImportDiagnostic AggDiagnostic(string code, string path, string message, bool error = false, Exception exception = null) =>
            new(code, path, message, error ? "error" : "warning", exception: exception);
        private static string AggContainedPath(string projectRoot, string requested, string fallback)
        {
            string root = Path.GetFullPath(projectRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string path = Path.GetFullPath(Path.IsPathRooted(requested ?? "") ? requested : Path.Combine(root,
                string.IsNullOrWhiteSpace(requested) ? fallback : requested));
            var comparison = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!path.StartsWith(root + Path.DirectorySeparatorChar, comparison))
                throw new ArgumentException("FLOW_YAML_OUTPUT_OUTSIDE_PROJECT");
            return path;
        }
        private static FlowYamlPlanFixtureBinding AggFixture(XElement value)
        {
            if (value == null) return null;
            var host = AggField(value, "host"); var lifecycle = AggField(value, "lifecyclePolicy");
            FlowFixtureOperationTemplate[] Operations(string field) => AggField(lifecycle, field).Elements().Select(item =>
                new FlowFixtureOperationTemplate(AggText(AggField(item, "key")),
                    (FlowNativeResourceKind)Enum.Parse(typeof(FlowNativeResourceKind), AggText(AggField(item, "resource"))),
                    (FlowNativeResourceOperation)Enum.Parse(typeof(FlowNativeResourceOperation), AggText(AggField(item, "operation"))),
                    AggJson(AggField(item, "arguments")))).ToArray();
            return new FlowYamlPlanFixtureBinding(AggText(AggField(value, "groupId")),
                new FlowFixtureHost(AggText(AggField(host, "typeName")), AggText(AggField(host, "acquisitionPolicy")),
                    AggText(AggField(host, "closePolicy")), AggField(host, "windowHandle")?.Value),
                AggText(AggField(value, "uiSessionProviderId")), AggJson(AggField(value, "sharedStateSchema")),
                AggJson(AggField(value, "sharedStateDefaults")), AggLong(value, "acquireMs"), AggLong(value, "releaseMs"),
                lifecycle == null ? null : new FlowFixtureLifecyclePolicy((int)AggLong(lifecycle, "version"),
                    AggText(AggField(lifecycle, "providerId")), Operations("acquire"), Operations("release")));
        }
    }
}
