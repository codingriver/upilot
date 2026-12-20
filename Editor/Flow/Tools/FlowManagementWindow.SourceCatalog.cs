using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowManagementWindow
    {
        private readonly List<FlowSourceCatalogFile> _sourceFiles = new();
        private readonly HashSet<string> _sourceCollapsed = new(StringComparer.Ordinal);
        private readonly HashSet<string> _sourceExpanded = new(StringComparer.Ordinal);
        private CancellationTokenSource _sourceCatalogCts;
        private CancellationTokenSource _sourceScanCts;
        [NonSerialized] private FlowSourceValidationResult _sourceCatalogValidation;
        [NonSerialized] private FlowSourceDiagnostic[] _sourceScanDiagnostics = Array.Empty<FlowSourceDiagnostic>();
        [NonSerialized] private bool _sourceScanned, _sourceScanComplete, _sourceDiscoveryFinished, _sourceSavingCache;
        [NonSerialized] private bool _retainingSourceSnapshot;
        [NonSerialized] private int _discoveredSourceCount;
        [NonSerialized] private string _sourceScannedRoot, _sourceCatalogNotice = "", _sourceProgress = "";
        [SerializeField] private string _sourceDetailKey, _sourceSearch = "";
        private Vector2 _sourceCatalogScroll;

        internal Func<string, IProgress<FlowSourceDiscoveryProgress>, CancellationToken, CancellationToken, Task<FlowSourceDiscoveryResult>> DiscoverSources =
            null;
        internal Func<string, FlowSourceCatalogFile[], string[][], Action<string>, CancellationToken, long, string[][],
            Task<FlowSourceBatchCheckpoint>> StartCatalogBatch = (id, files, rows, progress, token, time, defaults) =>
                FlowExecutionService.StartRunnerSourceBatchAsync(id, files, rows, progress, token, time, defaults, RunnerCaptureAdmissionAsync);
        internal Func<string, Func<bool>, Task<bool>> ConfirmCatalogRescan = (text, current) => Application.isBatchMode
            ? Task.FromResult(false) : FlowRunnerConfirmationWindow.OpenRescan(text, current).Decision;
        // Only a batch accepted by a click in this Runner can prompt about deferred preparation, once.
        [SerializeField] private string _manualRescanBatchId, _manualRescanRoot;
        private int _catalogOperationVersion;
        internal bool ScanningSources => _sourceScanCts != null && !_sourceScanCts.IsCancellationRequested
            && !_sourceDiscoveryFinished && _sourceCatalogCts != null;
        internal bool CatalogBusy => _sourceCatalogCts != null;
        internal IReadOnlyList<FlowSourceCatalogFile> CatalogFiles => _sourceFiles;
        internal string CatalogNotice => _sourceCatalogNotice;

        private sealed class SourceCatalogGui
        {
            internal FlowSourceCatalogFile[] Files;
            internal FlowSourceValidationResult Validation;
            internal FlowSourceDiagnostic[] Diagnostics;
            internal bool Busy, Restoring, Scanning, ScanOperation, Scanned, Complete, SavingCache;
            internal bool ScanJsonYaml, ScanCSharp;
            internal string Notice, Progress, Root, ConfiguredRoot;
        }
        private SourceCatalogGui _sourceCatalogGui;
        internal Func<string> ReadCatalogRoot = () => UPilotFlowProjectSettings.instance.CaseRootDirectory;
        private static string SourceRowKey(string path, string selectionId) => path + "\n" + selectionId;

        private void CaptureCatalogGui()
        {
            var options = ReadScanOptions();
            string configuredRoot = ReadCatalogRoot();
            if (_sourceScanned && _sourceScannedRoot != configuredRoot) { ClearCatalogGroupSelection(); _checkedSuiteRows.Clear(); }
            _sourceCatalogGui = new SourceCatalogGui { Files = _sourceFiles.ToArray(), Validation = _sourceCatalogValidation,
                Diagnostics = _sourceScanDiagnostics, Busy = _sourceCatalogCts != null, Restoring = _sourceRestoreCts != null, Scanning = ScanningSources,
                ScanOperation = _sourceScanCts != null && _sourceCatalogCts != null, Scanned = _sourceScanned,
                Complete = _sourceScanComplete, SavingCache = _sourceSavingCache,
                Notice = _sourceCatalogNotice, Progress = _sourceProgress, Root = _sourceScannedRoot,
                ConfiguredRoot = configuredRoot,
                ScanJsonYaml = options.scanJsonYaml, ScanCSharp = options.scanCSharp };
        }

        internal void SetCatalogExpanded(string key, bool expanded)
        {
            if (expanded) { _sourceCollapsed.Remove(key); _sourceExpanded.Add(key); }
            else { _sourceExpanded.Remove(key); _sourceCollapsed.Add(key); }
        }

        internal bool IsCatalogExpanded(string key, bool defaultExpanded = true) =>
            _sourceExpanded.Contains(key) || !_sourceCollapsed.Contains(key) && defaultExpanded;

        private static void DrawCatalogDeferredChecks(FlowDeferredArgumentCheck[] checks)
        {
            foreach (var item in checks ?? Array.Empty<FlowDeferredArgumentCheck>())
                EditorGUILayout.HelpBox("运行时待检查：" + item.selectionId + " / " + item.stepId + " / "
                    + string.Join(", ", item.fields), MessageType.Warning);
        }
        private static void DrawCatalogDiagnostics(FlowSourceDiagnostic[] diagnostics)
        {
            foreach (var item in diagnostics ?? Array.Empty<FlowSourceDiagnostic>())
            {
                EditorGUILayout.HelpBox(item.code + ": " + item.message + "\n" + item.sourcePath + " / " + item.path
                    + (item.line > 0 ? " (" + item.line + ":" + item.column + ")" : "")
                    + "\n" + string.Join(" / ", new[] { item.stage, item.caseId, item.selectionId, item.nodeId, item.stepId, item.valueOrigin }
                        .Where(value => !string.IsNullOrEmpty(value))),
                    item.severity == "error" ? MessageType.Error : item.severity == "warning" ? MessageType.Warning : MessageType.Info);

            }
        }
        private static void OpenCatalogSource(string path, int line = 0)
        {
            try
            {
                if (!UnityEditorInternal.InternalEditorUtility.OpenFileAtLineExternal(FlowSourcePaths.Capture().Resolve(path), line > 0 ? line : 1))
                    CodingRiver.UPilot.Logger.LogError("Flow", "[UPilot.Flow] 无法打开测试源文件：" + path);
            }
            catch (Exception error) { CodingRiver.UPilot.Logger.LogException(error); }
        }

        internal Task ScanFlowSourcesAsync(string root) => LoadFlowSourcesAsync(root, true);
        internal Task RefreshFlowSourcesAsync(string root) => LoadFlowSourcesAsync(root, false);

        private async Task LoadFlowSourcesAsync(string root, bool scan, string[] restoredPaths = null)
        {
            if (_sourceCatalogCts != null || _directoryPicking) return;
            var options = ReadScanOptions();
            if (!options.scanJsonYaml && !options.scanCSharp)
            { _sourceCatalogNotice = "请选择要加载的用例类型。"; return; }
            string normalizedRoot = SourceCache.NormalizeRoot(root);
            if (!scan && restoredPaths == null && (!_sourceScanned || SourceCache.NormalizeRoot(_sourceScannedRoot) != normalizedRoot
                || options.scanJsonYaml && !_loadedJsonYaml))
                scan = true;
            var paths = restoredPaths ?? _sourceFiles.Where(file => file.csharpSource == null).Select(file => file.sourcePath).ToArray();
            _manualRescanBatchId = null; // A user-initiated reload of the list already invalidates the old choices.
            _checkedSuiteRows.Clear();
            bool previousComplete = _sourceScanComplete;
            ClearPublicGroupPreviews();
            ClearCatalogGroupSelection();
            CancelSourceRestoreAndPreview();
            _sourceRestoreStarted = true;
            var owner = BeginSourceCatalogOperation();
            var scanOwner = _sourceScanCts = new CancellationTokenSource();
            _sourceDiscoveryFinished = !scan;
            _sourceSavingCache = false;
            // Keep a published snapshot intact until its replacement is read. A first scan can
            // still publish discovered placeholders progressively because there is no old list.
            bool retainSnapshot = _retainingSourceSnapshot = _sourceCacheHasScan;
            _discoveredSourceCount = 0;
            if (!retainSnapshot)
            {
                _sourceFiles.Clear(); _sourceScanDiagnostics = Array.Empty<FlowSourceDiagnostic>();
                _catalogTrees.Clear();
                _sourceScanned = true; _sourceScannedRoot = normalizedRoot; _sourceScanComplete = false;
                _sourceCacheHasScan = true; _lastSourceScanAt = DateTime.Now;
                _loadedJsonYaml = options.scanJsonYaml; _loadedCSharp = options.scanCSharp;
            }
            _sourceCatalogValidation = null; _sourceCatalogNotice = scan ? "正在扫描并读取用例…" : "正在重新读取用例…";
            bool readingFinished = false;
            var progress = new Progress<FlowSourceDiscoveryProgress>(item => {
                if (readingFinished || !ReferenceEquals(_sourceCatalogCts, owner) || owner.IsCancellationRequested || this == null) return;
                if (item.discoveryComplete) _sourceDiscoveryFinished = true;
                _discoveredSourceCount = item.discoveredFiles;
                _sourceProgress = "已发现 " + item.discoveredFiles + " 个来源，已读取 " + item.processedFiles + " 个；" + item.currentPath;
                _sourceCatalogNotice = scanOwner.IsCancellationRequested ? "扫描已停止，继续读取已发现的来源…"
                    : item.discoveryComplete ? "正在读取用例内容…" : "正在后台扫描用例…";
                if (item.file != null && !retainSnapshot)
                {
                    int index = _sourceFiles.FindIndex(file => file.sourcePath == item.file.sourcePath);
                    if (index < 0) _sourceFiles.Add(item.file);
                    else if (!item.file.validationPending || _sourceFiles[index].validationPending)
                    { _catalogTrees.Remove(_sourceFiles[index]); _sourceFiles[index] = item.file; }
                }
                Repaint();
            });
            try
            {
                await FlushSourceCacheAsync();
                owner.Token.ThrowIfCancellationRequested();
                var code = new FlowExecutionService.CSharpPreviewScan();
                Func<FlowSourceCatalogFile[]> discoverCode = ReadCSharpCatalog ?? code.Discover;
                Func<FlowCSharpPlanSource, CancellationToken, Task<FlowSourceCatalogFile>> previewCode = ReadCSharpPreview ?? code.ReadAsync;
                var result = scan
                    ? DiscoverSources != null ? await DiscoverSources(root, progress, owner.Token, scanOwner.Token)
                        : await FlowExecutionService.DiscoverFlowSourcePreviewsAsync(root, progress, owner.Token, scanOwner.Token,
                            options.scanJsonYaml, options.scanCSharp, ReadPresentationFileAsync, discoverCode, previewCode)
                    : await ReloadKnownSourcesAsync(root, options.scanJsonYaml ? paths : Array.Empty<string>(),
                        options.scanCSharp, previousComplete, progress, owner.Token, discoverCode, previewCode);
                readingFinished = true;
                if (!ReferenceEquals(_sourceCatalogCts, owner) || owner.IsCancellationRequested) return;
                // A group picked while browsing the previous snapshot cannot acquire new members.
                ClearCatalogGroupSelection();
                _checkedSuiteRows.Clear();
                _sourceFiles.Clear(); _sourceFiles.AddRange(result.files); _sourceScanDiagnostics = result.diagnostics;
                _catalogTrees.Clear();
                _preparedCSharpSources.Clear();
                _sourceScanned = _sourceCacheHasScan = true; _sourceScannedRoot = normalizedRoot;
                _loadedJsonYaml = options.scanJsonYaml; _loadedCSharp = options.scanCSharp;
                bool stopped = result.scanStopped || scanOwner.IsCancellationRequested;
                _sourceScanComplete = result.complete && !stopped;
                _lastSourceScanAt = DateTime.Now;
                PruneCatalogSelection();
                int errors = result.files.Count(file => file.preview?.diagnostics?.Any(item => item.severity == "error") == true);
                _sourceCatalogNotice = (stopped ? "扫描已停止，已发现来源读取完成（扫描范围不完整）"
                    : result.complete ? "用例读取完成" : "用例读取完成（来源范围不完整）") + "：" + CatalogSummary(result.files)
                    + (errors > 0 ? " · " + errors + " 个来源读取失败。" : "。");
                RequestLastRunSelection();
            }
            catch (OperationCanceledException) when (owner.IsCancellationRequested)
            { if (ReferenceEquals(_sourceCatalogCts, owner)) _sourceCatalogNotice = retainSnapshot
                    ? "读取已取消；保留原展示快照。" : "读取已取消；当前结果不完整。"; }
            catch (Exception error)
            { CodingRiver.UPilot.Logger.LogException(error); if (ReferenceEquals(_sourceCatalogCts, owner)) _sourceCatalogNotice = "用例加载未完成：" + error.Message
                    + (retainSnapshot ? "；保留原展示快照。" : ""); }
            finally
            {
                readingFinished = true;
                if (ReferenceEquals(_sourceCatalogCts, owner))
                {
                    _retainingSourceSnapshot = false;
                    _sourceDiscoveryFinished = true;
                    _sourceSavingCache = true;
                    _sourceProgress = "正在保存展示缓存…";
                    if (this != null) Repaint();
                    await FlushSourceCacheAsync();
                }
                if (ReferenceEquals(_sourceScanCts, scanOwner)) _sourceScanCts = null;
                scanOwner.Dispose();
                CompleteSourceCatalogOperation(owner);
            }
        }

        private async Task<FlowSourceCatalogFile> ReadPresentationFileAsync(string path, CancellationToken token)
        {
            try { return FlowExecutionService.PresentationFile(path, await ReadSourcePreview(path, token)); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                FlowExecutionService.ReportFlowPresentationFailure("FlowRunner.Preview", "读取用例内容：" + path, error);
                var field = error as FlowArgumentValidationException;
                return FlowExecutionService.PresentationFile(path, new FlowSourcePreview { diagnostics = new[] {
                    new FlowSourceDiagnostic { sourcePath = path, severity = "error", stage = field != null ? "definition" : "syntax",
                        code = field?.Code ?? "FLOW_SOURCE_PREVIEW_FAILED", path = field?.FieldPath,
                        message = "读取失败：" + error.Message }
                } });
            }
        }

        private async Task<FlowSourceDiscoveryResult> ReloadKnownSourcesAsync(string root, string[] paths, bool includeCode,
            bool complete, IProgress<FlowSourceDiscoveryProgress> progress, CancellationToken token,
            Func<FlowSourceCatalogFile[]> discoverCode,
            Func<FlowCSharpPlanSource, CancellationToken, Task<FlowSourceCatalogFile>> previewCode)
        {
            var files = paths.Select(path => new FlowSourceCatalogFile {
                sourcePath = path, sourceFormat = path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? "json" : "yaml",
                unvalidated = true, validationPending = true
            }).ToList();
            var diagnostics = new List<FlowSourceDiagnostic>();
            try { if (includeCode) files.AddRange(await FlowExecutionService.ReadCSharpFlowCatalogAsync(discoverCode, token)); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                FlowExecutionService.ReportFlowPresentationFailure("FlowRunner.Preview", "发现 C# 用例声明", error);
                diagnostics.Add(new FlowSourceDiagnostic { code = "FLOW_CSHARP_DISCOVERY_FAILED", severity = "error", message = error.Message });
                complete = false;
            }
            foreach (var file in files)
                progress.Report(new FlowSourceDiscoveryProgress { discoveredFiles = files.Count, file = file, discoveryComplete = true });
            for (int index = 0; index < files.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                if (files[index].csharpSource == null) files[index] = await ReadPresentationFileAsync(files[index].sourcePath, token);
                else files[index] = await previewCode(files[index].csharpSource, token);
                progress.Report(new FlowSourceDiscoveryProgress { discoveredFiles = files.Count, processedFiles = index + 1,
                    currentPath = files[index].sourcePath, file = files[index], discoveryComplete = true });
            }
            return new FlowSourceDiscoveryResult { rootDirectory = root, files = files.ToArray(), complete = complete, diagnostics = diagnostics.ToArray() };
        }

        internal void StopSourceScan()
        {
            if (!ScanningSources) return;
            _sourceScanCts.Cancel();
            if (!_retainingSourceSnapshot) _sourceScanComplete = false;
            _ = FlushSourceCacheAsync();
            _sourceCatalogNotice = "扫描已停止，继续读取已发现的 " + _discoveredSourceCount + " 个来源…";
            Repaint();
        }

        internal FlowSourceValidationRequest[] SelectedCatalogRequests() => CatalogRequests(CaptureCatalogRunTargets());
        private static FlowSourceValidationRequest[] CatalogRequests(CatalogRunTarget[] targets) => targets
            .Where(target => target.File.csharpSource == null).Select(target => new FlowSourceValidationRequest {
                sourcePath = target.File.sourcePath, sourceFormat = target.File.sourceFormat, selectionIds = target.SelectionIds
            }).ToArray();

        internal Task RunCatalogSelectionAsync(bool all = false, string search = null) =>
            RunCapturedCatalogTargetsAsync(all ? CaptureCatalogRunTargets(true, search) : CaptureCurrentSelectionTargets(), all);

        // The checkbox model is gone from the UI; keep it as a compatibility input for older callers.
        internal CatalogRunTarget[] CaptureCurrentSelectionTargets()
        {
            var checkedTargets = CaptureCatalogRunTargets();
            return checkedTargets.Length > 0 ? checkedTargets : CaptureHighlightedCatalogRunTargets();
        }

        private async Task RunCapturedCatalogTargetsAsync(CatalogRunTarget[] targets, bool all = false)
        {
            if (_catalogRunPreparing || !string.IsNullOrEmpty(RunSelectionBlockedReason(ReadCurrent(), CatalogBusy,
                _sourceScanned && _sourceScannedRoot != ReadCatalogRoot(), targets.Length, allowBusyPreflight: true))) return;
            string root = ReadCatalogRoot(), staleSelection;
            _catalogRunPreparing = true;
            _batchPreparationStartedAtUtcMs = FlowExecutionService.ClockNow;
            try { staleSelection = await RunCatalogTargetsAsync(targets, all, _batchPreparationStartedAtUtcMs, root); }
            finally
            {
                _catalogRunPreparing = false;
                _batchPreparationStartedAtUtcMs = 0;
                if (this != null) Repaint();
            }
            // The failed click owns neither a pending run nor the catalog while waiting for the user.
            if (staleSelection != null) await OfferCatalogRescanAsync(root, "本次运行未提交。", staleSelection);
        }

        private async Task<string> RunCatalogTargetsAsync(CatalogRunTarget[] targets, bool all, long requestedAtUtcMs, string root)
        {
            if (_sourceCatalogCts != null || targets.Length == 0) return null;
            string operationId = "editor-catalog-" + Guid.NewGuid().ToString("N");
            FlowJournal.Record(operationId, "request.received", "点击运行全部；范围=" + (all ? "筛选结果" : "高亮选择") + "；来源数=" + targets.Length, source: "Runner");
            foreach (var target in targets)
                FlowJournal.Record(operationId, "source.selected", "来源=" + target.File.sourcePath + "；选择="
                    + (target.SelectionIds == null ? "YAML 数据行" : string.Join(",", target.SelectionIds))
                    + "；默认 Case=" + string.Join(",", target.DefaultCaseIds ?? Array.Empty<string>()), source: "Runner");
            using var pending = FlowExecutionService.BeginPendingFlow(operationId);
            if (ShowingResults) Refresh(EditorApplication.timeSinceStartup); // Leave the old results as soon as this submission starts preparing.
            var eligible = FlowExecutionService.CaptureResetEligibility();
            var owner = BeginSourceCatalogOperation();
            _sourceProgress = "正在重新读取并校验所选内容…";
            try
            {
                owner.Token.ThrowIfCancellationRequested();
                var batch = await StartCatalogBatch(operationId,
                    targets.Select(target => target.File).ToArray(), targets.Select(target => target.SelectionIds).ToArray(),
                    phase => { if (ReferenceEquals(_sourceCatalogCts, owner)) { _sourceProgress = phase; Repaint(); } }, owner.Token, requestedAtUtcMs, targets.Select(target => target.DefaultCaseIds).ToArray());
                _sourceCatalogValidation = null;
                if (this != null && ReferenceEquals(_sourceCatalogCts, owner) && !owner.IsCancellationRequested)
                { _manualRescanBatchId = batch.batchId; _manualRescanRoot = root; }
                _sourceCatalogNotice = "已提交批次 " + batch.batchId + "；" + batch.policyDescription;
                FlowJournal.Record(operationId, "batch.accepted", _sourceCatalogNotice);
                Refresh(EditorApplication.timeSinceStartup);
                InspectCurrentExecution();
            }
            catch (FlowSourceSelectionChangedException changed)
            {
                FlowJournal.Record(operationId, "request.notSubmitted", changed.ToString(), "ERROR", source: "Runner");
                CodingRiver.UPilot.Logger.LogException(changed);
                if (this != null && ReferenceEquals(_sourceCatalogCts, owner) && !owner.IsCancellationRequested && eligible()) return changed.Message;
            }
            catch (RunnerAdmissionRefused refusal)
            {
                FlowJournal.Record(operationId, "request.notSubmitted", refusal.Message, source: "Runner");
                if (ReferenceEquals(_sourceCatalogCts, owner)) _sourceCatalogNotice = refusal.Message;
            }
            catch (OperationCanceledException) when (owner.IsCancellationRequested || !eligible())
            { FlowJournal.Record(operationId, "request.canceled", "启动前校验已取消；未提交执行。"); if (ReferenceEquals(_sourceCatalogCts, owner)) _sourceCatalogNotice = "启动前校验已取消；未提交执行。"; }
            catch (Exception error) { FlowJournal.Record(operationId, "request.error", error.ToString(), "EXCEPTION"); CodingRiver.UPilot.Logger.LogException(error); if (ReferenceEquals(_sourceCatalogCts, owner)) _sourceCatalogNotice = "启动结果未确认，请查看当前任务：" + error.Message; }
            finally { CompleteSourceCatalogOperation(owner); }
            return null;
        }

        private void ObserveManualSelectionFailure(FlowSourceBatchCheckpoint batch)
        {
            if (CatalogBusy || batch?.terminal != true || string.IsNullOrEmpty(_manualRescanBatchId) || batch.batchId != _manualRescanBatchId) return;
            _manualRescanBatchId = null; // Consume before presenting: repeated snapshots cannot reopen the dialog.
            var stale = batch.items?.FirstOrDefault(item => item?.errorCode == FlowSourceSelectionChangedException.ErrorCode
                && item.status == "Failed" && string.IsNullOrEmpty(item.suiteRunId));
            if (stale != null) _ = OfferCatalogRescanAsync(_manualRescanRoot, "本批次已结束；过期的测试项未执行。", stale.detail);
        }

        private async Task OfferCatalogRescanAsync(string root, string outcome, string detail)
        {
            int version = _catalogOperationVersion;
            bool Current() => this != null && version == _catalogOperationVersion && !CatalogBusy && !_directoryPicking && ReadCatalogRoot() == root;
            if (!Current()) return;
            string text = outcome + "\n" + detail + "\n\n重新扫描将清空旧的高亮选择。请确认新的测试项后手动运行，不会自动重跑。";
            _sourceCatalogNotice = text;
            Repaint();
            try
            {
                if (!await ConfirmCatalogRescan(text, Current) || !Current()) return;
                SwitchRunnerPane(RunnerPane.Catalog);
                await ScanFlowSourcesAsync(root);
            }
            catch (Exception error) { FlowExecutionService.ReportFlowPresentationFailure("FlowRunner", "提示重新扫描用例", error); }
        }

        private CancellationTokenSource BeginSourceCatalogOperation()
        {
            ++_catalogOperationVersion;
            CancelSourceRestoreAndPreview();
            _sourceCatalogValidation = null;
            return _sourceCatalogCts = new CancellationTokenSource();
        }
        private void CompleteSourceCatalogOperation(CancellationTokenSource owner)
        {
            if (ReferenceEquals(_sourceCatalogCts, owner))
            { _sourceCatalogCts = null; _sourceProgress = ""; _sourceSavingCache = false; }
            owner.Dispose(); if (this != null) Repaint();
        }
        private void CancelSourceCatalogPresentation()
        {
            ++_catalogOperationVersion;
            var scan = _sourceScanCts; _sourceScanCts = null; scan?.Cancel();
            var owner = _sourceCatalogCts; _sourceCatalogCts = null; owner?.Cancel();
            _sourceCatalogGui = null; _sourceCatalogValidation = null;
        }

        private void OnFocus()
        {
            Refresh(EditorApplication.timeSinceStartup);
            RequestLastRunSelection(true);
        }
    }
}
