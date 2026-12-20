using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowExecutionService
    {
        /// <summary>Rereads and validates selected sources, then freezes one plan for the existing executor.</summary>
        public static async Task<FlowSourceValidationResult> ValidateFlowSourceSetAsync(FlowSourceValidationRequest[] requests,
            CancellationToken cancellationToken = default)
        {
            RequireMainThread();
            if (requests == null || requests.Length == 0 || requests.Length > 1000)
                throw new ArgumentException("Select between 1 and 1000 Flow source files.", nameof(requests));
            var frozen = requests.Select(request => request == null ? throw new ArgumentException("A source request is required.")
                : new FlowSourceValidationRequest { sourcePath = request.sourcePath, sourceText = request.sourceText,
                    sourceFormat = request.sourceFormat, selectionIds = request.selectionIds == null ? null : (string[])request.selectionIds.Clone() }).ToArray();
            var sources = new List<FlowSourceValidationResult>();
            foreach (var request in frozen)
            {
                cancellationToken.ThrowIfCancellationRequested();
                sources.Add(await ValidateFlowSourceAsync(request, cancellationToken));
                await Task.Yield();
            }
            return await ValidateFlowSourceResultsAsync(sources, cancellationToken);
        }

        // All inputs have been frozen and validated by the original source boundaries. Never invokes a factory.
        internal static async Task<FlowSourceValidationResult> ValidateFlowSourceResultsAsync(
            IReadOnlyList<FlowSourceValidationResult> sources, CancellationToken cancellationToken)
        {
            RequireMainThread();
            if (sources == null || sources.Count == 0 || sources.Count > 1000)
                throw new ArgumentException("Select between 1 and 1000 Flow sources.", nameof(sources));
            var failures = sources.Where(source => !source.ok).SelectMany(source => source.diagnostics).ToArray();
            if (sources.Any(source => !source.ok)) return new FlowSourceValidationResult { sourcePath = "所选 Flow 来源", diagnostics = failures };
            if (sources.Count == 1) return sources[0];
            try
            {
                string merged = await FlowYamlReadOnWorker(() => ComposeFlowSourceSet(sources, cancellationToken), cancellationToken);
                return await ValidatePreparedFlowSourceAsync(merged, "所选 Flow 来源", null, null, cancellationToken);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception error)
            {
                Logger.ReportFailure("FLOW", "Selected Flow sources could not be composed.", error, terminal: true);
                return new FlowSourceValidationResult { sourcePath = "所选 Flow 文件", diagnostics = new[] {
                    new FlowSourceDiagnostic { code = error is FlowArgumentValidationException field ? field.Code : "FLOW_SOURCE_SET_INVALID",
                        path = error is FlowArgumentValidationException argument ? argument.FieldPath : "$", stage = "definition",
                        severity = "error", message = error.Message } } };
            }
        }

        private static string ComposeFlowSourceSet(IReadOnlyList<FlowSourceValidationResult> sources, CancellationToken token)
        {
            XElement Field(XElement value, string name) => FlowSchemaApi.Property(value, name);
            string Text(XElement value, string name) => Field(value, name)?.Value;
            void Put(XElement value, string name, XElement item) => FlowStepJsonCodec.SetProperty(value, name, item);
            XElement String(string value) => new XElement("root", new XAttribute("type", "string"), value);
            XElement Array(IEnumerable<XElement> values) => new XElement("root", new XAttribute("type", "array"),
                values.Select(value => { var copy = new XElement(value); copy.Name = "item"; copy.Attribute("item")?.Remove(); return copy; }));
            XElement Object() => FlowStepJsonCodec.ParseObject("{}");
            XElement Canonical(XElement value)
            {
                var copy = new XElement(value);
                if ((string)copy.Attribute("type") == "object")
                    copy.ReplaceNodes(copy.Elements().OrderBy(item => (string)item.Attribute("item") ?? item.Name.LocalName, StringComparer.Ordinal).Select(Canonical).ToArray());
                else if ((string)copy.Attribute("type") == "array") copy.ReplaceNodes(copy.Elements().Select(Canonical).ToArray());
                return copy;
            }
            var merged = FlowStepJsonCodec.ParseObject("{\"format\":\"upilot.flow\",\"schemaVersion\":2,\"name\":\"Flow Runner selection\"}");
            var definitions = new List<XElement>(); var selection = new List<XElement>(); var fixtures = new List<XElement>();
            var sourceGroups = new List<XElement>(); var map = Object();
            var allowedModes = new HashSet<string>(new[] { "EditMode", "PlayMode", "Paused" }, StringComparer.Ordinal);
            XElement policy = null, policyOptions = null;
            bool? continueOnFailure = null, hasPolicy = null, skipIntermediateFinally = null;
            long budget = 0, sourceCharacters = 0;
            for (int index = 0; index < sources.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                var source = sources[index]; sourceCharacters = checked(sourceCharacters + Encoding.UTF8.GetByteCount(source.authoredPlanJson));
                if (sourceCharacters > 4 * 1024 * 1024)
                    throw new FlowArgumentValidationException("FLOW_SOURCE_SET_LIMIT", "$", "所选用例展开后超过 4 MiB，请分批运行。");
                var root = FlowStepJsonCodec.ParseObject(source.authoredPlanJson);
                string prefix = "file" + index.ToString("D4", CultureInfo.InvariantCulture) + "_";
                int caseOffset = definitions.Count, rowOffset = selection.Count, fixtureOffset = fixtures.Count, groupOffset = sourceGroups.Count;
                bool skip = FlowSuiteSource.ReadSkipIntermediateFinally(root);
                if (skipIntermediateFinally.HasValue && skipIntermediateFinally.Value != skip)
                    throw new FlowArgumentValidationException("FLOW_SOURCE_SET_POLICY_CONFLICT", "suite.skipIntermediateFinally",
                        "合并为单个 Suite 的来源必须使用相同的收尾策略。");
                skipIntermediateFinally = skip;
                bool failPolicy = Field(root, "continueOnCaseFailure") == null || Text(root, "continueOnCaseFailure") == "true";
                if (continueOnFailure.HasValue && continueOnFailure.Value != failPolicy)
                    throw new FlowArgumentValidationException("FLOW_SOURCE_SET_POLICY_CONFLICT", "continueOnCaseFailure",
                        "所选文件的失败后继续策略不一致，请分别运行或统一声明。");
                continueOnFailure = failPolicy;
                budget = checked(budget + long.Parse(Text(Field(root, "budget"), "totalMs"), CultureInfo.InvariantCulture));
                var modes = Field(Field(root, "requirements"), "editorModes");
                if (modes != null) allowedModes.IntersectWith(modes.Elements().Select(item => item.Value));

                void Rename(XElement value, string field)
                { if (Field(value, field) != null) Put(value, field, String(prefix + Text(value, field))); }
                void Operand(XElement value)
                {
                    if (value == null) return;
                    if (Field(value, "output") != null) Rename(Field(value, "output"), "nodeId");
                }
                void Predicate(XElement value)
                {
                    if (value == null) return;
                    switch (Text(value, "op"))
                    {
                        case "and": case "or": foreach (var item in Field(value, "args").Elements()) Predicate(item); break;
                        case "not": Predicate(Field(value, "arg")); break;
                        default: Operand(Field(value, "left")); Operand(Field(value, "right")); break;
                    }
                }
                void Node(XElement value)
                {
                    if (value == null) return;
                    Rename(value, "nodeId");
                    switch (Text(value, "kind"))
                    {
                        case "Sequence": foreach (var child in Field(value, "children").Elements()) Node(child); break;
                        case "If": Predicate(Field(value, "predicate")); Node(Field(value, "then")); Node(Field(value, "else")); break;
                        case "BoundedLoop": Predicate(Field(value, "predicate")); Node(Field(value, "probe")); Node(Field(value, "body")); break;
                        case "Action": foreach (var item in Field(value, "bindings")?.Elements() ?? Enumerable.Empty<XElement>()) Operand(item); break;
                    }
                }
                var sourceCases = Field(root, "caseDefinitions").Elements().ToArray();
                var oldCaseIds = sourceCases.Select(item => Text(item, "caseId")).ToArray();
                foreach (var definition in sourceCases)
                {
                    Rename(definition, "caseId"); Node(Field(definition, "normal")); Node(Field(definition, "finally"));
                    foreach (var rule in Field(definition, "logPolicy")?.Elements() ?? Enumerable.Empty<XElement>())
                        if (Field(rule, "nodeIds") != null)
                            Put(rule, "nodeIds", Array(Field(rule, "nodeIds").Elements().Select(item => String(prefix + item.Value))));
                    definitions.Add(definition);
                }
                var authoredSuite = FlowSuiteSource.Read(root, out var authoredRows, required: true);
                foreach (var row in authoredSuite.Elements())
                { Rename(row, "selectionId"); Rename(row, "caseId"); selection.Add(row); }
                foreach (var group in Field(root, "fixtureGroups")?.Elements() ?? Enumerable.Empty<XElement>())
                {
                    Rename(group, "groupId");
                    Put(group, "selectionIds", Array(Field(group, "selectionIds").Elements().Select(item => String(prefix + item.Value))));
                    fixtures.Add(group);
                }
                var sourcePolicy = Field(root, "executionPolicy");
                if (hasPolicy.HasValue && hasPolicy.Value != (sourcePolicy != null))
                    throw new FlowArgumentValidationException("FLOW_SOURCE_SET_POLICY_CONFLICT", "executionPolicy",
                        "所选文件的执行策略不同，请分别运行或统一声明。");
                hasPolicy = sourcePolicy != null;
                if (sourcePolicy != null)
                {
                    var comparable = new XElement(sourcePolicy); Field(comparable, "sourceGroups")?.Remove();
                    if (policyOptions != null && !XNode.DeepEquals(Canonical(policyOptions), Canonical(comparable)))
                        throw new FlowArgumentValidationException("FLOW_SOURCE_SET_POLICY_CONFLICT", "executionPolicy",
                            "所选文件的运行选项或项目配置身份不同，请分别运行或统一声明。");
                    policyOptions = comparable; policy = new XElement(sourcePolicy);
                    foreach (var group in Field(sourcePolicy, "sourceGroups").Elements())
                    {
                        Rename(group, "sourceId");
                        Put(group, "selectionIds", Array(Field(group, "selectionIds").Elements().Select(item => String(prefix + item.Value))));
                        sourceGroups.Add(group);
                    }
                }
                string Remap(string key)
                {
                    key = FlowSuiteSource.CanonicalRowPath(key, authoredRows);
                    foreach (var item in new[] { ("caseDefinitions", caseOffset), ("selection", rowOffset),
                        ("fixtureGroups", fixtureOffset), ("executionPolicy.sourceGroups", groupOffset) })
                    {
                        string start = item.Item1 + "[";
                        if (!key.StartsWith(start, StringComparison.Ordinal)) continue;
                        int end = key.IndexOf(']', start.Length);
                        if (end > 0 && int.TryParse(key.Substring(start.Length, end - start.Length), out int old))
                            return start + (old + item.Item2).ToString(CultureInfo.InvariantCulture) + key.Substring(end);
                    }
                    foreach (string id in oldCaseIds)
                        if (key == id || key.StartsWith(id + ".", StringComparison.Ordinal)) return prefix + key;
                    return null;
                }
                foreach (var location in Field(root, "sourceMap")?.Elements() ?? Enumerable.Empty<XElement>())
                {
                    string key = Remap((string)location.Attribute("item") ?? location.Name.LocalName);
                    if (key != null) Put(map, key, new XElement(location));
                }
                for (int item = 0; item < sourceCases.Length; item++)
                {
                    string key = "caseDefinitions[" + (caseOffset + item).ToString(CultureInfo.InvariantCulture) + "]";
                    if (Field(map, key) == null) { var location = Object(); Put(location, "sourcePath", String(source.sourcePath)); Put(map, key, location); }
                }
                for (int item = rowOffset; item < selection.Count; item++)
                {
                    string key = "selection[" + item.ToString(CultureInfo.InvariantCulture) + "]";
                    if (Field(map, key) == null) { var location = Object(); Put(location, "sourcePath", String(source.sourcePath)); Put(map, key, location); }
                }
            }
            if (allowedModes.Count == 0) throw new FlowArgumentValidationException("FLOW_SOURCE_SET_MODE_CONFLICT",
                "requirements.editorModes", "所选文件没有共同允许的起始 Editor 模式，请分别运行。");
            Put(merged, "caseDefinitions", Array(definitions));
            if (skipIntermediateFinally == true)
            {
                var suite = FlowStepJsonCodec.ParseObject("{\"skipIntermediateFinally\":true}");
                Put(suite, "items", Array(selection));
                Put(merged, "suite", suite);
            }
            else Put(merged, "selection", Array(selection));
            if (fixtures.Count > 0) Put(merged, "fixtureGroups", Array(fixtures));
            if (policy != null) { Put(policy, "sourceGroups", Array(sourceGroups)); Put(merged, "executionPolicy", policy); }
            Put(merged, "sourceMap", map);
            var requirements = Object(); Put(requirements, "editorModes", Array(allowedModes.OrderBy(mode => mode, StringComparer.Ordinal).Select(String)));
            Put(merged, "requirements", requirements);
            Put(merged, "continueOnCaseFailure", new XElement("root", new XAttribute("type", "boolean"), continueOnFailure == true ? "true" : "false"));
            Put(merged, "budget", FlowStepJsonCodec.ParseObject("{\"totalMs\":" + budget.ToString(CultureInfo.InvariantCulture) + "}"));
            return FlowStepJsonCodec.WriteJson(merged);
        }
    }
}
