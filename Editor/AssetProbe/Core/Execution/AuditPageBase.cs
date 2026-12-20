using System;
using PackageDiagnostics = CodingRiver.UPilot.PackageDiagnostics;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    public abstract class AuditPageBase : IAuditPage
    {
        private const int MaxBatchMilliseconds = 8;
        private const int MaxBatchSteps = 200;
        private const int ResultRefreshBatchSize = 200;
        private const double HeartbeatYieldIntervalSeconds = 0.05d;
        private const double StatusRefreshIntervalSeconds = 0.2d;
        private const double ResultRefreshIntervalSeconds = 1.0d;

        private IEnumerator<AuditResultItem> m_scanEnumerator;
        private string m_runtimeScanId;
        private readonly Stopwatch m_stopwatch = new Stopwatch();
        private readonly AuditResultListView m_resultListView = new AuditResultListView();
        private bool m_cancelRequested;
        private bool m_resultViewDirty;
        private int m_newItemsSinceResultRefresh;
        private double m_lastHeartbeatYieldTime;
        private double m_lastStatusRefreshTime;
        private double m_lastResultRefreshTime;
        private string m_error;
        private readonly AuditResultViewDefinition m_resultViewDefinition;
        private readonly bool m_restoreViewPreferences;

        protected AuditPageBase(AuditMode mode, AuditResultViewDefinition resultViewDefinition = null, bool restoreViewPreferences = true)
        {
            Mode = mode;
            m_resultViewDefinition = resultViewDefinition;
            m_restoreViewPreferences = restoreViewPreferences;
            CurrentResult = CreateEmptyResult();
            m_resultListView.SetResult(CurrentResult);
        }

        public abstract AuditPageId PageId { get; }
        public AuditMode Mode { get; }
        public AuditResultSet CurrentResult { get; private set; }
        public bool IsRunning => m_scanEnumerator != null || m_runtimeScanId != null;
        public Action RepaintRequested { get; set; }
        public float Progress { get; protected set; }
        public string ProgressText { get; protected set; }

        protected virtual string TargetName => string.Empty;
        protected virtual string TargetId => string.Empty;
        protected virtual string ScopeDescription => string.Empty;
        protected virtual string ProgressContext => AuditNames.GetProgressContext(Mode);
        protected virtual string ProgressExecutionContext => "执行：Unity主线程";

        public void Draw(float height)
        {
            EditorGUILayout.LabelField(AuditNames.GetTitle(Mode), EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(AuditNames.GetDescription(Mode), MessageType.Info);
            DrawOptions();
            DrawRunToolbar();

            if (!string.IsNullOrEmpty(m_error))
            {
                EditorGUILayout.HelpBox(m_error, MessageType.Error);
            }

            if (IsRunning)
            {
                Rect progressRect = GUILayoutUtility.GetRect(10f, 18f, GUILayout.ExpandWidth(true));
                string progressText = string.Empty;
                if (!string.IsNullOrEmpty(ProgressContext))
                {
                    progressText = ProgressContext;
                }
                if (!string.IsNullOrEmpty(ProgressExecutionContext))
                {
                    progressText = string.IsNullOrEmpty(progressText)
                        ? ProgressExecutionContext
                        : $"{progressText}｜{ProgressExecutionContext}";
                }
                string currentProgressText = ProgressText ?? "正在检查...";
                progressText = string.IsNullOrEmpty(progressText)
                    ? currentProgressText
                    : $"{progressText}｜{currentProgressText}";
                EditorGUI.ProgressBar(progressRect, Mathf.Clamp01(Progress), progressText);
            }

            AuditStatistics statistics = CurrentResult.Statistics ?? new AuditStatistics();
            string dependencySummary = CurrentResult.HasDependencyScanMetadata
                ? $"  策略 {DependencyScanStrategyToolbar.GetDisplayName(CurrentResult.DependencyScanStrategy)}" +
                  $"  索引 {CurrentResult.DependencyIndexAssetCount}/{CurrentResult.DependencyIndexReferenceCount}" +
                  $"  校验 {CurrentResult.ValidatedCandidateCount}  回退 {CurrentResult.FallbackCount}"
                : string.Empty;
            EditorGUILayout.LabelField(
                $"模板 {CurrentResult.ConfigTemplateName}{dependencySummary}  结果 {CurrentResult.Items.Count} 项  忽略 {CurrentResult.IgnoredCount} 项  信息 {statistics.Infos}  警告 {statistics.Warnings}  错误 {statistics.Errors}  耗时 {CurrentResult.ElapsedSeconds:F2}s",
                EditorStyles.miniLabel);
            DrawResultSummary();
            AuditScanReportView.Draw(CurrentResult);

            float resultHeight = Mathf.Max(180f,
                height - GUILayoutUtility.GetLastRect().yMax - ResultActionsHeight - 8f);
            m_resultListView.DrawLayout(resultHeight, true,
                resultSet => AuditResultWindow.OpenSnapshot(resultSet));
            DrawResultActions();
        }

        protected abstract void DrawOptions();
        protected abstract bool ValidateInput(out string error);
        protected virtual IEnumerable<AuditResultItem> Scan() { yield break; }
        protected virtual AuditRequest CaptureRequest() => null;
        protected virtual void SavePagePreferences()
        {
        }

        protected virtual void DrawResultSummary()
        {
        }

        protected virtual float ResultActionsHeight => 0f;

        protected virtual void DrawResultActions()
        {
        }

        protected AuditResultItem SelectedResultItem => m_resultListView.SelectedItem;

        protected IReadOnlyList<AuditResultItem> SelectedResultItems => m_resultListView.SelectedItems;

        protected IReadOnlyList<AuditResultItem> CheckedResultItems => m_resultListView.CheckedItems;

        protected AuditResultViewMode ResultViewMode => m_resultListView.ViewMode;

        private protected AuditScanReport ScanReport => CurrentResult.ScanReport;

        protected AuditResultSet CreateCheckedResultSnapshot()
        {
            return m_resultListView.CreateCheckedResultSet();
        }

        protected bool TrySetResultViewMode(AuditResultViewMode viewMode)
        {
            return m_resultListView.TrySetViewMode(viewMode);
        }

        protected void ClearResultSelection()
        {
            m_resultListView.ClearSelection();
        }

        protected void ClearCheckedResults()
        {
            m_resultListView.ClearCheckedItems();
        }

        protected void RestartAudit()
        {
            if (!IsRunning) StartAudit();
        }

        protected virtual void ResetPageState()
        {
        }

        protected void SetDependencyScanMetadata(DependencyScanStrategy strategy,
            string indexVersion = null, int indexAssetCount = 0, int indexReferenceCount = 0)
        {
            CurrentResult.HasDependencyScanMetadata = true;
            CurrentResult.DependencyScanStrategy = strategy;
            CurrentResult.DependencyIndexVersion = indexVersion ?? string.Empty;
            CurrentResult.DependencyIndexAssetCount = indexAssetCount;
            CurrentResult.DependencyIndexReferenceCount = indexReferenceCount;
        }

        protected void AddDependencyValidationCount(int count = 1)
        {
            CurrentResult.ValidatedCandidateCount += Mathf.Max(0, count);
        }

        protected void AddDependencyFallbackCount(int count = 1)
        {
            CurrentResult.FallbackCount += Mathf.Max(0, count);
        }

        protected bool IsCancellationRequested => m_cancelRequested;

        /// <summary>
        /// 长循环内调用。达到心跳间隔或收到取消请求时返回 true，调用方应 yield return YieldHeartbeat(...)。
        /// </summary>
        protected bool ShouldYieldHeartbeat()
        {
            if (m_cancelRequested) return true;
            double now = EditorApplication.timeSinceStartup;
            if (now - m_lastHeartbeatYieldTime < HeartbeatYieldIntervalSeconds) return false;
            m_lastHeartbeatYieldTime = now;
            return true;
        }

        /// <summary>
        /// 返回 null 作为扫描心跳，TickScan 会暂停当前批次，让编辑器 UI 有机会刷新和响应取消。
        /// </summary>
        protected AuditResultItem YieldHeartbeat(string progressText = null, float progress = -1f)
        {
            if (!string.IsNullOrEmpty(progressText)) ProgressText = progressText;
            if (progress >= 0f) Progress = Mathf.Clamp01(progress);
            return null;
        }

        protected void RefreshResultView()
        {
            CurrentResult.RefreshStatistics();
            m_resultListView.SetResult(CurrentResult);
            m_resultViewDirty = false;
            m_newItemsSinceResultRefresh = 0;
            m_lastResultRefreshTime = EditorApplication.timeSinceStartup;
        }

        private void DrawRunToolbar()
        {
            EditorGUILayout.BeginHorizontal();
            using (new EditorGUI.DisabledScope(IsRunning))
            {
                if (GUILayout.Button("开始检查", GUILayout.Width(90f))) StartAudit();
            }

            using (new EditorGUI.DisabledScope(!IsRunning))
            {
                if (GUILayout.Button("取消", GUILayout.Width(60f))) m_cancelRequested = true;
            }

            using (new EditorGUI.DisabledScope(IsRunning))
            {
                if (GUILayout.Button("清空结果", GUILayout.Width(80f))) ClearResult();
            }

            var exportCsvContent = new GUIContent(
                "导出 CSV", "导出当前搜索、筛选和排序后的全部结果，不受分页影响。");
            var exportJsonContent = new GUIContent(
                "导出 JSON", "导出当前搜索、筛选和排序后的全部结果，不受分页影响。");
            var exportTextContent = new GUIContent(
                "导出 TXT", "选择简要或详细文本结构，导出当前搜索、筛选和排序后的全部结果。");
            using (new EditorGUI.DisabledScope(IsRunning || m_resultListView.TotalCount == 0))
            {
                if (GUILayout.Button(exportCsvContent, GUILayout.Width(80f))) ExportCsv();
                if (GUILayout.Button(exportJsonContent, GUILayout.Width(85f))) ExportJson();
                if (GUILayout.Button(exportTextContent, GUILayout.Width(80f))) ShowTextExportMenu();
            }
            EditorGUILayout.EndHorizontal();
        }

        private void StartAudit()
        {
            if (!ValidateInput(out string error))
            {
                m_error = error;
                return;
            }

            SavePagePreferences();
            AuditRequest request = CaptureRequest();
            if (request != null)
            {
                try
                {
                    AuditRunStatus accepted = AuditPluginRuntime.Start(request);
                    m_runtimeScanId = accepted.scanId;
                    m_cancelRequested = false;
                    CurrentResult = AuditPluginRuntime.NativeResult(m_runtimeScanId);
                    CurrentResult.TargetName = TargetName;
                    CurrentResult.TargetId = TargetId;
                    CurrentResult.ScopeDescription = ScopeDescription;
                    CurrentResult.ResultViewDefinition = m_resultViewDefinition?.Clone();
                    m_resultListView.SetResult(CurrentResult);
                    m_error = null;
                    EditorApplication.update -= TickScan;
                    EditorApplication.update += TickScan;
                }
                catch (Exception exception)
                {
                    m_error = exception.Message;
                    PackageDiagnostics.Log("AssetProbe", LogType.Error, "[AssetProbe] 无法开始审计：", exception);
                }
                return;
            }
            if (!AuditPluginRuntime.Observe().enabled)
            {
                m_error = "AssetProbe 插件未启用。";
                return;
            }

            CancelInternal();
            m_error = null;
            m_cancelRequested = false;
            Progress = 0f;
            ProgressText = "准备检查...";
            ResetPageState();
            CurrentResult = CreateEmptyResult();
            m_resultListView.SetResult(CurrentResult);
            m_resultViewDirty = false;
            m_newItemsSinceResultRefresh = 0;
            double now = EditorApplication.timeSinceStartup;
            m_lastHeartbeatYieldTime = now;
            m_lastStatusRefreshTime = now;
            m_lastResultRefreshTime = now;

            try
            {
                m_scanEnumerator = Scan().GetEnumerator();
                m_stopwatch.Restart();
                EditorApplication.update += TickScan;
                RepaintRequested?.Invoke();
            }
            catch (Exception exception)
            {
                FinishWithError(exception);
            }
        }

        private void TickScan()
        {
            if (m_runtimeScanId != null)
            {
                if (m_cancelRequested) AuditPluginRuntime.Cancel(m_runtimeScanId);
                var status = AuditPluginRuntime.Status(m_runtimeScanId);
                Progress = status.progress;
                ProgressText = status.progressText;
                CurrentResult.ElapsedSeconds = status.elapsedSeconds;
                m_resultViewDirty = true;
                RefreshUiIfDue(status.terminal);
                if (status.terminal)
                {
                    m_error = status.reason;
                    ProgressText = status.status;
                    m_runtimeScanId = null;
                    m_cancelRequested = false;
                    EditorApplication.update -= TickScan;
                }
                return;
            }
            if (m_cancelRequested)
            {
                ProgressText = "已取消";
                CompleteAudit(false);
                return;
            }

            try
            {
                Stopwatch batchWatch = Stopwatch.StartNew();
                int batchCount = 0;
                while (batchCount < MaxBatchSteps && batchWatch.ElapsedMilliseconds < MaxBatchMilliseconds)
                {
                    if (m_cancelRequested)
                    {
                        ProgressText = "正在取消...";
                        CompleteAudit(false);
                        return;
                    }

                    if (m_scanEnumerator == null || !m_scanEnumerator.MoveNext())
                    {
                        CompleteAudit(true);
                        return;
                    }

                    AuditResultItem item = m_scanEnumerator.Current;
                    if (item != null)
                    {
                        AddScanItem(item);
                    }
                    else
                    {
                        // null 是扫描页主动发出的心跳，让出本帧，避免长时间占用主线程。
                        break;
                    }

                    batchCount++;
                }

                RefreshUiIfDue(false);
            }
            catch (Exception exception)
            {
                FinishWithError(exception);
            }
        }

        private void RefreshUiIfDue(bool force)
        {
            double now = EditorApplication.timeSinceStartup;
            if (m_stopwatch.IsRunning)
            {
                CurrentResult.ElapsedSeconds = m_stopwatch.Elapsed.TotalSeconds;
            }

            bool refreshResults = force ||
                                  (m_resultViewDirty &&
                                   (m_newItemsSinceResultRefresh >= ResultRefreshBatchSize ||
                                    now - m_lastResultRefreshTime >= ResultRefreshIntervalSeconds));
            if (refreshResults)
            {
                RefreshResultView();
            }

            if (force || now - m_lastStatusRefreshTime >= StatusRefreshIntervalSeconds)
            {
                m_lastStatusRefreshTime = now;
                RepaintRequested?.Invoke();
            }
        }

        private void CompleteAudit(bool recordSession)
        {
            EditorApplication.update -= TickScan;
            m_scanEnumerator?.Dispose();
            m_scanEnumerator = null;
            m_stopwatch.Stop();
            CurrentResult.ElapsedSeconds = m_stopwatch.Elapsed.TotalSeconds;
            CurrentResult.RefreshStatistics();
            m_resultListView.SetResult(CurrentResult);
            m_resultViewDirty = false;
            m_newItemsSinceResultRefresh = 0;
            Progress = 1f;
            ProgressText = recordSession ? "检查完成" : "检查已取消";

            if (recordSession)
            {
                AuditSessionStore.Add(CurrentResult);
                AuditResultRepository.Set(CurrentResult);
            }

            RefreshUiIfDue(true);
        }

        private void FinishWithError(Exception exception)
        {
            m_error = exception.Message;
            if (exception is DependencyGuidIndexInvalidatedException)
            {
                ClearResult();
                PackageDiagnostics.Log("AssetProbe", LogType.Warning, $"[AssetProbe] {AuditNames.GetTitle(Mode)}已停止：{exception.Message}");
            }
            else
            {
                PackageDiagnostics.Log("AssetProbe", LogType.Error, $"[AssetProbe] {AuditNames.GetTitle(Mode)}失败：", exception);
            }
            CompleteAudit(false);
        }

        private AuditResultSet CreateEmptyResult()
        {
            return new AuditResultSet
            {
                Title = AuditNames.GetTitle(Mode),
                PageId = PageId,
                Mode = Mode,
                TargetName = TargetName,
                TargetId = TargetId,
                ScopeDescription = ScopeDescription,
                ConfigTemplateName = AuditConfigStore.ActiveTemplateName,
                ViewModeSpecified = !m_restoreViewPreferences,
                ViewMode = AuditResultViewMode.Detail,
                ResultViewDefinition = m_resultViewDefinition?.Clone()
            };
        }

        private void AddScanItem(AuditResultItem item)
        {
            if (AuditConfigStore.ShouldIncludeResult(Mode, item, out string ruleName))
            {
                CurrentResult.Items.Add(item);
                MarkResultDirty();
                return;
            }

            CurrentResult.IgnoredCount++;
            if (!AuditConfigStore.ShowIgnoredResults) return;

            AuditResultItem ignoredItem = item.Clone();
            ignoredItem.IsIgnored = true;
            ignoredItem.MatchedRule = ruleName;
            ignoredItem.Detail = string.IsNullOrEmpty(ignoredItem.Detail)
                ? $"已被规则过滤：{ruleName}"
                : $"{ignoredItem.Detail}；已被规则过滤：{ruleName}";
            CurrentResult.Items.Add(ignoredItem);
            MarkResultDirty();
        }

        private void MarkResultDirty()
        {
            m_resultViewDirty = true;
            m_newItemsSinceResultRefresh++;
        }

        private void ClearResult()
        {
            ResetPageState();
            CurrentResult = CreateEmptyResult();
            m_resultListView.SetResult(CurrentResult);
            RepaintRequested?.Invoke();
        }

        protected void ResetNavigationResult()
        {
            if (IsRunning) throw new InvalidOperationException("不能替换正在检查的页面目标。");
            // Replace this page's view only; a completed runtime result remains immutable.
            m_error = null;
            ClearResult();
        }

        private void ExportCsv()
        {
            AuditResultSet exportResult = m_resultListView.CreateFilteredResultSet();
            if (exportResult == null || exportResult.Items.Count == 0) return;
            string path = EditorUtility.SaveFilePanel("导出审计结果", ProjectRoot(), AuditNames.GetTitle(Mode), "csv");
            if (!string.IsNullOrEmpty(path)) AuditUtility.ExportCsv(exportResult, path);
        }

        private void ExportJson()
        {
            AuditResultSet exportResult = m_resultListView.CreateFilteredResultSet();
            if (exportResult == null || exportResult.Items.Count == 0) return;
            string path = EditorUtility.SaveFilePanel("导出审计结果", ProjectRoot(), AuditNames.GetTitle(Mode), "json");
            if (!string.IsNullOrEmpty(path)) AuditUtility.ExportJson(exportResult, path);
        }

        private void ShowTextExportMenu()
        {
            var menu = new GenericMenu();
            menu.AddItem(new GUIContent("简要"), false, () => ExportText(AuditTextExportMode.Brief));
            menu.AddItem(new GUIContent("详细"), false, () => ExportText(AuditTextExportMode.Detailed));
            menu.ShowAsContext();
        }

        private void ExportText(AuditTextExportMode exportMode)
        {
            AuditResultSet exportResult = m_resultListView.CreateFilteredResultSet();
            if (exportResult == null || exportResult.Items.Count == 0) return;

            string suffix = exportMode == AuditTextExportMode.Brief ? "_Brief" : "_Detailed";
            string path = EditorUtility.SaveFilePanel("导出审计结果", ProjectRoot(),
                AuditNames.GetTitle(Mode) + suffix, "txt");
            if (!string.IsNullOrEmpty(path)) AuditUtility.ExportText(exportResult, path, exportMode);
        }

        private static string ProjectRoot()
        {
            return Directory.GetParent(Application.dataPath)?.FullName ?? Application.dataPath;
        }

        private void CancelInternal()
        {
            if (m_runtimeScanId != null)
            {
                AuditPluginRuntime.Cancel(m_runtimeScanId);
                m_runtimeScanId = null;
            }
            EditorApplication.update -= TickScan;
            m_scanEnumerator?.Dispose();
            m_scanEnumerator = null;
            m_stopwatch.Stop();
        }

        public void Dispose()
        {
            CancelInternal();
        }
    }
}
