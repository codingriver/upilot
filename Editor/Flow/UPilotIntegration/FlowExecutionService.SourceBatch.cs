using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using CodingRiver.UPilot.Flow.Yaml;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    [Serializable] internal sealed class FlowRunnerSourcePayload
    {
        public string sourcePath, sourceFormat, sourceText, sourceHash;
        public string expectedDataSha256;
        public FlowCSharpPlanSource csharp;
        public string[] selectionIds, defaultCaseIds;
        public FlowSourceSelectionSummary[] expectedRows;
        public bool compareTiers, compareInputs, deferred, isCSharp, allSelections, projectRunnerChoices;
        public string defaultsJson, configurationIdentity, runOptionsJson;
        public bool continueCases;
    }

    internal sealed partial class FlowUnityExecutorHost : IFlowSourceBatchHost, IFlowSourceStartAdmissionHost
    {
        public string EncodeSourceBatch(FlowSourceBatchCheckpoint value) => JsonUtility.ToJson(value);
        public FlowSourceBatchCheckpoint DecodeSourceBatch(string json)
        {
            var batch = JsonUtility.FromJson<FlowSourceBatchCheckpoint>(json);
            if (batch?.reportSummary != null && string.IsNullOrEmpty(batch.reportSummary.path)) batch.reportSummary = null;
            if (batch?.items != null) foreach (var item in batch.items)
            {
                if (string.IsNullOrEmpty(item?.preparedPlan?.canonicalJson)) item.preparedPlan = null;
                if (item.summary != null && string.IsNullOrEmpty(item.summary.path)) item.summary = null;
            }
            return batch;
        }
        public Task<FlowAcceptedPlanCheckpoint> PrepareSourceBatchItemAsync(string payloadJson,
            Action<string> progress, CancellationToken cancellationToken) =>
            FlowExecutionService.PrepareRunnerSourceItemAsync(payloadJson, progress, cancellationToken);
        public string CheckSourceStartAdmission(IFlowExecutor executor, FlowPlan plan, out FlowSourceCompileDiagnostic diagnostic)
        {
            var result = CheckAcceptedPlanAdmissionResult(executor, plan);
            var refusal = result.compileRefusal;
            diagnostic = refusal == null ? null : FlowCompilerFailure.Capture(refusal.context.uStatusSnapshot, refusal.compile);
            return result.ok ? null : result.code;
        }

        public string CheckSourceBatchPlanAdmission(FlowPlan plan)
        {
            string refusal = FlowServiceBinding.RequireService<IFlowYamlAggregatePlanImportService>().CheckStartConfiguration(plan);
            return !string.IsNullOrEmpty(refusal) ? refusal
                : FlowServiceBinding.RequireService<IFlowFixtureInvocationServices>().CheckStartInvocation(plan);
        }
    }

    public sealed partial class FlowExecutionService
    {
        internal static async Task<FlowSourceBatchCheckpoint> StartRunnerSourceBatchAsync(string operationId,
            FlowSourceCatalogFile[] files, string[][] selections, Action<string> progress, CancellationToken token, long requestedAtUtcMs = 0, string[][] defaultCaseIds = null,
            Func<FlowSourceBatchCheckpoint, CancellationToken, Task> beforeSubmit = null)
        {
            var eligible = CaptureResetEligibility();
            long requestedAt = requestedAtUtcMs > 0 ? requestedAtUtcMs : ClockNow;
            RequireMainThread();
            if (files == null || selections == null || files.Length == 0 || files.Length != selections.Length)
                throw new ArgumentException("FLOW_SOURCE_BATCH_SELECTION_INVALID");
            var settings = UPilotFlowProjectSettings.instance;
            var fileTiming = settings.FilePreparation;
            var csharpTiming = settings.CSharpPreparation;
            var policy = CaptureFlowRunnerPolicy(files.Length);
            bool omitJUnit = !settings.RunnerGenerateJUnit;
            bool exportMarkdown = settings.RunnerGenerateMarkdown;
            bool performanceDetails = settings.PerformanceDetails;
            long now = ClockNow;
            long deadline = checked(requestedAt + settings.RunnerBatchTimeoutMinutes * 60000L);
            long preparationBudget = settings.RunnerPreparationTimeoutSeconds * 1000L;
            long reportBudget = settings.ReportTimeoutMs;
            var preparation = new FlowDeadlineSnapshot { operationId = operationId, active = true,
                deadlineUtcMs = deadline, phase = "BatchPreparation" };
            Volatile.Write(ref s_preparationSnapshot, preparation);
            _ = PublishDeadlineTransitionAsync();
            FlowSourceBatchCheckpoint batch;
            try { batch = await FreezeRunnerSourceBatchAsync(operationId, files, selections, fileTiming, csharpTiming,
                policy, deadline - reportBudget, preparationBudget, progress, token, defaultCaseIds: defaultCaseIds); }
            finally { Interlocked.CompareExchange(ref s_preparationSnapshot, null, preparation); _ = PublishDeadlineTransitionAsync(); }
            batch.deadlineUtcMs = deadline;
            batch.startedAtUtcMs = requestedAt;
            batch.reportTimeoutMs = reportBudget;
            batch.omitJUnit = omitJUnit; batch.performanceDetails = performanceDetails; batch.exportMarkdown = exportMarkdown;
            token.ThrowIfCancellationRequested();
            RequireResetEligibility(eligible);
            if (beforeSubmit != null) await beforeSubmit(batch, token);
            token.ThrowIfCancellationRequested(); RequireResetEligibility(eligible);
            if (!(s_executor?.CoreExecutor is IFlowSourceBatchExecutor executor)) throw new InvalidOperationException("FLOW_EXECUTOR_UNAVAILABLE");
            executor.StartSourceBatch(batch);
            RefreshUpdateSubscription();
            return executor.SourceBatch;
        }

        internal static async Task<FlowSourceBatchCheckpoint> FreezeRunnerSourceBatchAsync(string operationId,
            FlowSourceCatalogFile[] files, string[][] selections, FlowPreparationTiming fileTiming, FlowPreparationTiming csharpTiming,
            FlowRunnerExecutionPolicy policy, long deadline, long preparationBudget, Action<string> progress, CancellationToken token,
            Func<FlowPlanSourceDiscovery> discover = null, string[][] defaultCaseIds = null)
        {
            RequireMainThread();
            if (defaultCaseIds != null && defaultCaseIds.Length != files.Length) throw new ArgumentException("FLOW_SOURCE_BATCH_SELECTION_INVALID");
            var eligibility = CaptureResetEligibility();
            string project = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            var sourcePaths = FlowSourcePaths.Capture();
            var items = new List<FlowSourceBatchItem>();
            long frozenCharacters = 0;
            // Capture caller-owned presentation and choices before the first suspension.
            var frozenFiles = files.Select(file => new FlowSourceCatalogFile { sourcePath = file.sourcePath,
                sourceFormat = file.sourceFormat, csharpSource = file.csharpSource == null ? null : FlowJson.Copy(file.csharpSource) }).ToArray();
            var frozenSelections = selections.Select(ids => ids == null ? null : (string[])ids.Clone()).ToArray();
            var frozenDefaults = (defaultCaseIds ?? new string[files.Length][]).Select(ids => ids == null ? null : (string[])ids.Clone()).ToArray();
            var presentationRows = files.Select(file => (file.preview?.document?.selection
                ?? file.validation?.document?.selection ?? file.selection.Select(row => row.selection).ToArray())
                .Select(FlowJson.Copy).ToArray()).ToArray();
            var presentationCases = files.Select(file => (file.preview?.document?.cases ?? file.validation?.document?.cases)
                ?.Select(item => (item.caseId, item.subtitle)).ToArray()).ToArray();
            var suiteViews = files.Select((file, index) => frozenDefaults[index] == null && file.preview?.conciseYaml != true).ToArray();
            for (int index = 0; index < frozenFiles.Length; index++)
            {
                int sourceIndex = index, firstItem = items.Count;
                long started = ClockNow;
                await ObserveSourcePreparationAsync(async preparationToken => {
                    preparationToken.ThrowIfCancellationRequested(); RequireResetEligibility(eligibility);
                    var file = frozenFiles[sourceIndex]; var chosen = frozenSelections[sourceIndex];
                    var payload = new FlowRunnerSourcePayload {
                        sourcePath = file.sourcePath, sourceFormat = file.sourceFormat, csharp = file.csharpSource,
                        isCSharp = file.csharpSource != null, allSelections = chosen == null,
                        compareTiers = suiteViews[sourceIndex] && chosen != null,
                        selectionIds = chosen, defaultCaseIds = frozenDefaults[sourceIndex], projectRunnerChoices = true, deferred = (file.csharpSource == null ? fileTiming : csharpTiming) == FlowPreparationTiming.BeforeCase,
                        defaultsJson = policy.ProjectDefaultsJson, configurationIdentity = policy.ConfigurationIdentity,
                        runOptionsJson = policy.RunOptionsJson, continueCases = policy.ContinueOnCaseFailure
                    };
                    progress?.Invoke("固定用例列表与主文件：" + file.sourcePath);
                    if (file.csharpSource == null)
                    {
                        var source = await FlowYamlReadOnWorker(() => ReadFlowValidationSource(new FlowSourceValidationRequest {
                            sourcePath = file.sourcePath, sourceFormat = file.sourceFormat }, project, sourcePaths: sourcePaths), preparationToken);
                        preparationToken.ThrowIfCancellationRequested();
                        payload.sourceText = new UTF8Encoding(false, true).GetString(source.Bytes);
                        payload.sourceHash = source.Hash;
                        bool native = file.sourceFormat == "json" || await FlowYamlReadOnWorker(() => FlowPlanSourceReader.IsNativePlan(source.Bytes), preparationToken);
                        if (native)
                        {
                            string json = file.sourceFormat == "json" ? payload.sourceText.TrimStart('\uFEFF')
                                : await FlowYamlReadOnWorker(() => FlowPlanSourceReader.ReadPreviewJson(source.Bytes, source.Path), preparationToken);
                            // Native source syntax is frozen now; semantic checks remain per preparation unit.
                            var units = await FlowYamlReadOnWorker(() => SplitRunnerNativeUnits(
                                ProjectScannedRunnerChoices(json, chosen, payload.defaultCaseIds, file.sourcePath), null,
                                payload.compareTiers ? presentationRows[sourceIndex] : null, file.sourcePath), preparationToken);
                            preparationToken.ThrowIfCancellationRequested();
                            foreach (var unit in units)
                            {
                                var copy = JsonUtility.FromJson<FlowRunnerSourcePayload>(JsonUtility.ToJson(payload));
                                copy.sourceText = unit.Json; copy.sourceFormat = "json"; copy.selectionIds = null; copy.allSelections = true;
                                copy.projectRunnerChoices = false; copy.defaultCaseIds = null;
                                Add(copy, file.sourcePath + "：" + unit.Label);
                            }
                            return true;
                        }
                        // Concise YAML is one logical case with possible external data expansion.
                        // Indexed row choices require exact old row evidence, never index-only remapping.
                        payload.projectRunnerChoices = false;
                        payload.compareInputs = chosen != null;
                        if (chosen != null)
                        {
                            payload.expectedDataSha256 = files[sourceIndex].validation?.sourceDataSha256;
                            if (string.IsNullOrEmpty(payload.expectedDataSha256))
                                throw new InvalidOperationException("FLOW_SOURCE_SELECTION_EVIDENCE_REQUIRED：外部数据行没有可核验的原内容，请选择整个 YAML 来源。");
                        }
                    }
                    if (chosen != null)
                    {
                        payload.expectedRows = chosen.Select(id => presentationRows[sourceIndex].SingleOrDefault(row => row.selectionId == id)
                            ?? throw new InvalidOperationException("FLOW_SOURCE_SELECTION_EVIDENCE_REQUIRED: " + id)).ToArray();
                    }
                    else if (file.csharpSource != null && presentationRows[sourceIndex].Length > 0)
                    {
                        payload.expectedRows = presentationRows[sourceIndex];
                        payload.selectionIds = presentationRows[sourceIndex].Select(row => row.selectionId).ToArray();
                        payload.allSelections = false;
                    }
                    Add(payload, file.sourcePath + (file.csharpSource != null ? "（C# 来源组）" : "（数据行在准备时展开）"));
                    return true;
                }, Math.Min(deadline, checked(started + preparationBudget)), token, RetainPendingSourcePreparation);
                long used = Math.Max(0, ClockNow - started);
                foreach (var item in items.Skip(firstItem)) item.preparationUsedMs = used;
            }
            // Prepare eager units before handing any execution to Core. Main documents for all
            // deferred units were already captured, so earlier preparation cannot mutate their list.
            foreach (var item in items)
            {
                var payload = JsonUtility.FromJson<FlowRunnerSourcePayload>(item.payloadJson);
                if (payload.deferred) continue;
                token.ThrowIfCancellationRequested(); RequireResetEligibility(eligibility);
                item.preparationStartedAtUtcMs = ClockNow;
                item.preparationDeadlineUtcMs = Math.Min(deadline, checked(item.preparationStartedAtUtcMs + preparationBudget - item.preparationUsedMs));
                item.preparedPlan = await ObserveSourcePreparationAsync(bounded => PrepareRunnerSourceItemAsync(item.payloadJson,
                    phase => { if (!bounded.IsCancellationRequested) progress?.Invoke(item.displayName + "：" + phase); }, bounded, discover),
                    item.preparationDeadlineUtcMs, token, RetainPendingSourcePreparation);
                item.preparationUsedMs += Math.Max(0, ClockNow - item.preparationStartedAtUtcMs);
            }
            token.ThrowIfCancellationRequested(); RequireResetEligibility(eligibility);
            return new FlowSourceBatchCheckpoint {
                operationId = operationId, items = items.ToArray(), deadlineUtcMs = deadline,
                preparationTimeoutMs = preparationBudget, continueOnFailure = policy.ContinueOnCaseFailure,
                policyDescription = "JSON/YAML：" + (fileTiming == FlowPreparationTiming.BeforeRun ? "运行前完整准备" : "用例执行前准备")
                    + "；C#：" + (csharpTiming == FlowPreparationTiming.BeforeRun ? "运行前全部生成" : "用例执行前生成")
            };
            void Add(FlowRunnerSourcePayload value, string label)
            {
                if (items.Count >= 1024) throw new InvalidOperationException("FLOW_SOURCE_BATCH_ITEM_LIMIT");
                string encoded = JsonUtility.ToJson(value);
                frozenCharacters += encoded.Length;
                if (frozenCharacters > 16 * 1024 * 1024) throw new InvalidOperationException("FLOW_SOURCE_BATCH_CONTENT_LIMIT");
                FlowSourceDocumentSummary document = null;
                if (value.sourceFormat == "json" && !string.IsNullOrEmpty(value.sourceText))
                    document = DescribeFlowSourceDocument(value.sourceText);
                var rows = document?.selection ?? value.expectedRows ?? Array.Empty<FlowSourceSelectionSummary>();
                int origin = Array.FindIndex(frozenFiles, file => file.sourcePath == value.sourcePath);
                bool suite = origin >= 0 && suiteViews[origin];
                var display = new FlowSourceRunDisplay {
                    sourcePath = value.sourcePath, groupId = "source:" + origin,
                    suite = suite,
                    title = !string.IsNullOrWhiteSpace(document?.subtitle) ? document.subtitle.Trim()
                        : document?.name ?? value.csharp?.displayName ?? Path.GetFileName(value.sourcePath),
                    entries = rows.Select(row => {
                        string caseSubtitle = document?.cases?.FirstOrDefault(item => item.caseId == row.caseId)?.subtitle;
                        if (document == null && origin >= 0 && presentationCases[origin] != null)
                            caseSubtitle = presentationCases[origin].FirstOrDefault(item => item.caseId == row.caseId).subtitle;
                        string caseTitle = RunnerDisplayTitle(caseSubtitle, row.caseId);
                        string itemTitle = RunnerDisplayTitle(row.subtitle, row.selectionId);
                        return new FlowSourceRunEntry {
                            caseId = row.caseId, selectionId = row.selectionId,
                            title = suite ? caseTitle + " · " + itemTitle : caseTitle,
                            selectionSubtitle = row.subtitle, shortTitle = suite ? itemTitle : caseTitle
                        };
                    }).ToArray()
                };
                items.Add(new FlowSourceBatchItem { id = "item" + items.Count.ToString("D4"), displayName = label,
                    payloadJson = encoded, display = display });
            }
        }

        private static string RunnerDisplayTitle(string subtitle, string fallback) =>
            string.IsNullOrWhiteSpace(subtitle) ? fallback ?? "未命名" : subtitle.Trim();

        internal sealed class RunnerNativeUnit { internal string Json, Label; }
        private static string AddRunnerSourceLocations(string json, string path)
        {
            var root = FlowStepJsonCodec.ParseObject(json);
            var map = FlowSchemaApi.Property(root, "sourceMap") ?? FlowStepJsonCodec.ParseObject("{}");
            var suiteRows = FlowSuiteSource.Read(root, out var suiteField);
            foreach (var (array, rows) in new[] { ("caseDefinitions", FlowSchemaApi.Property(root, "caseDefinitions")), (suiteField, suiteRows) })
            {
                int count = rows?.Elements().Count() ?? 0;
                for (int index = 0; index < count; index++)
                {
                    string key = array + "[" + index + "]";
                    if (FlowSchemaApi.Property(map, key) != null) continue;
                    var location = FlowStepJsonCodec.ParseObject("{}");
                    FlowStepJsonCodec.SetProperty(location, "sourcePath", new XElement("root", new XAttribute("type", "string"), path));
                    // No parser coordinate is available for synthesized native units; point to
                    // the source document start using the compiler's one-based convention.
                    FlowStepJsonCodec.SetProperty(location, "line", new XElement("root", new XAttribute("type", "number"), "1"));
                    FlowStepJsonCodec.SetProperty(location, "column", new XElement("root", new XAttribute("type", "number"), "1"));
                    FlowStepJsonCodec.SetProperty(map, key, location);
                }
            }
            FlowStepJsonCodec.SetProperty(root, "sourceMap", new XElement(map));
            return FlowStepJsonCodec.WriteJson(root);
        }
        // Only a choice frozen by the Runner is stale; ordinary validation keeps its own diagnostics.
        private static string ProjectScannedRunnerChoices(string json, string[] selections, string[] defaultCaseIds, string sourcePath)
        {
            try { return ProjectRunnerChoices(json, selections, defaultCaseIds); }
            catch (FlowArgumentValidationException error) when (error.Code == "FLOW_SELECTION_NOT_FOUND" || error.Code == "FLOW_CASE_NOT_FOUND")
            { throw new FlowSourceSelectionChangedException(sourcePath, "原清单中的选择已不存在：" + error.Message, error); }
        }

        internal static RunnerNativeUnit[] SplitRunnerNativeUnits(string json, string[] selected, FlowSourceSelectionSummary[] catalogRows = null,
            string sourcePath = null)
        {
            string projected = SelectFlowValidationRows(json, selected);
            var root = FlowStepJsonCodec.ParseObject(projected);
            var rows = DescribeFlowSourceDocument(projected).selection;
            if (rows.Length == 0) throw new InvalidOperationException("FLOW_SELECTION_EMPTY");
            if (catalogRows?.Length > 0)
            {
                var previous = catalogRows.ToDictionary(row => row.selectionId, StringComparer.Ordinal);
                foreach (var row in rows)
                    if (!previous.TryGetValue(row.selectionId, out var old) || old.tier != row.tier || old.caseId != row.caseId)
                        throw new FlowSourceSelectionChangedException(sourcePath, "测试项已变化：" + row.selectionId);
            }
            if (FlowSuiteSource.ReadSkipIntermediateFinally(root))
                return new[] { new RunnerNativeUnit { Json = projected, Label = "连续执行（" + rows.Length + " 项）" } };
            // Preserve shared fixtures and cross-case outputs as one preparation unit.
            bool grouped = FlowSchemaApi.Property(root, "fixtureGroups")?.Elements().Any() == true
                || root.Descendants().Any(node => FlowSchemaApi.Name(node) == "scope" && node.Value == "currentRun");
            if (grouped) return new[] { new RunnerNativeUnit { Json = projected, Label = "共享用例组（" + rows.Length + " 项）" } };
            return rows.Select(row => {
                var unit = FlowStepJsonCodec.ParseObject(SelectFlowValidationRows(projected, new[] { row.selectionId }));
                var definitions = FlowSchemaApi.Property(unit, "caseDefinitions");
                definitions?.Elements().Where(item => FlowSchemaApi.Property(item, "caseId")?.Value != row.caseId).Remove();
                // Positions in the original source map belong to the original definition array.
                FlowSchemaApi.Property(unit, "sourceMap")?.Remove();
                return new RunnerNativeUnit { Json = FlowStepJsonCodec.WriteJson(unit), Label = row.caseId + " / " + row.selectionId };
            }).ToArray();
        }

        internal static async Task<FlowAcceptedPlanCheckpoint> PrepareRunnerSourceItemAsync(string payloadJson,
            Action<string> progress, CancellationToken token, Func<FlowPlanSourceDiscovery> discover = null)
        {
            RequireMainThread(); token.ThrowIfCancellationRequested();
            var payload = JsonUtility.FromJson<FlowRunnerSourcePayload>(payloadJson)
                ?? throw new InvalidOperationException("FLOW_SOURCE_BATCH_PAYLOAD_INVALID");
            if (payload.allSelections) payload.selectionIds = null;
            var policy = new FlowRunnerExecutionPolicy(payload.defaultsJson, payload.configurationIdentity,
                payload.runOptionsJson, payload.continueCases);
            if (payload.deferred)
            {
                var current = CaptureFlowRunnerPolicy(1);
                // Business defaults are late-bound; control choices stay fixed for this click.
                var options = FlowStepJsonCodec.ParseObject(current.RunOptionsJson);
                var fixedOptions = FlowStepJsonCodec.ParseObject(payload.runOptionsJson);
                foreach (string name in new[] { "StopOnFirstFailure", "ContinueOnStepFailure", "DebugOnFailure", "Unattended", "PauseTimeoutPolicy", "PauseTimeoutMs", "TotalCases", "GenerateSingleReport" })
                    if (FlowSchemaApi.Property(fixedOptions, name) is XElement value)
                        FlowStepJsonCodec.SetProperty(options, name, new XElement(value));
                policy = new FlowRunnerExecutionPolicy(current.ProjectDefaultsJson, current.ConfigurationIdentity,
                    FlowStepJsonCodec.WriteJson(options), payload.continueCases);
            }
            string sourceText = payload.sourceText;
            FlowCSharpPlanSource currentCSharpSource = null;
            if (payload.isCSharp)
            {
                progress?.Invoke("生成 C# 内容");
                var discovery = await FlowYamlReadOnWorker(discover ?? (() => new FlowPlanSourceDiscovery()), token);
                token.ThrowIfCancellationRequested();
                currentCSharpSource = discovery.ResolveCurrent(payload.csharp.sourceKey);
                string capture = discovery.Capture(currentCSharpSource.sourceKey, currentCSharpSource.implementationRevision);
                token.ThrowIfCancellationRequested();
                sourceText = discovery.Build(currentCSharpSource.sourceKey, currentCSharpSource.implementationRevision, capture);
                payload.sourceFormat = "json";
            }
            token.ThrowIfCancellationRequested();
            if (currentCSharpSource != null)
            {
                if (sourceText == null || Encoding.UTF8.GetByteCount(sourceText) > FlowSourceMaximumBytes)
                    throw new InvalidOperationException("FLOW_SOURCE_INPUT_LIMIT");
                // Record the implementation actually invoked, never the revision from the display cache.
                sourceText = await FlowYamlReadOnWorker(() => AddRunnerCSharpSourceEvidence(sourceText, currentCSharpSource), token);
            }
            if (payload.projectRunnerChoices)
            {
                sourceText = await FlowYamlReadOnWorker(() => ProjectScannedRunnerChoices(sourceText, payload.selectionIds, payload.defaultCaseIds, payload.sourcePath), token);
                payload.selectionIds = null;
            }
            if (sourceText == null || Encoding.UTF8.GetByteCount(sourceText) > FlowSourceMaximumBytes)
                throw new InvalidOperationException("FLOW_SOURCE_INPUT_LIMIT");
            var source = new FrozenFlowSource { Bytes = Encoding.UTF8.GetBytes(sourceText), Path = payload.sourcePath, Hash = payload.sourceHash };
            string preparedJson = null;
            Task OnMain(Action action, CancellationToken cancellation)
            { RequireMainThread(); cancellation.ThrowIfCancellationRequested(); action(); return Task.CompletedTask; }
            var validation = await ValidateFlowSourceAsyncCore(new FlowSourceValidationRequest {
                sourceFormat = payload.sourceFormat, sourceText = sourceText, selectionIds = payload.selectionIds
            }, OnMain, token, json => preparedJson = json, policy, source, progress);
            token.ThrowIfCancellationRequested();
            if (!validation.ok && payload.expectedRows?.Length > 0 && validation.diagnostics.FirstOrDefault(
                diagnostic => diagnostic.code == "FLOW_SELECTION_NOT_FOUND" && diagnostic.path == "selectionIds") is { } missing)
                throw new FlowSourceSelectionChangedException(payload.sourcePath, "原清单中的测试项已不存在：" + missing.message);
            if (!validation.ok || !validation.executionSupported || validation.compiledPlan == null)
                throw new InvalidOperationException("FLOW_SOURCE_PREPARATION_INVALID: " + string.Join("; ",
                    validation.diagnostics.Select(item => item.code + " " + item.message)) + " " + validation.executionRejectionCode);
            if (payload.expectedRows != null && payload.expectedRows.Length > 0)
            {
                if (payload.compareInputs && payload.expectedDataSha256 != validation.sourceDataSha256)
                    throw new FlowSourceSelectionChangedException(payload.sourcePath, "所选测试项依赖的 YAML 数据清单已变化。");
                var actual = DescribeFlowSourceDocument(preparedJson).selection;
                foreach (var expected in payload.expectedRows)
                {
                    var row = actual.SingleOrDefault(item => item.selectionId == expected.selectionId);
                    if (row == null || row.caseId != expected.caseId || payload.compareTiers && row.tier != expected.tier || payload.compareInputs && row.inputsJson != expected.inputsJson)
                        throw new FlowSourceSelectionChangedException(payload.sourcePath, "测试项已变化：" + expected.selectionId);
                }
            }
            var plan = validation.compiledPlan;
            progress?.Invoke("已完成准备");
            return new FlowAcceptedPlanCheckpoint { canonicalJson = plan.CanonicalJson, hashFormat = plan.HashFormat,
                sha256 = plan.PlanHash, sourceJson = plan.SourceJson, sourceMapJson = plan.SourceMapJson };
        }

        private static string AddRunnerCSharpSourceEvidence(string json, FlowCSharpPlanSource source)
        {
            var root = FlowStepJsonCodec.ParseObject(json);
            var evidence = FlowStepJsonCodec.ParseObject("{}");
            void Add(string name, string value) => FlowStepJsonCodec.SetProperty(evidence, name,
                new XElement("root", new XAttribute("type", "string"), value));
            Add("format", "csharp");
            Add("schemaVersion", "1");
            Add("path", source.sourceKey);
            Add("implementationRevision", source.implementationRevision);
            Add("sha256", Core.FlowCanonicalJson.Hash(json));
            FlowStepJsonCodec.SetProperty(root, "source", evidence);
            return FlowStepJsonCodec.WriteJson(root);
        }

        internal static void CancelRunnerSourceBatch(string batchId)
        {
            RequireMainThread();
            var batch = (s_executor?.CoreExecutor as IFlowSourceBatchExecutor)?.SourceBatch;
            if (batch == null || batch.batchId != batchId || batch.terminal) return;
            s_executor.RequestCancel(); RefreshUpdateSubscription();
        }
    }
}
