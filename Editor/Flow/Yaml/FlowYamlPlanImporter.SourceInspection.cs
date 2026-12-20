using System;

namespace CodingRiver.UPilot.Flow.Yaml
{
    public sealed partial class FlowYamlPlanImporter
    {
        /// <summary>Worker-thread source inspection using the exact import parser, including templated native waits.</summary>
        public static TestCaseDefinition InspectSource(FlowYamlImportSource source)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            string text = source.Text();
            return new YamlTestCaseParser().ParseForImport(text, source.SourcePath, new FlowYamlSourceDocument(text), true);
        }
        /// <summary>Pure exact-byte row inspection for capability declarations; no file access or execution.</summary>
        public static System.Collections.Generic.IReadOnlyList<System.Collections.Generic.Dictionary<string, string>> InspectRows(
            FlowYamlImportSource source, FlowYamlExternalDataReceipt externalReceipt = null)
        {
            var definition = InspectSource(source);
            string csv = definition.Data?.FromCsv, json = definition.Data?.FromJson;
            if (string.IsNullOrWhiteSpace(csv) && string.IsNullOrWhiteSpace(json))
                return definition.Data?.Rows ?? new System.Collections.Generic.List<System.Collections.Generic.Dictionary<string, string>>();
            if (externalReceipt == null) throw new ArgumentException("FLOW_YAML_EXTERNAL_RECEIPT_REQUIRED", nameof(externalReceipt));
            bool useCsv = !string.IsNullOrWhiteSpace(csv);
            var frozen = FlowYamlExternalData.Freeze(source.SourcePath, useCsv ? csv : json, useCsv ? "csv" : "json",
                useCsv ? "data.from_csv" : "data.from_json", externalReceipt);
            return FlowYamlExternalData.Rows(frozen, useCsv ? "data.from_csv" : "data.from_json");
        }

    }
}
