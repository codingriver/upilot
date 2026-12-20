using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using CodingRiver.UPilot.Flow.Yaml;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowExecutionService
    {
        // Preview reads syntax and authored labels only: no registry, compiler, parameter callback,
        // external data, fixture preparation or executable plan is involved.
        internal static Task<FlowSourcePreview> ReadFlowSourcePreviewAsync(string path, CancellationToken token)
        {
            RequireMainThread();
            string project = Path.GetFullPath(Path.Combine(UnityEngine.Application.dataPath, ".."));
            var sourcePaths = FlowSourcePaths.Capture();
            return Task.Run(() => ReadFlowSourcePreview(project, path, token, sourcePaths), token);
        }

        internal static FlowSourcePreview ReadFlowSourcePreview(string project, string path, CancellationToken token, FlowSourcePaths sourcePaths = null)
        {
            token.ThrowIfCancellationRequested();
            bool yaml = path.EndsWith(".flow.yaml", StringComparison.OrdinalIgnoreCase);
            var source = ReadFlowValidationSource(new FlowSourceValidationRequest { sourcePath = path, sourceFormat = yaml ? "yaml" : "json" }, project, computeHash: false, sourcePaths: sourcePaths);
            string json = yaml ? FlowPlanSourceReader.ReadPreviewJson(source.Bytes, source.Path)
                : new UTF8Encoding(false, true).GetString(source.Bytes).TrimStart('\uFEFF');
            return DescribeFlowSourcePreview(json, yaml, token);
        }

        internal static FlowSourcePreview DescribeFlowSourcePreview(string json, bool yaml, CancellationToken token)
        {
            var root = FlowStepJsonCodec.ParseJson(json);
            string Text(XElement item, string name) => FlowSchemaApi.Property(item, name)?.Value ?? "";
            string Subtitle(XElement item) => (string)FlowSchemaApi.Property(item, "subtitle")?.Attribute("type") == "string"
                ? Text(item, "subtitle").Trim() : "";
            string Json(XElement value) => value == null ? "{}" : FlowStepJsonCodec.WriteJson(value);
            IEnumerable<XElement> Items(XElement value) => value == null ? Enumerable.Empty<XElement>()
                : (string)value.Attribute("type") == "array" ? value.Elements() : new[] { value };
            var result = new FlowSourcePreview { rawJson = json };
            var cases = new List<FlowSourcePreviewCase>();
            var steps = new List<FlowSourcePreviewStep>();
            var sourceMap = FlowSchemaApi.Property(root, "sourceMap");
            var definitions = FlowSchemaApi.Property(root, "caseDefinitions");
            if (definitions != null)
            {
                var authored = Items(definitions).ToArray();
                var counts = authored.GroupBy(value => Text(value, "caseId"), StringComparer.Ordinal)
                    .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
                int index = 0;
                foreach (var definition in authored)
                {
                    string id = Text(definition, "caseId");
                    var item = new FlowSourcePreviewCase { caseId = id, title = string.IsNullOrEmpty(id) ? "未命名用例 " + (index + 1) : id,
                        subtitle = Subtitle(definition),
                        key = !string.IsNullOrWhiteSpace(id) && counts[id] == 1
                            ? "case:" + id : "caseDefinitions[" + index + "]",
                        parameterDefaultsJson = Json(FlowSchemaApi.Property(definition, "parameterDefaults")) };
                    if (item.subtitle.Length > 0) item.title = item.subtitle;
                    cases.Add(item);
                    if (!result.parameterDefaults.ContainsKey(id)) result.parameterDefaults[id] = item.parameterDefaultsJson;
                    foreach (string phase in new[] { "normal", "finally" })
                        AppendPreviewSteps(FlowSchemaApi.Property(definition, phase), item, phase,
                            "caseDefinitions[" + index + "]." + phase, steps, sourceMap, token);
                    index++;
                }
            }
            else if (yaml && FlowSchemaApi.Property(root, "steps") != null)
            {
                string name = Text(root, "name");
                var definition = new FlowSourcePreviewCase { caseId = name, key = "case:" + name,
                    title = Subtitle(root) != "" ? Subtitle(root) : string.IsNullOrEmpty(name) ? "未命名用例" : name,
                    subtitle = Subtitle(root), parameterDefaultsJson = "{}" };
                cases.Add(definition);
                result.conciseYaml = true;
                AppendPreviewSteps(FlowSchemaApi.Property(root, "steps"), definition, "normal", "$.steps", steps, sourceMap, token);
                foreach (string phase in new[] { "setup", "teardown" })
                {
                    var nodes = FlowSchemaApi.Property(FlowSchemaApi.Property(root, "fixture"), phase);
                    int index = 0;
                    foreach (var node in Items(nodes))
                        AppendPreviewSteps(node, definition, phase, "fixture." + phase + "[" + index++ + "]", steps, sourceMap, token);
                }
            }
            var rows = Items(FlowSuiteSource.Read(root, out var suiteField, out var suiteGroup)).ToArray();
            var selections = new List<FlowSourceSelectionSummary>();
            var selectionCounts = rows.GroupBy(value => Text(value, "selectionId"), StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
            var reservedKeys = new HashSet<string>(cases.Select(item => item.key)
                .Concat(Enumerable.Range(0, rows.Length).Select(index => "selectionCase[" + index + "]"))
                .Concat(new[] { "", "preview", "validation" }), StringComparer.Ordinal);
            var usedKeys = new HashSet<string>(rows.Select(value => Text(value, "selectionId")).Concat(reservedKeys), StringComparer.Ordinal);
            var byCaseId = cases.GroupBy(item => item.caseId, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
            for (int index = 0; index < rows.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                string id = Text(rows[index], "selectionId"), caseId = Text(rows[index], "caseId");
                byCaseId.TryGetValue(caseId, out var definition);
                if (definition == null)
                {
                    definition = new FlowSourcePreviewCase { caseId = caseId, key = "selectionCase[" + index + "]",
                        title = string.IsNullOrEmpty(caseId) ? "未指定用例" : caseId, parameterDefaultsJson = "{}" };
                    cases.Add(definition);
                    byCaseId.Add(caseId, definition);
                    reservedKeys.Add(definition.key); usedKeys.Add(definition.key);
                }
                string catalogKey = id;
                if (string.IsNullOrWhiteSpace(id) || selectionCounts[id] != 1 || reservedKeys.Contains(id))
                {
                    catalogKey = "selection[" + index + "]";
                    while (!usedKeys.Add(catalogKey)) catalogKey = "_" + catalogKey;
                }
                selections.Add(new FlowSourceSelectionSummary { sourceIndex = index, selectionId = id, caseId = caseId,
                    tier = FlowSuiteSource.ReadTier(rows[index], suiteField + "[" + index + "]"), subtitle = Subtitle(rows[index]),
                    inputsJson = Json(FlowSchemaApi.Property(rows[index], "inputs")), caseKey = definition.key,
                    catalogKey = catalogKey });
            }
            result.document = new FlowSourceDocumentSummary { name = Text(root, "name"),
                subtitle = Subtitle(root), suiteGroup = suiteGroup, cases = cases.ToArray(),
                caseIds = cases.Select(item => item.caseId).ToArray(), selection = selections.ToArray() };
            result.cases = cases.ToArray();
            result.steps = steps.ToArray();
            return result;
        }

        private static void AppendPreviewSteps(XElement sourceNode, FlowSourcePreviewCase ownerCase, string phaseName, string sourceLocation,
            List<FlowSourcePreviewStep> steps, XElement sourceMap, CancellationToken token)
        {
            string Text(XElement item, string name) => FlowSchemaApi.Property(item, name)?.Value ?? "";
            string Json(XElement value) => value == null ? "{}" : FlowStepJsonCodec.WriteJson(value);
            string Arguments(XElement node)
            {
                var explicitArgs = FlowSchemaApi.Property(node, "arguments") ?? FlowSchemaApi.Property(node, "args");
                if (explicitArgs != null || FlowSchemaApi.Property(node, "action") == null) return Json(explicitArgs);
                // Concise YAML authors business fields directly on the action. Retain those raw
                // values without importing, binding, or guessing their effective runtime parameters.
                var raw = new XElement(node);
                foreach (string metadata in new[] { "name", "action", "timeout", "if", "repeat_while" })
                    FlowSchemaApi.Property(raw, metadata)?.Remove();
                return Json(raw);
            }
            void Visit(XElement node, FlowSourcePreviewCase definition, string phase, string location, int depth, bool emit = true, string parentLocation = "")
            {
                token.ThrowIfCancellationRequested();
                if (node == null) return;
                if (depth > 64 || steps.Count >= 100000) throw new FormatException("FLOW_PREVIEW_STRUCTURE_LIMIT");
                if ((string)node.Attribute("type") == "array")
                {
                    int index = 0;
                    foreach (var item in node.Elements()) Visit(item, definition, phase, location + "[" + index++ + "]", depth, parentLocation: parentLocation);
                    return;
                }
                string step = Text(node, "stepId");
                if (step == "") step = Text(node, "action");
                string kind = Text(node, "kind");
                if (kind == "" && FlowSchemaApi.Property(node, "repeat_while") != null) kind = "repeat_while";
                if (kind == "" && FlowSchemaApi.Property(node, "if") != null) kind = "if";
                if (emit)
                    steps.Add(new FlowSourcePreviewStep { caseId = definition.caseId, caseKey = definition.key,
                        phase = phase, nodeId = Text(node, "nodeId"),
                        sourcePath = Text(FlowSchemaApi.Property(sourceMap, Text(node, "nodeId")), "sourcePath"),
                        stepGroupPath = kind == "StepGroup" ? Text(node, "path") : "",
                        parentLocation = parentLocation, prepare = Text(node, "prepare"), onMatchStartAt = Text(node, "onMatchStartAt"),
                        stepId = step, location = location, timeout = Text(node, "timeoutMs") is string value && value != "" ? value + " ms" : Text(node, "timeout"),
                        arguments = Arguments(node),
                        bindings = Json(FlowSchemaApi.Property(node, "bindings")), kind = kind, depth = depth,
                        title = step != "" ? step : kind != "" && kind != "Action" ? kind : "未填写 Step" });
                foreach (string group in new[] { "children", "steps", "then", "else", "probe", "body", "repeat_while" })
                {
                    var child = FlowSchemaApi.Property(node, group);
                    if ((string)child?.Attribute("type") == "array")
                    { int index = 0; foreach (var item in child.Elements()) Visit(item, definition, phase, location + "." + group + "[" + index++ + "]", depth + 1, parentLocation: emit ? location : parentLocation); }
                    else if (child != null) Visit(child, definition, phase, location + "." + group, depth + 1, group != "repeat_while", emit ? location : parentLocation);
                }
            }

            Visit(sourceNode, ownerCase, phaseName, sourceLocation, 0);
        }

        internal static Task<(string Path, FlowSourcePreviewStep[] Steps)> ReadStepGroupPreviewAsync(string path, CancellationToken token)
        {
            RequireMainThread();
            string project = Path.GetFullPath(Path.Combine(UnityEngine.Application.dataPath, ".."));
            var sourcePaths = FlowSourcePaths.Capture();
            return Task.Run(() => ReadStepGroupPreview(project, path, token, sourcePaths), token);
        }

        internal static (string Path, FlowSourcePreviewStep[] Steps) ReadStepGroupPreview(string project, string path,
            CancellationToken token, FlowSourcePaths sourcePaths = null)
        {
            var expander = new FlowStepGroupExpander(project, token, null, sourcePaths == null ? null : sourcePaths.Resolve);
            var definition = expander.ReadPreviewSteps(path);
            var steps = new List<FlowSourcePreviewStep>();
            AppendPreviewSteps(definition.Steps, new FlowSourcePreviewCase(), "", "$.steps", steps, null, token);
            return (definition.Path, steps.ToArray());
        }

        internal static FlowSourceCatalogFile PresentationFile(string path, FlowSourcePreview preview) => new() {
            sourcePath = path, sourceFormat = path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? "json" : "yaml",
            unvalidated = true, preview = preview,
            selection = (preview.document?.selection ?? Array.Empty<FlowSourceSelectionSummary>())
                .Select(row => new FlowSourceSelectionStatus { selection = row }).ToArray()
        };

        private static async Task<FlowSourceCatalogFile> InspectFlowSourcePreviewAsync(string path, CancellationToken token) =>
            PresentationFile(path, await ReadFlowSourcePreviewAsync(path, token));

    }
}
