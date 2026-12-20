using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowManagementWindow
    {
        internal Action<NodeContext> OpenNodeContext = ShowNodeContext;
        internal sealed class NodeContext
        {
            internal string path, resultJson;
            internal string caseIds, selectionIds, reportDirectories, errorSummary;
            internal FlowSourceCatalogFile[] sources = Array.Empty<FlowSourceCatalogFile>();
            internal int line = 1;
            internal int selectedCount;
            internal Action runSelected;
            internal string runSelectedLabel, runSelectedBlockedReason;
            internal Action runWholeSuite;
            internal string runWholeSuiteBlockedReason;
            internal CatalogRunTarget[] wholeSuiteTargets;
        }

        private sealed class CatalogRunOrigin
        {
            internal string sourcePath, caseId, selectionId;
        }

        // Presentation provenance for this window's original submission, never execution state.
        private string _catalogRunOperationId, _catalogRunPlanHash;
        private readonly Dictionary<string, CatalogRunOrigin> _catalogRunOrigins = new(StringComparer.Ordinal);
        private sealed class RuntimeOriginCache
        {
            internal FlowPlan plan;
            internal readonly Dictionary<(string CaseId, string SelectionId), CatalogRunOrigin> origins = new();
        }
        private RuntimeOriginCache _runtimeOrigins, _guiRuntimeOrigins;

        private void ClearRuntimeOriginCache()
        {
            _runtimeOrigins = _guiRuntimeOrigins = null;
            _catalogRunOrigins.Clear();
            _catalogRunOperationId = _catalogRunPlanHash = null;
        }

        // Prepare at snapshot acceptance (or an explicit context query), never during painting.
        // Plans are immutable; unchanged snapshots reuse the same small index, including misses.
        private void PrepareRuntimeOrigins(FlowExecutionService.CurrentSnapshot snapshot)
        {
            var plan = KnownSnapshot(snapshot) && snapshot.suite?.planHash == snapshot.acceptedPlan?.PlanHash
                ? snapshot.acceptedPlan : null;
            if (ReferenceEquals(_runtimeOrigins?.plan, plan)) return;
            var cache = new RuntimeOriginCache { plan = plan };
            _runtimeOrigins = cache;
            if (plan == null) return;
            try
            {
                var map = FlowStepJsonCodec.ParseObject(plan.SourceMapJson);
                string fallback = null;
                bool fallbackRead = false;
                for (int index = 0; index < plan.Suite.Selection.Count; index++)
                {
                    var row = plan.Suite.Selection[index];
                    string source = FlowSchemaApi.Property(FlowSchemaApi.Property(map,
                        "selection[" + index.ToString(CultureInfo.InvariantCulture) + "]"), "sourcePath")?.Value;
                    if (source == null)
                    {
                        if (!fallbackRead)
                        {
                            fallback = FlowSchemaApi.Property(FlowStepJsonCodec.ParseObject(plan.SourceJson), "path")?.Value;
                            fallbackRead = true;
                        }
                        source = fallback;
                    }
                    cache.origins[(row.CaseId, row.SelectionId)] = CreateRunOrigin(source, row.CaseId, row.SelectionId);
                }
                FlowExecutionService.CloseFlowPresentationDiagnostics("FlowRunner.Origins");
            }
            catch (Exception error)
            {
                cache.origins.Clear(); // Do not publish a partial or repeatedly reparsed mapping.
                FlowExecutionService.ReportFlowPresentationFailure("FlowRunner.Origins", "读取运行来源映射", error);
            }
        }

        internal void RememberCatalogRunSources(string operationId, FlowSourceValidationResult combined,
            IReadOnlyList<FlowSourceValidationResult> sources)
        {
            _catalogRunOrigins.Clear();
            _catalogRunOperationId = operationId;
            _catalogRunPlanHash = combined?.compiledPlan?.PlanHash;
            var selections = combined?.compiledPlan?.Suite.Selection;
            if (selections == null || sources == null) return;
            var originals = sources.SelectMany(source => source.compiledPlan.Suite.Selection.Select(row =>
                new CatalogRunOrigin { sourcePath = source.sourcePath, caseId = row.CaseId, selectionId = row.SelectionId })).ToArray();
            if (originals.Length != selections.Count) return;
            for (int i = 0; i < originals.Length; i++) _catalogRunOrigins.Add(selections[i].SelectionId, originals[i]);
        }

        internal static string CatalogNodePath(string source, string caseId, string selectionId) => source
            + (string.IsNullOrEmpty(caseId) ? "" : " / Case: " + caseId)
            + (selectionId == null ? "" : " / Selection: " + selectionId);

        private static bool KnownSnapshot(FlowExecutionService.CurrentSnapshot snapshot) =>
            snapshot?.initialized == true && string.IsNullOrEmpty(snapshot.error);

        private CatalogRunOrigin RuntimeOrigin(FlowExecutionService.CurrentSnapshot snapshot, FlowStepSuiteCaseResult item,
            FlowSourceCatalogFile candidate = null)
        {
            var plan = snapshot.acceptedPlan;
            if (plan == null || plan.PlanHash != snapshot.suite.planHash) return null;
            if (_catalogRunOperationId == snapshot.suite.operationId && _catalogRunPlanHash == plan.PlanHash
                && _catalogRunOrigins.TryGetValue(item.rowId ?? "", out var remembered)) return remembered;
            // A Layout/Repaint pair keeps its original display cache even if a new sample arrives.
            if (!ReferenceEquals(snapshot, _gui)) PrepareRuntimeOrigins(snapshot);
            var cache = ReferenceEquals(snapshot, _gui) ? _guiRuntimeOrigins : _runtimeOrigins;
            if (!ReferenceEquals(cache?.plan, plan)
                || !cache.origins.TryGetValue((item.caseId, item.rowId), out var origin)) return null;
            if (!string.IsNullOrEmpty(origin.sourcePath)) return origin;
            if (candidate?.validation?.compiledPlan?.PlanHash == plan.PlanHash
                && _sourceFiles.Count(file => file.validation?.compiledPlan?.PlanHash == plan.PlanHash) <= 1)
                return CreateRunOrigin(candidate.sourcePath, item.caseId, item.rowId);
            return null;
        }

        private static CatalogRunOrigin CreateRunOrigin(string source, string caseId, string selectionId)
        {
            // Source-set compilation prefixes both identities; only strip its exact shared namespace.
            if (selectionId.StartsWith("file", StringComparison.Ordinal))
            {
                int end = selectionId.IndexOf('_', 4);
                if (end >= 8 && selectionId.Substring(4, end - 4).All(char.IsDigit)
                    && caseId.StartsWith(selectionId.Substring(0, end + 1), StringComparison.Ordinal))
                { caseId = caseId.Substring(end + 1); selectionId = selectionId.Substring(end + 1); }
            }
            return new CatalogRunOrigin { sourcePath = source, caseId = caseId, selectionId = selectionId };
        }

        private static bool SameSource(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
            if (a.StartsWith("csharp:", StringComparison.Ordinal) || b.StartsWith("csharp:", StringComparison.Ordinal))
                return string.Equals(a, b, StringComparison.Ordinal);
            string root = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            return string.Equals(AbsoluteSourceFilePath(root, a), AbsoluteSourceFilePath(root, b), HistoryPathComparison);
        }

        internal NodeContext CreateCatalogContext(FlowSourceCatalogFile file, string caseId, string selectionId,
            FlowExecutionService.CurrentSnapshot snapshot)
        {
            var context = new NodeContext { path = CatalogNodePath(file.sourcePath, caseId, selectionId), sources = new[] { file },
                caseIds = caseId, selectionIds = selectionId,
                line = file.validation?.diagnostics?.FirstOrDefault(row => row.line > 0
                    && (string.IsNullOrEmpty(caseId) || row.caseId == caseId))?.line ?? 1 };
            if (!KnownSnapshot(snapshot) || snapshot.suite == null) return context;
            var rows = snapshot.suite.caseRuns.Where(item => {
                var origin = RuntimeOrigin(snapshot, item, file);
                return origin != null && SameSource(origin.sourcePath, file.sourcePath)
                    && (string.IsNullOrEmpty(caseId) ? CatalogTree(file).Children.Any(node => node.CaseId == origin.caseId
                        && (node.SourceLeaf || node.SelectionId == origin.selectionId)) : origin.caseId == caseId)
                    && (selectionId == null || origin.selectionId == selectionId);
            }).ToArray();
            bool entireSuite = string.IsNullOrEmpty(caseId) && selectionId == null && rows.Length > 0
                && rows.Length == snapshot.suite.caseRuns.Length;
            context.resultJson = ResultClipboardJson(context.path, snapshot, rows, entireSuite);
            context.caseIds = caseId;
            context.selectionIds = selectionId;
            SetResultCopyDetails(context, rows);
            return context;
        }

        private static string JoinDistinct(IEnumerable<string> values) => string.Join("\n",
            values.Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.Ordinal));

        private static void SetResultCopyDetails(NodeContext context, IEnumerable<FlowStepSuiteCaseResult> rows)
        {
            var results = rows.Where(row => row != null).ToArray();
            if (string.IsNullOrEmpty(context.caseIds))
                context.caseIds = JoinDistinct(results.Select(row => row.caseId));
            if (string.IsNullOrEmpty(context.selectionIds))
                context.selectionIds = JoinDistinct(results.Select(row => row.rowId));
            if (string.IsNullOrEmpty(context.reportDirectories))
                context.reportDirectories = JoinDistinct(results.Select(row => row.reportDirectory));
            if (string.IsNullOrEmpty(context.errorSummary))
                context.errorSummary = JoinDistinct(results
                    .Where(row => !string.IsNullOrEmpty(row.errorCode) || !string.IsNullOrEmpty(row.detail))
                    .Select(row => {
                        string title = string.IsNullOrEmpty(row.displayName) ? row.caseId : row.displayName;
                        if (!string.IsNullOrEmpty(row.rowId)) title += " / " + row.rowId;
                        return title + ": " + row.errorCode
                            + (string.IsNullOrEmpty(row.detail) ? "" : " " + row.detail);
                    }));
        }

        internal NodeContext CreateRuntimeContext(FlowExecutionService.CurrentSnapshot snapshot, FlowStepSuiteCaseResult item = null)
        {
            var context = new NodeContext { path = "Flow Runs" };
            if (!KnownSnapshot(snapshot)) return context;
            var suite = snapshot.suite;
            if (suite == null) return context;
            context.path += " / Suite: " + suite.suiteRunId;
            var rows = item == null ? suite.caseRuns : new[] { item };
            if (item != null)
            {
                var origin = RuntimeOrigin(snapshot, item);
                context.path = origin == null ? CatalogNodePath(context.path, item.caseId, item.rowId)
                    : CatalogNodePath(origin.sourcePath, origin.caseId, origin.selectionId) + " / Run: " + item.runId;
            }
            context.sources = rows.Select(row => RuntimeOrigin(snapshot, row)?.sourcePath).Where(path => !string.IsNullOrEmpty(path))
                .Distinct(StringComparer.Ordinal).Select(path => _sourceFiles.FirstOrDefault(file => SameSource(file.sourcePath, path))
                    ?? (path.StartsWith("csharp:", StringComparison.Ordinal) ? null : new FlowSourceCatalogFile { sourcePath = path }))
                .Where(file => file != null).ToArray();
            context.resultJson = ResultClipboardJson(context.path, snapshot, rows, item == null);
            context.caseIds = item?.caseId;
            context.selectionIds = item?.rowId;
            SetResultCopyDetails(context, rows);
            return context;
        }

        internal NodeContext CreateRunListContext(FlowRunListNode node)
        {
            var row = Latest?.suite?.suiteRunId == node.suiteRunId
                ? Latest.suite.caseRuns.FirstOrDefault(item => item.caseInstanceId == node.caseInstanceId) : null;
            if (row != null) return CreateRuntimeContext(Latest, row);
            var context = new NodeContext { path = CatalogNodePath(node.sourcePath ?? "Flow Runs", node.caseId, node.selectionId)
                + (node.runId == null ? "" : " / Run: " + node.runId), caseIds = node.caseId, selectionIds = node.selectionId };
            var sources = node.group ? _runSession.nodes.Where(item => item.parent == node.key).Select(item => item.sourcePath)
                : new[] { node.sourcePath };
            context.sources = sources.Where(path => !string.IsNullOrEmpty(path)).Distinct(StringComparer.Ordinal)
                .Select(path => _sourceFiles.FirstOrDefault(file => SameSource(file.sourcePath, path))
                    ?? (path.StartsWith("csharp:", StringComparison.Ordinal) ? null : new FlowSourceCatalogFile { sourcePath = path }))
                .Where(file => file != null).ToArray();
            var record = _runSession.records.FirstOrDefault(item => item.suite.suiteRunId == node.suiteRunId && item.Result.runId == node.runId);
            if (record != null)
            {
                context.resultJson = ResultClipboardJson(context.path,
                    new FlowExecutionService.CurrentSnapshot { initialized = true, suite = record.suite }, record.suite.caseRuns, false);
                SetResultCopyDetails(context, record.suite.caseRuns);
            }
            if (node.group)
            {
                var children = _runSession.nodes.Where(item => item.parent == node.key).ToArray();
                var records = _runSession.records.Where(item => children.Any(child => child.suiteRunId == item.suite.suiteRunId
                    && child.caseInstanceId == item.Result.caseInstanceId && child.runId == item.Result.runId)).ToArray();
                if (records.Length > 0)
                    SetResultCopyDetails(context, records.SelectMany(item => item.suite.caseRuns));
                if (records.Length > 0) context.resultJson = JsonUtility.ToJson(new RunListClipboardResult {
                    path = context.path, sessionKey = _runSession.key, status = node.status, terminal = RunNodeFinished(node.status),
                    results = records.Select(item => JsonUtility.FromJson<ClipboardResult>(ResultClipboardJson(context.path,
                        new FlowExecutionService.CurrentSnapshot { initialized = true, suite = item.suite }, item.suite.caseRuns, false))).ToArray()
                }, true);
            }
            return context;
        }

        [Serializable] private sealed class RunListClipboardResult
        {
            public int version = 1;
            public string path, sessionKey, status;
            public string scope = "所选 Suite 中已结束的运行实例；准备中及未执行项不计入";
            public bool terminal;
            public ClipboardResult[] results;
        }

        [Serializable] private sealed class ClipboardResult
        {
            public int version = 1;
            public string path, suiteRunId, operationId, planHash, suiteStatus, scope;
            public bool suiteTerminal;
            public string suiteErrorCode, suiteDetail, suiteReportDirectory;
            public ClipboardCase[] cases;
        }

        [Serializable] private sealed class ClipboardCase
        {
            public FlowStepSuiteCaseResult result;
            public FlowStepError error;
            public FlowStepError[] secondaryErrors;
            public FlowReportCase[] steps;
            public string stepDetails;
        }

        private string ResultClipboardJson(string path, FlowExecutionService.CurrentSnapshot snapshot,
            FlowStepSuiteCaseResult[] rows, bool entireSuite)
        {
            var finished = rows.Where(row => row.finishedAtUtcMs > 0 || row.status == "Skipped").ToArray();
            if (finished.Length == 0 && !(entireSuite && snapshot.suite.terminal)) return null;
            return JsonUtility.ToJson(new ClipboardResult {
                path = path, suiteRunId = snapshot.suite.suiteRunId, operationId = snapshot.suite.operationId,
                planHash = snapshot.suite.planHash, suiteStatus = snapshot.suite.status, suiteTerminal = snapshot.suite.terminal,
                scope = entireSuite ? "Suite（包含未执行项）" : "所选节点的已完成结果；运行中及未执行项不计入",
                suiteErrorCode = entireSuite ? snapshot.suite.errorCode : null,
                suiteDetail = entireSuite ? snapshot.suite.detail : null,
                suiteReportDirectory = snapshot.suite.reportDirectory,
                cases = (entireSuite ? rows : finished).Select(row => ClipboardCaseResult(snapshot, row)).ToArray()
            }, true);
        }

        private ClipboardCase ClipboardCaseResult(FlowExecutionService.CurrentSnapshot snapshot, FlowStepSuiteCaseResult item)
        {
            var observation = _pinnedExecution?.run?.runId == item.runId ? _pinnedExecution : null;
            var run = observation?.run ?? (snapshot.run?.runId == item.runId ? snapshot.run : null);
            bool matches = run?.terminal == true && run.runId == item.runId && run.operationId == snapshot.suite.operationId
                && run.serviceLifecycleId == snapshot.suite.serviceLifecycleId;
            bool historyMatches = History != null && _historyRequest != null && _historyRequest.runId == item.runId
                && HistoryDeclarationMatches(snapshot.suite, _historyRequest);
            return new ClipboardCase {
                result = item, error = matches ? run.error : null, secondaryErrors = matches ? run.secondaryErrors.ToArray() : Array.Empty<FlowStepError>(),
                stepDetails = historyMatches ? "来自已核验报告" : matches ? "来自执行器终态快照" : "步骤详情尚未加载；Case 错误和报告位置见 result",
                steps = historyMatches ? History.steps : matches ? run.steps.Select(step => new FlowReportCase {
                    id = step.instanceId, stage = step.stage, outcome = step.outcome.ToString(), startedAtUtcMs = step.startedAtUtcMs,
                    finishedAtUtcMs = step.finishedAtUtcMs, cleanupState = step.cleanupState,
                    errorCode = step.error?.code, detail = step.error?.message, errorDiagnostic = step.error?.diagnostic
                }).ToArray() : Array.Empty<FlowReportCase>()
            };
        }

        private void HandleNodeContext(Rect rect, Func<NodeContext> create)
        {
            var current = Event.current;
            // UI Toolkit's IMGUIContainer forwards right MouseDown without guaranteeing a
            // ContextClick. Handle it before Buttons/Foldouts can consume the gesture.
            bool rightMouseDown = current.type == EventType.MouseDown && current.button == 1;
            if (!(rightMouseDown || current.type == EventType.ContextClick) || !rect.Contains(current.mousePosition)) return;
            try { OpenNodeContext(create()); }
            catch (Exception error) { CodingRiver.UPilot.Logger.LogException(error); }
            current.Use();
        }

        internal static GenericMenu CreateNodeContextMenu(NodeContext context)
        {
            // All clipboard text and targets are frozen now; a later run cannot retarget this menu.
            var menu = new GenericMenu();
            if (context.selectedCount > 0)
                menu.AddDisabledItem(new GUIContent("已高亮 " + context.selectedCount + " 项"));
            if (context.runSelected != null)
            {
                var label = new GUIContent(context.runSelectedLabel ?? "运行全部");
                if (string.IsNullOrEmpty(context.runSelectedBlockedReason)) menu.AddItem(label, false, () => context.runSelected());
                else menu.AddDisabledItem(new GUIContent(label.text, context.runSelectedBlockedReason));
            }
            if (context.runWholeSuite != null)
            {
                if (string.IsNullOrEmpty(context.runWholeSuiteBlockedReason))
                    menu.AddItem(new GUIContent("运行整个套件"), false, () => context.runWholeSuite());
                else menu.AddDisabledItem(new GUIContent("运行整个套件", context.runWholeSuiteBlockedReason));
            }
            menu.AddSeparator("");
            menu.AddItem(new GUIContent("复制路径"), false, () => EditorGUIUtility.systemCopyBuffer = context.path);
            if (context.sources.Length > 0)
                menu.AddItem(new GUIContent("复制文件路径"), false, () => CopySourceFilePaths(context.sources));
            else menu.AddDisabledItem(new GUIContent("复制文件路径"));
            if (!string.IsNullOrEmpty(context.caseIds))
                menu.AddItem(new GUIContent("复制 Case ID"), false, () => EditorGUIUtility.systemCopyBuffer = context.caseIds);
            if (!string.IsNullOrEmpty(context.selectionIds))
                menu.AddItem(new GUIContent("复制 Selection ID"), false, () => EditorGUIUtility.systemCopyBuffer = context.selectionIds);
            if (!string.IsNullOrEmpty(context.reportDirectories))
                menu.AddItem(new GUIContent("复制报告目录"), false, () => EditorGUIUtility.systemCopyBuffer = context.reportDirectories);
            if (!string.IsNullOrEmpty(context.errorSummary))
                menu.AddItem(new GUIContent("复制错误摘要"), false, () => EditorGUIUtility.systemCopyBuffer = context.errorSummary);
            if (!string.IsNullOrEmpty(context.resultJson))
                menu.AddItem(new GUIContent("复制测试结果"), false, () => EditorGUIUtility.systemCopyBuffer = context.resultJson);
            else menu.AddDisabledItem(new GUIContent("复制测试结果"));
            menu.AddSeparator("");
            if (context.sources.Length == 1)
            {
                var source = context.sources[0];
                if (source.csharpSource != null)
                    menu.AddItem(new GUIContent("定位 C# 定义"), false, () => LocateCSharpDefinition(source.csharpSource));
                else menu.AddItem(new GUIContent("打开源文件"), false, () => OpenCatalogSource(source.sourcePath, context.line));
            }
            else menu.AddDisabledItem(new GUIContent("打开源文件"));
            return menu;
        }

        private static void ShowNodeContext(NodeContext context) => CreateNodeContextMenu(context).ShowAsContext();

        internal static string AbsoluteSourceFilePath(string projectRoot, string sourcePath) =>
            Path.GetFullPath(Path.IsPathRooted(sourcePath) ? sourcePath : Path.Combine(projectRoot, sourcePath));

        private static async void CopySourceFilePaths(FlowSourceCatalogFile[] sources)
        {
            try
            {
                string projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
                var result = new List<string>();
                foreach (var source in sources)
                {
                    if (source.csharpSource == null) { result.Add(AbsoluteSourceFilePath(projectRoot, source.sourcePath)); continue; }
                    var declaration = source.csharpSource;
                    var files = UnityEditor.Compilation.CompilationPipeline.GetAssemblies()
                        .Where(assembly => assembly.name == declaration.assemblyName).SelectMany(assembly => assembly.sourceFiles).ToArray();
                    var definitions = await Task.Run(() => FindCSharpDefinitions(declaration, files));
                    if (definitions.Length != 1) throw new InvalidDataException("无法唯一定位 C# 文件：" + declaration.typeName + "." + declaration.methodName);
                    result.Add(AbsoluteSourceFilePath(projectRoot, definitions[0].Path));
                }
                EditorGUIUtility.systemCopyBuffer = string.Join("\n", result.Distinct(StringComparer.Ordinal));
            }
            catch (Exception error) { CodingRiver.UPilot.Logger.LogException(error); }
        }
    }
}
