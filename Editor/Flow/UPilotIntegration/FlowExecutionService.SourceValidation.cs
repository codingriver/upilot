using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using CodingRiver.UPilot.Flow.Yaml;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowExecutionService
    {
        private const int FlowSourceMaximumBytes = 4 * 1024 * 1024;

        /// <summary>Read-only source validation. Must enter on Unity's main thread; never starts a run.</summary>
        public static Task<FlowSourceValidationResult> ValidateFlowSourceAsync(FlowSourceValidationRequest request,
            CancellationToken cancellationToken = default)
        {
            RequireMainThread();
            if (SynchronizationContext.Current == null)
                throw new InvalidOperationException("FLOW_SOURCE_UNITY_SYNCHRONIZATION_CONTEXT_REQUIRED");
            Task OnMainThread(Action action, CancellationToken token)
            { RequireMainThread(); token.ThrowIfCancellationRequested(); action(); return Task.CompletedTask; }
            return ValidateJournaledSourceAsync(request, OnMainThread, cancellationToken);
        }

        private static async Task<FlowSourceValidationResult> ValidateJournaledSourceAsync(FlowSourceValidationRequest request,
            Func<Action, CancellationToken, Task> onMainThread, CancellationToken cancellationToken)
        {
            string journalId = "flow-source-" + Guid.NewGuid().ToString("N");
            FlowJournal.Record(journalId, "validation.started", "来源=" + request?.sourcePath + "；仅校验，不执行");
            try
            {
                var result = await ValidateFlowSourceWithBudgetAsync(request, onMainThread, cancellationToken);
                FlowJournal.Validation(journalId, result);
                return result;
            }
            catch (OperationCanceledException) { FlowJournal.Record(journalId, "validation.canceled", "原校验已取消"); throw; }
            catch (Exception error) { FlowJournal.Record(journalId, "validation.exception", error.ToString(), "EXCEPTION"); throw; }
        }

        private static async Task<FlowSourceValidationResult> ValidateFlowSourceAsyncCore(FlowSourceValidationRequest request,
            Func<Action, CancellationToken, Task> onMainThread, CancellationToken token, Action<string> capturePreparedSource = null,
            FlowRunnerExecutionPolicy runnerPolicy = null, FrozenFlowSource frozenSource = null, Action<string> progress = null)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            // Snapshot before the first suspension; JsonUtility does not preserve omitted arrays.
            var frozen = new FlowSourceValidationRequest { sourceFormat = request.sourceFormat, sourcePath = request.sourcePath,
                sourceText = request.sourceText, selectionIds = request.selectionIds == null ? null : (string[])request.selectionIds.Clone() };
            var result = new FlowSourceValidationResult { sourcePath = frozen.sourcePath ?? "<inline>" };
            string projectRoot = null;
            FlowSourcePaths sourcePaths = null;
            IFlowStepRegistry registry = null;
            IFlowYamlPlanImportService importer = null;
            IFlowPlanCompilerService compiler = null;
            string stage = "source";
            string authored = null;
            try
            {
                await onMainThread(() => {
                    projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
                    sourcePaths = FlowSourcePaths.Capture();
                    registry = Registry.CoreRegistry;
                    importer = FlowServiceBinding.RequireService<IFlowYamlPlanImportService>();
                    compiler = FlowServiceBinding.RequireService<IFlowPlanCompilerService>();
                }, token);
                var source = frozenSource ?? await FlowYamlReadOnWorker(() => ReadFlowValidationSource(frozen, projectRoot, sourcePaths: sourcePaths), token);
                result.sourcePath = source.Path; result.sourceSha256 = source.Hash;
                stage = "syntax";
                if (frozen.sourceFormat == "yaml")
                {
                    FlowPlanRequest preparedRequest;
                    IReadOnlyList<FlowYamlPlanImportDiagnostic> diagnostics = null;
                    if (await FlowYamlReadOnWorker(() => FlowPlanSourceReader.IsNativePlan(source.Bytes), token))
                    {
                        var prepared = await FlowYamlReadOnWorker(() => importer.Prepare(new FlowYamlPlanImportRequest(
                            source.Bytes, source.Path, source.Hash, projectRoot, sourcePaths.Resolve), registry), token);
                        preparedRequest = prepared.Request;
                        if (!prepared.CanCompile)
                            await onMainThread(() => diagnostics = prepared.Compile(compiler, new FlowUnityV2PlanValidationHost()).Diagnostics, token);
                    }
                    else
                    {
                        progress?.Invoke("加载依赖");
                        IFlowYamlAggregatePlanImportService aggregate = null;
                        await onMainThread(() => aggregate = FlowServiceBinding.RequireService<IFlowYamlAggregatePlanImportService>(), token);
                        var sources = await FlowYamlReadOnWorker(() => aggregate.PrepareSources(new FlowYamlAggregatePlanImportRequest(
                            new[] { new FlowYamlAggregateSource(source.Bytes,
                                source.Path == "<inline>" ? source.Path : sourcePaths.Resolve(source.Path), source.Hash) },
                            runnerPolicy?.YamlOptionsJson() ?? "{\"configurationPolicy\":\"project-defaults\",\"runOptions\":{},\"selection\":{\"batchSize\":0,\"batchOffset\":0,\"totalAll\":1,\"selectedCount\":1,\"hasMore\":false,\"nextOffset\":1}}",
                            projectRoot), token), token);
                        string configuration = null;
                        progress?.Invoke("捕获配置");
                        await onMainThread(() => configuration = sources.CaptureConfiguration(), token);
                        var prepared = await FlowYamlReadOnWorker(() => sources.Prepare(
                            runnerPolicy?.FreezeConfiguration(configuration) ?? configuration, registry, token), token);
                        result.sourceDataSha256 = (prepared as IFlowYamlPreparedDataEvidence)?.FrozenDataSha256.SingleOrDefault();
                        preparedRequest = prepared.Request;
                        if (!prepared.CanCompile)
                            await onMainThread(() => diagnostics = prepared.Compile(compiler, new FlowUnityV2PlanValidationHost()).Diagnostics, token);
                    }
                    if (diagnostics != null)
                    {
                        await onMainThread(() => {
                            result.diagnostics = diagnostics.Select(d => new FlowSourceDiagnostic {
                                code = d.Code, path = d.Path, message = d.Message, severity = d.Severity,
                                stage = "syntax", sourcePath = source.Path, line = d.Line, column = d.Column
                            }).ToArray();
                            foreach (var diagnostic in diagnostics.Where(d => d.Severity == "error"))
                                Logger.ReportFailure("FLOW", "Source validation: " + diagnostic.Code + " at " + source.Path,
                                    diagnostic.Exception, terminal: true);
                        }, token);
                        return result;
                    }
                    authored = preparedRequest.Json;
                }
                else authored = new UTF8Encoding(false, true).GetString(source.Bytes).TrimStart('\uFEFF');
                authored = await FlowYamlReadOnWorker(() => new FlowStepGroupExpander(projectRoot, token, registry, sourcePaths.Resolve).Expand(authored), token);
                if (frozenSource != null)
                    authored = await FlowYamlReadOnWorker(() => AddRunnerSourceLocations(authored, source.Path), token);
                result.document = await FlowYamlReadOnWorker(() => DescribeFlowSourceDocument(authored), token);
                capturePreparedSource?.Invoke(authored);
                if (runnerPolicy != null) authored = await FlowYamlReadOnWorker(() => runnerPolicy.Apply(authored), token);
                authored = await FlowYamlReadOnWorker(() => SelectFlowValidationRows(authored, frozen.selectionIds), token);
                stage = "definition";
                progress?.Invoke("校验参数与编译计划");
                await onMainThread(() => {
                    var validation = ValidateFlowPlan(authored, registry, out var compiledPlan);
                    result.compiledPlan = compiledPlan;
                    AttachFlowSourceLocations(validation, authored, source.Path);
                    result.ok = validation.ok; result.argumentsComplete = validation.ok && validation.argumentsComplete;
                    result.executionSupported = validation.executionSupported;
                    result.executionRejectionCode = validation.executionRejectionCode;
                    result.diagnostics = validation.diagnostics; result.deferredChecks = validation.deferredChecks;
                    result.planHash = validation.planHash; result.hashFormat = validation.hashFormat;
                    result.authoredPlanJson = validation.ok ? authored : "";
                }, token);
                return result;
            }
            catch (OperationCanceledException) { throw; }
            catch (UPilotBridge.CommandObservationRejectedException) { throw; }
            catch (Exception error)
            {
                string code = error is FlowArgumentValidationException rejection ? rejection.Code
                    : error is FormatException ? "FLOW_SOURCE_SYNTAX_INVALID" : "FLOW_SOURCE_VALIDATION_FAILED";
                result.diagnostics = new[] { new FlowSourceDiagnostic { code = code,
                    path = error is FlowArgumentValidationException field ? field.FieldPath : "$",
                    message = error is FormatException ? error.Message : "Source validation could not be completed (" + error.GetType().Name + ").",
                    severity = "error", stage = error is FlowArgumentValidationException && stage == "syntax" ? "definition" : stage,
                    sourcePath = result.sourcePath } };
                if (authored != null) AttachFlowSourceLocations(result.diagnostics, authored, result.sourcePath);
                await onMainThread(() => Logger.ReportFailure("FLOW", "Source validation failed: " + code
                    + " at " + result.sourcePath, error, terminal: true), token);
                return result;
            }
        }

        private sealed class FrozenFlowSource { internal byte[] Bytes; internal string Path, Hash; }

        // Describes authored rows before semantic validation, so invalid files remain inspectable.
        // The compiler remains the only authority for document/parameter validity.
        private static FlowSourceDocumentSummary DescribeFlowSourceDocument(string json)
        {
            FlowStepJsonCodec.ValidateArtifactJson(json);
            var root = FlowStepJsonCodec.ParseObject(json);
            string Text(XElement value, string field)
            {
                var item = FlowSchemaApi.Property(value, field);
                return (string)item?.Attribute("type") == "string" ? item.Value : "";
            }
            var cases = FlowSchemaApi.Property(root, "caseDefinitions");
            var rows = FlowSuiteSource.Read(root, out var suiteField, out var suiteGroup);
            return new FlowSourceDocumentSummary {
                suiteGroup = suiteGroup,
                name = Text(root, "name"),
                subtitle = Text(root, "subtitle").Trim(),
                cases = (string)cases?.Attribute("type") == "array" ? cases.Elements().Select(item => new FlowSourcePreviewCase {
                    caseId = Text(item, "caseId"), key = "case:" + Text(item, "caseId"), subtitle = Text(item, "subtitle").Trim(),
                    title = string.IsNullOrWhiteSpace(Text(item, "subtitle")) ? Text(item, "caseId") : Text(item, "subtitle").Trim()
                }).ToArray() : Array.Empty<FlowSourcePreviewCase>(),
                caseIds = (string)cases?.Attribute("type") == "array"
                    ? cases.Elements().Select(item => Text(item, "caseId")).ToArray() : Array.Empty<string>(),
                selection = (string)rows?.Attribute("type") == "array" ? rows.Elements().Select((item, index) =>
                    new FlowSourceSelectionSummary { selectionId = Text(item, "selectionId"), caseId = Text(item, "caseId"),
                        tier = FlowSuiteSource.ReadTier(item, suiteField + "[" + index + "]"), subtitle = Text(item, "subtitle").Trim(),
                        sourceIndex = index, inputsJson = FlowSchemaApi.Property(item, "inputs") is XElement inputs
                            ? FlowStepJsonCodec.WriteJson(inputs) : "" }).ToArray() : Array.Empty<FlowSourceSelectionSummary>()
            };
        }
        private static FrozenFlowSource ReadFlowValidationSource(FlowSourceValidationRequest request, string projectRoot, bool computeHash = true, FlowSourcePaths sourcePaths = null)
        {
            if (request.sourceFormat != "json" && request.sourceFormat != "yaml")
                throw new FlowArgumentValidationException("FLOW_SOURCE_FORMAT_INVALID", "sourceFormat", "Expected json or yaml.");
            bool file = !string.IsNullOrWhiteSpace(request.sourcePath), text = request.sourceText != null;
            if (file == text) throw new FlowArgumentValidationException("FLOW_SOURCE_REQUIRED", "$", "Supply exactly one sourcePath or sourceText.");
            byte[] bytes; string path = "<inline>";
            if (file)
            {
                sourcePaths ??= new FlowSourcePaths(projectRoot);
                string absolute;
                try { path = FlowSourcePaths.Normalize(projectRoot, request.sourcePath); absolute = sourcePaths.Resolve(path); }
                catch (ArgumentException error) { throw new FlowArgumentValidationException("FLOW_SOURCE_PATH_INVALID", "sourcePath", error.Message); }
                using var stream = new FileStream(absolute, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var buffer = new MemoryStream();
                var chunk = new byte[8192]; int count;
                while ((count = stream.Read(chunk, 0, Math.Min(chunk.Length, FlowSourceMaximumBytes + 1 - (int)buffer.Length))) > 0)
                {
                    buffer.Write(chunk, 0, count);
                    if (buffer.Length > FlowSourceMaximumBytes) throw new FormatException("FLOW_SOURCE_INPUT_LIMIT");
                }
                bytes = buffer.ToArray();
            }
            else
            {
                if (request.sourceText.Length > FlowSourceMaximumBytes) throw new FormatException("FLOW_SOURCE_INPUT_LIMIT");
                bytes = new UTF8Encoding(false, true).GetBytes(request.sourceText);
            }
            if (bytes.Length > FlowSourceMaximumBytes) throw new FormatException("FLOW_SOURCE_INPUT_LIMIT");
            if (!computeHash) return new FrozenFlowSource { Bytes = bytes, Path = path };
            using var hash = SHA256.Create();
            return new FrozenFlowSource { Bytes = bytes, Path = path,
                Hash = string.Concat(hash.ComputeHash(bytes).Select(b => b.ToString("x2"))) };
        }

        private static string SelectFlowValidationRows(string json, string[] selected, bool projectRunnerCases = false)
        {
            FlowStepJsonCodec.ValidateArtifactJson(json);
            var root = FlowStepJsonCodec.ParseObject(json);
            var rows = FlowSuiteSource.Read(root, out var suiteField, required: true);
            if (selected == null) return json;
            if (selected.Length == 0) throw new FlowArgumentValidationException("FLOW_SELECTION_EMPTY", "selectionIds", "An explicit selection cannot be empty.");
            if (selected.Any(string.IsNullOrWhiteSpace) || selected.Distinct(StringComparer.Ordinal).Count() != selected.Length)
                throw new FlowArgumentValidationException("FLOW_SELECTION_INVALID", "selectionIds", "Selection IDs must be nonblank and unique.");
            var available = rows.Elements().Select((row, index) => new { Row = row, Index = index,
                Id = FlowStepJsonCodec.RequiredString(row, "selectionId") }).ToArray();
            if (available.Select(row => row.Id).Distinct(StringComparer.Ordinal).Count() != available.Length)
                throw new FlowArgumentValidationException("FLOW_SELECTION_DUPLICATE", suiteField, "Document selection IDs must be unique.");
            var chosen = selected.Select(id => available.SingleOrDefault(row => row.Id == id)
                ?? throw new FlowArgumentValidationException("FLOW_SELECTION_NOT_FOUND", "selectionIds", "Unknown selection ID: " + id)).ToArray();
            var map = FlowSchemaApi.Property(root, "sourceMap");
            if (map != null)
            {
                var locations = map.Elements().Where(item => FlowSchemaApi.Name(item).StartsWith(suiteField + "[", StringComparison.Ordinal)).Select(item => new XElement(item)).ToArray();
                foreach (var item in map.Elements().Where(item => FlowSchemaApi.Name(item).StartsWith(suiteField + "[", StringComparison.Ordinal)).ToArray()) item.Remove();
                for (int index = 0; index < chosen.Length; index++)
                {
                    string previous = suiteField + "[" + chosen[index].Index + "]", next = suiteField + "[" + index + "]";
                    foreach (var item in locations.Where(item => FlowSchemaApi.Name(item) == previous || FlowSchemaApi.Name(item).StartsWith(previous + ".", StringComparison.Ordinal)))
                        FlowStepJsonCodec.SetProperty(map, next + FlowSchemaApi.Name(item).Substring(previous.Length), new XElement(item));
                }
            }
            rows.ReplaceNodes(chosen.Select(row => new XElement(row.Row)));
            if (projectRunnerCases)
                ProjectRunnerCaseDefinitions(root, rows, map);
            // Retain the declared fixture/policy semantics for the chosen members. The compiler
            // still verifies contiguous order, ownership and all retained group declarations.
            void ProjectGroups(XElement groups, string groupPath)
            {
                if (groups == null) return;
                FlowStepJsonCodec.RequireType(groups, "array");
                var original = groups.Elements().ToArray(); int next = 0;
                var locations = map?.Elements().Where(item => FlowSchemaApi.Name(item).StartsWith(groupPath + "[", StringComparison.Ordinal))
                    .Select(item => new XElement(item)).ToArray() ?? Array.Empty<XElement>();
                foreach (var item in map?.Elements().Where(item => FlowSchemaApi.Name(item).StartsWith(groupPath + "[", StringComparison.Ordinal)).ToArray()
                    ?? Array.Empty<XElement>()) item.Remove();
                for (int index = 0; index < original.Length; index++)
                {
                    var members = FlowSchemaApi.Property(original[index], "selectionIds");
                    FlowStepJsonCodec.RequireType(members, "array");
                    var all = members.Elements().Select(item => { FlowStepJsonCodec.RequireType(item, "string"); return item.Value; }).ToArray();
                    if (all.Length == 0 || all.Distinct(StringComparer.Ordinal).Count() != all.Length
                        || all.Any(id => !available.Any(row => row.Id == id)))
                        throw new FlowArgumentValidationException("FLOW_SELECTION_GROUP_INVALID", groupPath + "[" + index + "].selectionIds",
                            "Group members must be nonempty, unique document selection IDs.");
                    var retained = members.Elements().Where(item => selected.Contains(item.Value, StringComparer.Ordinal)).Select(item => new XElement(item)).ToArray();
                    if (retained.Length == 0) { original[index].Remove(); continue; }
                    members.ReplaceNodes(retained);
                    string previous = groupPath + "[" + index + "]", target = groupPath + "[" + next++ + "]";
                    foreach (var location in locations.Where(item => FlowSchemaApi.Name(item) == previous
                        || FlowSchemaApi.Name(item).StartsWith(previous + ".", StringComparison.Ordinal)))
                        FlowStepJsonCodec.SetProperty(map, target + FlowSchemaApi.Name(location).Substring(previous.Length), new XElement(location));
                }
            }
            ProjectGroups(FlowSchemaApi.Property(root, "fixtureGroups"), "fixtureGroups");
            ProjectGroups(FlowSchemaApi.Property(FlowSchemaApi.Property(root, "executionPolicy"), "sourceGroups"), "executionPolicy.sourceGroups");
            return FlowStepJsonCodec.WriteJson(root);
        }

        private static void AttachFlowSourceLocations(FlowValidationResult result, string json, string fallbackPath = null)
            => AttachFlowSourceLocations(result.diagnostics, json, fallbackPath);

        private static void AttachFlowSourceLocations(IEnumerable<FlowSourceDiagnostic> diagnostics, string json, string fallbackPath)
        {
            XElement root;
            try { root = FlowStepJsonCodec.ParseObject(json); }
            catch (FormatException) { return; } // The original syntax rejection has already been reported.
            var source = FlowSchemaApi.Property(root, "source");
            var map = FlowSchemaApi.Property(root, "sourceMap");
            var cases = FlowSchemaApi.Property(root, "caseDefinitions")?.Elements().ToArray() ?? Array.Empty<XElement>();
            foreach (var diagnostic in diagnostics)
            {
                diagnostic.sourcePath = fallbackPath ?? FlowSchemaApi.Property(source, "path")?.Value ?? "";
                string path = diagnostic.path ?? "$";
                for (int index = 0; index < cases.Length; index++)
                {
                    string id = FlowSchemaApi.Property(cases[index], "caseId")?.Value;
                    if (!string.IsNullOrEmpty(id) && (path == id || path.StartsWith(id + ".", StringComparison.Ordinal)))
                    { path = "caseDefinitions[" + index + "]" + path.Substring(id.Length); break; }
                }
                diagnostic.path = path;
                XElement location = null;
                while (path.Length > 0)
                {
                    location = FlowSchemaApi.Property(map, path);
                    if (location != null) break;
                    int end = Math.Max(path.LastIndexOf('.'), path.LastIndexOf('['));
                    if (end < 0) break; path = path.Substring(0, end);
                }
                if (location == null) continue;
                diagnostic.sourcePath = FlowSchemaApi.Property(location, "sourcePath")?.Value ?? diagnostic.sourcePath;
                int.TryParse(FlowSchemaApi.Property(location, "line")?.Value, out diagnostic.line);
                int.TryParse(FlowSchemaApi.Property(location, "column")?.Value, out diagnostic.column);
            }
        }

        private static FlowSourceValidationRequest DecodeFlowSourceValidationRequest(string json)
        {
            var root = FlowStepJsonCodec.ParseObject(json);
            string[] allowed = { "sourceFormat", "sourcePath", "sourceText", "selectionIds" };
            if (root.Elements().Any(field => !allowed.Contains(FlowSchemaApi.Name(field)))) throw new FormatException("Unknown source validation request field.");
            string Optional(string name) => FlowSchemaApi.Property(root, name) is XElement field && (string)field.Attribute("type") != "null"
                ? FlowStepJsonCodec.RequiredString(root, name, false) : null;
            var selections = FlowSchemaApi.Property(root, "selectionIds");
            string[] ids = null;
            if (selections != null && (string)selections.Attribute("type") != "null")
            { FlowStepJsonCodec.RequireType(selections, "array"); ids = selections.Elements().Select(item => { FlowStepJsonCodec.RequireType(item, "string"); return item.Value; }).ToArray(); }
            return new FlowSourceValidationRequest { sourceFormat = Optional("sourceFormat"), sourcePath = Optional("sourcePath"), sourceText = Optional("sourceText"), selectionIds = ids };
        }
        [Serializable] private sealed class FlowSourceValidationMessage { public FlowSourceValidationPayload payload; }
        [Serializable] private sealed class FlowSourceValidationPayload { public string requestJson; }
        private void RegisterFlowSourceValidationCommand()
        {
            const string route = "automation.flow.source.validate";
            _bridge.Router.Register(UPilotCommandRouter.FlowStepDescriptor(route, "validate"), async (id, json, token) => {
                try
                {
                    var request = await FlowYamlReadOnWorker(() => DecodeFlowSourceValidationRequest(
                        JsonUtility.FromJson<FlowSourceValidationMessage>(json)?.payload?.requestJson ?? ""), token);
                    Task OnMainThread(Action action, CancellationToken cancellation) => _bridge.ObserveCommandOnMainThreadAsync(route,
                        () => { action(); return true; }, cancellation);
                    var result = await ValidateFlowSourceWithBudgetAsync(request, OnMainThread, token);
                    await OnMainThread(() => FlowJournal.Validation(id, result), token);
                    await _bridge.SendResultAsync(id, route, result, token);
                }
                catch (OperationCanceledException) { throw; }
                catch (UPilotBridge.CommandObservationRejectedException error)
                {
                    await _bridge.SendErrorAsync(id, error.Code, error.Message, token, route,
                        new ErrorDetailPayload { stage = "queued_execution", outcome = "not_executed",
                            commandSubmitted = false, sideEffectsMayHaveOccurred = false });
                }
                catch (Exception error) { await _bridge.SendErrorAsync(id, "FLOW_SOURCE_VALIDATION_REQUEST_FAILED", "Source validation request failed.", token, route, errorDetail: null, exception: error); }
            });
        }
    }
}
