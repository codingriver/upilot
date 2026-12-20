using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowExecutionService
    {
        // A display/run identity only. Source refresh never synthesizes or validates a plan.
        internal static string RunnerDefaultSelectionId(string caseId, IEnumerable<string> authoredIds)
        {
            string id = "case-default:" + caseId;
            var used = new HashSet<string>(authoredIds ?? Array.Empty<string>(), StringComparer.Ordinal);
            while (used.Contains(id)) id = "_" + id;
            return id;
        }

        // Called on the preparation worker after the user's click, never by the catalog reader.
        // null selections means file scope; explicit defaults are additive to that scope.
        internal static string ProjectRunnerChoices(string json, string[] selections, string[] defaultCaseIds)
        {
            FlowStepJsonCodec.ValidateArtifactJson(json);
            var root = FlowStepJsonCodec.ParseObject(json);
            var suite = FlowSuiteSource.Read(root, out string field);
            if (suite != null) FlowStepJsonCodec.RequireType(suite, "array");
            var rows = suite?.Elements().ToArray() ?? Array.Empty<XElement>();
            bool defaultFile = selections == null && rows.Length == 0;
            if (!defaultFile && (defaultCaseIds == null || defaultCaseIds.Length == 0))
                return SelectFlowValidationRows(json, selections, projectRunnerCases: true);
            var definitions = FlowSchemaApi.Property(root, "caseDefinitions");
            FlowStepJsonCodec.RequireType(definitions, "array");
            var cases = definitions.Elements().Select(item => FlowStepJsonCodec.RequiredString(item, "caseId")).ToArray();
            if (cases.Any(string.IsNullOrWhiteSpace) || cases.Distinct(StringComparer.Ordinal).Count() != cases.Length)
                throw new FlowArgumentValidationException("FLOW_CASE_INVALID", "caseDefinitions", "Case ID 必须非空且唯一。");
            var requested = defaultCaseIds ?? Array.Empty<string>();
            if (requested.Any(id => string.IsNullOrWhiteSpace(id) || !cases.Contains(id, StringComparer.Ordinal))
                || requested.Distinct(StringComparer.Ordinal).Count() != requested.Length)
                throw new FlowArgumentValidationException("FLOW_CASE_NOT_FOUND", "caseDefinitions", "所选 Case 已变更或无效，请刷新后重新选择。");
            var defaults = cases.Where(id => defaultFile || requested.Contains(id, StringComparer.Ordinal)).ToArray();
            var authoredIds = rows.Select(row => FlowStepJsonCodec.RequiredString(row, "selectionId")).ToArray();
            if (authoredIds.Distinct(StringComparer.Ordinal).Count() != authoredIds.Length)
                throw new FlowArgumentValidationException("FLOW_SELECTION_DUPLICATE", field, "Suite 执行项 ID 必须唯一。");
            var ids = defaults.Select(id => RunnerDefaultSelectionId(id, authoredIds)).ToArray();
            if (suite == null)
            {
                FlowStepJsonCodec.SetProperty(root, field, new XElement("root", new XAttribute("type", "array")));
                suite = FlowSchemaApi.Property(root, field);
            }
            for (int index = 0; index < defaults.Length; index++)
                suite.Add(new XElement("item", new XAttribute("type", "object"),
                    new XElement("selectionId", new XAttribute("type", "string"), ids[index]),
                    new XElement("caseId", new XAttribute("type", "string"), defaults[index]),
                    new XElement("subtitle", new XAttribute("type", "string"), "默认参数"),
                    new XElement("inputs", new XAttribute("type", "object"))));
            // Reuse normal selection/group projection and the ordinary compiler and argument validation.
            return SelectFlowValidationRows(FlowStepJsonCodec.WriteJson(root),
                ids.Concat(selections ?? authoredIds).ToArray(), projectRunnerCases: true);
        }

        private static void ProjectRunnerCaseDefinitions(XElement root, XElement rows, XElement map)
        {
            var definitions = FlowSchemaApi.Property(root, "caseDefinitions");
            FlowStepJsonCodec.RequireType(definitions, "array");
            var cases = definitions.Elements().Select((definition, index) => new {
                Definition = definition, Index = index, Id = FlowStepJsonCodec.RequiredString(definition, "caseId")
            }).ToArray();
            if (cases.Select(item => item.Id).Distinct(StringComparer.Ordinal).Count() != cases.Length)
                throw new FlowArgumentValidationException("FLOW_CASE_DUPLICATE", "caseDefinitions", "Case IDs must be unique.");
            var selectedCases = new HashSet<string>(rows.Elements().Select(row => FlowStepJsonCodec.RequiredString(row, "caseId")), StringComparer.Ordinal);
            if (selectedCases.Any(id => !cases.Any(item => item.Id == id)))
                throw new FlowArgumentValidationException("FLOW_CASE_NOT_FOUND", "caseDefinitions", "The selection refers to an unknown Case.");
            var retainedCases = cases.Where(item => selectedCases.Contains(item.Id)).ToArray();
            definitions.ReplaceNodes(retainedCases.Select(item => new XElement(item.Definition)));
            if (map == null) return;

            var locations = map.Elements().Where(item => FlowSchemaApi.Name(item).StartsWith("caseDefinitions[", StringComparison.Ordinal)).ToArray();
            foreach (var location in locations) location.Remove();
            for (int index = 0; index < retainedCases.Length; index++)
            {
                string previous = "caseDefinitions[" + retainedCases[index].Index + "]", next = "caseDefinitions[" + index + "]";
                foreach (var location in locations.Where(item => FlowSchemaApi.Name(item) == previous
                    || FlowSchemaApi.Name(item).StartsWith(previous + ".", StringComparison.Ordinal)))
                    FlowStepJsonCodec.SetProperty(map, next + FlowSchemaApi.Name(location).Substring(previous.Length), new XElement(location));
            }
        }
    }
}
