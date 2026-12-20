// SPDX-License-Identifier: MIT
using PackageDiagnostics = CodingRiver.UPilot.PackageDiagnostics;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    /// <summary>A view over the shared operation service; closing it never cancels the operation.</summary>
    internal sealed class SpriteReplacePage : IDisposable
    {
        private readonly Action m_repaint;
        private readonly Dictionary<string, bool> m_selection = new Dictionary<string, bool>(StringComparer.Ordinal);
        private Sprite m_source, m_target;
        private string m_paths = "";
        private bool m_recursive = true, m_spriteRenderer = true, m_image = true;
        private string m_pollId, m_error;
        private AssetOperationStatus m_status;
        private SpriteReplaceResultPage m_page;
        private bool m_selectionChanged;
        private int m_offset;
        private Vector2 m_scroll;
        private const int PageSize = 100;

        internal SpriteReplacePage(Action repaint)
        {
            m_repaint = repaint;
            EditorApplication.update += Poll;
            var current = SpriteReplaceService.Observe();
            if (!string.IsNullOrEmpty(current.operationTaskId)) m_pollId = current.operationTaskId;
        }

        internal void Prefill(Sprite source, string[] paths)
        {
            if (SpriteReplaceService.Observe().hasActiveWork) return;
            if (source != null) m_source = source;
            if (paths != null) m_paths = string.Join("\n", paths);
            InvalidateDraft();
        }

        internal void Draw()
        {
            GUILayout.Label("Sprite 批量引用替换", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox("只替换所选 Prefab 范围内的 Sprite 引用，保持布局、颜色和材质。失败会停止后续操作并记录错误，已保存的修改不会自动撤销。", MessageType.Info);
            bool active = SpriteReplaceService.Observe().hasActiveWork;
            using (new EditorGUI.DisabledScope(active))
            {
                EditorGUI.BeginChangeCheck();
                m_source = (Sprite)EditorGUILayout.ObjectField("旧 Sprite", m_source, typeof(Sprite), false);
                DrawIdentity(m_source);
                m_target = (Sprite)EditorGUILayout.ObjectField("新 Sprite", m_target, typeof(Sprite), false);
                DrawIdentity(m_target);
                EditorGUILayout.LabelField("Prefab 文件或目录（每行一个 Assets 路径）");
                m_paths = EditorGUILayout.TextArea(m_paths, GUILayout.MinHeight(45f), GUILayout.MaxHeight(90f));
                using (new EditorGUILayout.HorizontalScope())
                {
                    if (GUILayout.Button("使用 Project 选区", GUILayout.Width(140f)))
                    {
                        m_paths = string.Join("\n", AssetProbeWindow.SelectedSpriteScopes());
                        InvalidateDraft();
                    }
                    m_recursive = EditorGUILayout.ToggleLeft("递归目录", m_recursive, GUILayout.Width(95f));
                    m_spriteRenderer = EditorGUILayout.ToggleLeft("SpriteRenderer", m_spriteRenderer, GUILayout.Width(125f));
                    using (new EditorGUI.DisabledScope(!SpriteReplaceService.Catalog().uguiAvailable))
                        m_image = EditorGUILayout.ToggleLeft("UGUI Image", m_image, GUILayout.Width(110f));
                }
                if (EditorGUI.EndChangeCheck()) InvalidateDraft();
                EditorGUILayout.LabelField("包含非激活对象；Scene、动画和其他字段不在本次写入范围。", EditorStyles.miniLabel);
                using (new EditorGUILayout.HorizontalScope())
                {
                    if (GUILayout.Button("从当前资源开始预览", GUILayout.Height(27f))) Preview(null);
                    using (new EditorGUI.DisabledScope(!m_selectionChanged || m_page == null))
                        if (GUILayout.Button("按勾选重新预览", GUILayout.Height(27f))) PreviewSelected();
                    bool applicable = m_status != null && m_status.terminal && m_status.kind == "sprite_replace_preview" &&
                        m_status.status == "completed" && m_status.coverage == "complete_within_declared_scope" &&
                        m_status.blockedCount == 0 && m_status.selectedCount > 0 &&
                        !string.IsNullOrEmpty(m_status.token) && !m_selectionChanged;
                    using (new EditorGUI.DisabledScope(!applicable))
                        if (GUILayout.Button("执行此计划", GUILayout.Height(27f))) Apply();
                }
            }
            DrawCurrentResult();
            DrawRows();
        }

        internal void DrawCurrentResult()
        {
            if (!string.IsNullOrEmpty(m_error)) EditorGUILayout.HelpBox(m_error, MessageType.Error);
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("打开 Console", GUILayout.Width(110f))) EditorApplication.ExecuteMenuItem("Window/General/Console");
                using (new EditorGUI.DisabledScope(AssetOperationNavigation.RevealLogFile == null))
                    if (GUILayout.Button("日志位置", GUILayout.Width(90f))) Run(AssetOperationNavigation.OpenLogLocation, false);
            }
            if (m_status == null) return;
            EditorGUILayout.LabelField($"状态：{m_status.status}  覆盖：{m_status.coverage}  检查：{m_status.inspectedCount}/{m_status.candidateCount}");
            EditorGUILayout.LabelField($"直接引用 {m_status.directCount} · 继承影响 {m_status.inheritedCount} · 阻塞 {m_status.blockedCount} · 已保存 {m_status.savedCount} 文件 · 已验证 {m_status.verifiedCount} 文件");
            EditorGUILayout.LabelField("影响覆盖：所选范围；范围外的继承影响尚未确认。", EditorStyles.miniLabel);
            if (!string.IsNullOrEmpty(m_status.currentPath))
                EditorGUILayout.SelectableLabel(m_status.currentPath, EditorStyles.miniLabel, GUILayout.Height(18f));
            if (!string.IsNullOrEmpty(m_status.error))
                EditorGUILayout.HelpBox(m_status.error, MessageType.Error);
            if (m_status.fileMayHaveChanged)
                EditorGUILayout.HelpBox("失败文件可能已修改，请自行检查。已保存文件保持现状；处理后请重新开始预览。", MessageType.Warning);
            if (m_selectionChanged)
                EditorGUILayout.HelpBox("选择已改变，请按勾选重新预览后再执行。继承影响仅供查看，取消直接项不会阻断已选源文件的传播。", MessageType.Info);
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.SelectableLabel("任务：" + m_status.operationTaskId, EditorStyles.miniLabel, GUILayout.Height(18f));
                using (new EditorGUI.DisabledScope(m_status.terminal && !m_status.cleanupPending))
                    if (GUILayout.Button("停止后续操作", GUILayout.Width(110f)))
                        Run(() => { m_status = SpriteReplaceService.Cancel(m_status.operationTaskId); m_pollId = m_status.operationTaskId; });
            }
            EditorGUILayout.LabelField("错误同时写入 UPilot 日志；本页面不提供恢复、重试或继续剩余项。", EditorStyles.miniLabel);
        }

        private void DrawRows()
        {
            if (m_page == null) return;
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.LabelField($"引用明细：{m_page.total} 项，当前 {m_offset + 1}–{Math.Min(m_offset + PageSize, m_page.total)}");
                using (new EditorGUI.DisabledScope(m_offset == 0))
                    if (GUILayout.Button("上一页", GUILayout.Width(65f))) LoadPage(Math.Max(0, m_offset - PageSize));
                using (new EditorGUI.DisabledScope(!m_page.hasMore))
                    if (GUILayout.Button("下一页", GUILayout.Width(65f))) LoadPage(m_offset + PageSize);
            }
            m_scroll = EditorGUILayout.BeginScrollView(m_scroll);
            foreach (var item in m_page.items)
            {
                using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
                {
                    using (new EditorGUILayout.HorizontalScope())
                    {
                        bool canSelect = m_status != null && m_status.kind == "sprite_replace_preview" && m_status.terminal &&
                            !SpriteReplaceService.Observe().hasActiveWork && item.kind != "inherited";
                        using (new EditorGUI.DisabledScope(!canSelect))
                        {
                            bool selected = IsSelected(item);
                            bool value = EditorGUILayout.Toggle(selected, GUILayout.Width(20f));
                            if (canSelect && value != selected)
                            {
                                m_selection[item.itemId] = value;
                                m_selectionChanged = true;
                            }
                        }
                        GUILayout.Label(item.kind == "inherited" ? "继承影响（只读）" : item.kind == "blocked" ? "阻塞" : "直接写入", GUILayout.Width(135f));
                        GUILayout.Label(item.assetPath, EditorStyles.boldLabel);
                        if (GUILayout.Button("定位", GUILayout.Width(45f)))
                        {
                            var asset = AssetDatabase.LoadMainAssetAtPath(item.assetPath);
                            if (asset != null) EditorGUIUtility.PingObject(asset);
                        }
                    }
                    EditorGUILayout.LabelField(item.objectPath + " · " + item.componentType + " · " + item.propertyPath, EditorStyles.wordWrappedLabel);
                    if (!string.IsNullOrEmpty(item.sourceAssetPath))
                        EditorGUILayout.LabelField("来源：" + item.sourceAssetPath + (item.existingOverride ? " · 已有 Override" : ""), EditorStyles.miniLabel);
                    if (!string.IsNullOrEmpty(item.reason)) EditorGUILayout.LabelField(item.reason, EditorStyles.wordWrappedLabel);
                    if (!string.IsNullOrEmpty(item.status)) EditorGUILayout.LabelField("结果：" + item.status, EditorStyles.miniLabel);
                }
            }
            EditorGUILayout.EndScrollView();
        }

        private void PreviewSelected()
        {
            Run(() =>
            {
                var ids = new List<string>();
                for (int offset = 0; ; offset += 500)
                {
                    var page = SpriteReplaceService.Results(m_status.operationTaskId, offset, 500);
                    if (page.items.Any(x => x.kind == "blocked" && IsSelected(x)))
                        throw new InvalidOperationException("仍有阻塞项被选中。请调整范围，或明确取消这些阻塞项后重新预览。");
                    ids.AddRange(page.items.Where(x => x.kind == "direct" && IsSelected(x)).Select(x => x.itemId));
                    if (!page.hasMore) break;
                }
                Preview(ids.ToArray());
            });
        }

        private void Preview(string[] selected)
        {
            Run(() =>
            {
                var request = new SpriteReplaceRequest
                {
                    requestId = Guid.NewGuid().ToString("N"), source = Reference(m_source), target = Reference(m_target),
                    paths = m_paths.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                        .Select(x => x.Trim()).Where(x => x.Length > 0).ToArray(),
                    recursive = m_recursive, includeInactive = true, includeSpriteRenderer = m_spriteRenderer,
                    includeImage = m_image && SpriteReplaceService.Catalog().uguiAvailable, selectedItemIds = selected
                };
                m_selection.Clear(); m_selectionChanged = false; m_page = null; m_offset = 0;
                m_status = SpriteReplaceService.Preview(request);
                m_pollId = m_status.operationTaskId;
            });
        }

        private void Apply()
        {
            Run(() =>
            {
                var request = new SpriteReplaceApplyRequest { requestId = Guid.NewGuid().ToString("N"),
                    planId = m_status.planId, token = m_status.token };
                m_page = null;
                m_status = SpriteReplaceService.Apply(request);
                m_pollId = m_status.operationTaskId;
            });
        }

        private void Poll()
        {
            if (string.IsNullOrEmpty(m_pollId)) return;
            Run(() =>
            {
                m_status = SpriteReplaceService.Status(m_pollId);
                if (m_status.terminal && !m_status.cleanupPending)
                {
                    m_pollId = null;
                    LoadPage(0);
                }
                m_repaint?.Invoke();
            });
        }

        private void LoadPage(int offset)
        {
            Run(() =>
            {
                m_page = SpriteReplaceService.Results(m_status.operationTaskId, offset, PageSize);
                m_offset = offset;
                m_scroll = Vector2.zero;
            });
        }

        private void Run(Action action, bool stopPollingOnFailure = true)
        {
            try { m_error = null; action(); }
            catch (Exception error)
            {
                if (stopPollingOnFailure) m_pollId = null;
                m_error = error.Message;
                try
                {
                    if (SpriteReplaceService.FailureLogger != null)
                        SpriteReplaceService.FailureLogger("[AssetProbe] Sprite 页面操作失败", error);
                    else PackageDiagnostics.LogException("AssetProbe", error);
                }
                catch (Exception loggingFailure) { PackageDiagnostics.LogException("AssetProbe", error); PackageDiagnostics.LogException("AssetProbe", loggingFailure); }
                m_repaint?.Invoke();
            }
        }

        private void InvalidateDraft()
        {
            m_status = null; m_page = null; m_pollId = null; m_error = null;
            m_selection.Clear(); m_selectionChanged = false; m_offset = 0;
        }

        private bool IsSelected(SpriteReplaceResultItem item) =>
            m_selection.TryGetValue(item.itemId, out bool selected) ? selected : item.selected;

        private static SpriteAssetReference Reference(Sprite sprite)
        {
            if (sprite == null || !AssetDatabase.TryGetGUIDAndLocalFileIdentifier(sprite, out string guid, out long localId))
                throw new ArgumentException("请选择 Project 中的持久化 Sprite 资源。");
            return new SpriteAssetReference { guid = guid, localFileId = localId.ToString(CultureInfo.InvariantCulture) };
        }

        private static void DrawIdentity(Sprite sprite)
        {
            if (sprite != null && AssetDatabase.TryGetGUIDAndLocalFileIdentifier(sprite, out string guid, out long localId))
                EditorGUILayout.SelectableLabel(guid + ":" + localId.ToString(CultureInfo.InvariantCulture), EditorStyles.miniLabel, GUILayout.Height(17f));
        }

        public void Dispose() => EditorApplication.update -= Poll;
    }
}
