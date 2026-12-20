using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowManagementWindow
    {
        internal bool RestoreCatalogOnOpen = true;
        internal FlowSourceCatalogCache CatalogCache;
        internal Func<string, CancellationToken, Task<FlowSourcePreview>> ReadSourcePreview = FlowExecutionService.ReadFlowSourcePreviewAsync;
        internal Func<FlowSourceCatalogFile[]> ReadCSharpCatalog;
        internal Func<FlowCSharpPlanSource, CancellationToken, Task<FlowSourceCatalogFile>> ReadCSharpPreview;
        internal Func<string, CancellationToken, Task<FlowSourceCatalogCache.Snapshot>> ReadSourceCache;
        internal Func<FlowSourceCatalogCache.Snapshot, Task> WriteSourceCache;
        private CancellationTokenSource _sourceRestoreCts;
        [NonSerialized] private string _sourceCacheNotice = "";
        // 这些标记只对应当前内存目录，不能在目录集合被重建后继续沿用。
        [NonSerialized] private bool _sourceRestoreStarted, _sourceCacheHasScan;
        private bool _loadedJsonYaml = true, _loadedCSharp = true;

        private FlowSourceCatalogCache SourceCache => CatalogCache ??= new FlowSourceCatalogCache(
            Path.GetFullPath(Path.Combine(Application.dataPath, "..")));

        internal async Task RestoreSourceCatalogAsync(string root)
        {
            if (_sourceCatalogCts != null || _sourceRestoreCts != null) return;
            _sourceRestoreStarted = true;
            var owner = _sourceRestoreCts = new CancellationTokenSource();
            bool firstLoad = false;
            string[] legacy = null;
            try
            {
                var cache = SourceCache;
                var snapshot = cache.ReadMemory();
                if (snapshot == null)
                    snapshot = await (ReadSourceCache == null ? cache.LoadAsync(root, owner.Token) : ReadSourceCache(root, owner.Token));
                if (!ReferenceEquals(_sourceRestoreCts, owner) || this == null || owner.IsCancellationRequested) return;
                if (snapshot == null) firstLoad = true;
                else if (!string.Equals(cache.NormalizeRoot(root), snapshot.rootDirectory,
                    Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    _sourceCatalogNotice = "根目录已修改，请点击“扫描用例”重新加载。";
                else if (snapshot.schemaVersion == 1) legacy = snapshot.paths;
                else
                {
                    _sourceFiles.Clear();
                    _catalogTrees.Clear();
                    _sourceFiles.AddRange(snapshot.files.Select(file => file.Restore()));
                    RestoreCatalogViews(snapshot, !HasPriorityExecution(Latest) && string.IsNullOrEmpty(_inspectedRunId) && string.IsNullOrEmpty(_sourceDetailKey));
                    PruneCatalogSelection();
                    _sourceScannedRoot = snapshot.rootDirectory;
                    _sourceScanned = _sourceCacheHasScan = true;
                    _sourceScanComplete = snapshot.scanComplete;
                    _sourceScanDiagnostics = snapshot.diagnostics;
                    _loadedJsonYaml = snapshot.scanJsonYaml; _loadedCSharp = snapshot.scanCSharp;
                    if (snapshot.lastScanUtcMs > 0) _lastSourceScanAt = DateTimeOffset.FromUnixTimeMilliseconds(snapshot.lastScanUtcMs).LocalDateTime;
                    _sourceCatalogNotice = "已恢复展示缓存：" + CatalogSummary(_sourceFiles.ToArray()) + "。"
                        + (snapshot.scanComplete ? "" : " 上次加载范围不完整，可手动重新扫描。");
                    cache.Remember(snapshot);
                }
                Repaint();
            }
            catch (OperationCanceledException) when (owner.IsCancellationRequested) { }
            catch (Exception error) { ReportSourceCacheFailure("恢复展示缓存", error); }
            finally
            {
                if (ReferenceEquals(_sourceRestoreCts, owner)) _sourceRestoreCts = null;
                owner.Dispose();
            }
            if (this == null) return;
            if (firstLoad) await ScanFlowSourcesAsync(root);
            else if (legacy != null) await LoadFlowSourcesAsync(root, false, legacy);
        }

        private void CancelSourceRestoreAndPreview()
        {
            var restore = _sourceRestoreCts; _sourceRestoreCts = null; restore?.Cancel();
        }

        private FlowSourceCatalogCache.Snapshot CaptureSourceCache()
        {
            RememberCatalogView();
            return new() {
            catalogMode = (int)_catalogMode, caseView = _caseView, suiteView = _suiteView,
            rootDirectory = _sourceScannedRoot, scanComplete = _sourceScanComplete,
            scanJsonYaml = _loadedJsonYaml, scanCSharp = _loadedCSharp,
            lastScanUtcMs = _lastSourceScanAt == default ? 0 : new DateTimeOffset(_lastSourceScanAt).ToUnixTimeMilliseconds(),
            paths = _sourceFiles.Where(file => file.csharpSource == null).Select(file => file.sourcePath).ToArray(),
            files = _sourceFiles.Select(FlowSourceCatalogCache.Entry.From).ToArray(),
            diagnostics = _sourceScanDiagnostics,
            collapsedKeys = _sourceCollapsed.Where(IsSourceViewKey).ToArray(),
            expandedKeys = _sourceExpanded.Where(IsSourceViewKey).ToArray(),
            selectedKeys = _catalogSelectedKeys.Where(IsSourceViewKey).ToArray(), focusedKey = _catalogFocusedKey
            };
        }

        private bool IsSourceViewKey(string key) => IsSuiteGroupKey(key) || _sourceFiles.Any(file => key == file.sourcePath
            || key.StartsWith(file.sourcePath + "\n", StringComparison.Ordinal));

        internal Task FlushSourceCacheAsync()
        {
            if (!_sourceCacheHasScan) return Task.CompletedTask;
            return SaveSourceCacheAsync(CaptureSourceCache());
        }

        private async Task SaveSourceCacheAsync(FlowSourceCatalogCache.Snapshot snapshot)
        {
            try
            {
                await (WriteSourceCache == null ? SourceCache.SaveAsync(snapshot) : WriteSourceCache(snapshot));
                _sourceCacheNotice = "";
                FlowExecutionService.CloseFlowPresentationDiagnostics("FlowRunner.Cache");
            }
            catch (Exception error) { ReportSourceCacheFailure("保存展示缓存", error); }
        }

        private void ReportSourceCacheFailure(string operation, Exception error)
        {
            string path = CatalogCache?.CachePath ?? FlowSourceCatalogCache.RelativeCachePath;
            _sourceCacheNotice = operation + "失败：" + path + "；可手动扫描重建。";
            FlowExecutionService.ReportFlowPresentationFailure("FlowRunner.Cache", operation + "：" + path, error);
            if (this != null) Repaint();
        }

    }
}
