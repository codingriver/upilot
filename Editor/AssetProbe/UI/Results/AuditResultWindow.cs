using System;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    public sealed class AuditResultWindow : EditorWindow
    {
        [SerializeField] private AuditResultSet m_resultSet;
        [NonSerialized] private AuditResultListView m_listView;

        public static AuditResultWindow OpenSnapshot(AuditResultSet source)
        {
            if (source == null) return null;

            AuditResultWindow window = CreateInstance<AuditResultWindow>();
            window.m_resultSet = source.Clone();
            // CreateInstance 会先触发 OnEnable，此时结果尚未赋值，列表可能已绑定到空数据。
            // 设置快照后必须重新绑定，确保首次打开独立窗口即可显示结果。
            window.EnsureListView();
            window.m_listView.SetResult(window.m_resultSet);
            window.titleContent = new GUIContent(string.IsNullOrEmpty(source.Title) ? "审计结果" : source.Title);
            window.minSize = new Vector2(760f, 420f);
            window.Show();
            return window;
        }

        private void OnEnable()
        {
            EnsureListView();
        }

        private void OnGUI()
        {
            EnsureListView();
            if (m_resultSet == null)
            {
                EditorGUILayout.HelpBox("结果快照不存在或已失效。", MessageType.Info);
                return;
            }

            DrawHeader();
            bool hasScanReport = AuditScanReportView.Draw(m_resultSet);
            DrawExportToolbar();
            m_listView.DrawLayout(position.height - (hasScanReport ? 175f : 105f), false, null);
        }

        private void EnsureListView()
        {
            if (m_listView != null) return;
            m_listView = new AuditResultListView();
            m_listView.SetResult(m_resultSet);
        }

        private void DrawHeader()
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField(m_resultSet.Title ?? "审计结果", EditorStyles.boldLabel);
            EditorGUILayout.LabelField($"目标：{m_resultSet.TargetName ?? "无"}");
            EditorGUILayout.LabelField($"范围：{m_resultSet.ScopeDescription ?? "无"}    结果：{m_resultSet.Items.Count}    耗时：{m_resultSet.ElapsedSeconds:F2}s");
            EditorGUILayout.EndVertical();
        }

        private void DrawExportToolbar()
        {
            EditorGUILayout.BeginHorizontal();
            GUILayout.FlexibleSpace();
            var exportCsvContent = new GUIContent(
                "导出 CSV", "导出当前搜索、筛选和排序后的全部结果，不受分页影响。");
            var exportJsonContent = new GUIContent(
                "导出 JSON", "导出当前搜索、筛选和排序后的全部结果，不受分页影响。");
            var exportTextContent = new GUIContent(
                "导出 TXT", "选择简要或详细文本结构，导出当前搜索、筛选和排序后的全部结果。");
            using (new EditorGUI.DisabledScope(m_listView.TotalCount == 0))
            {
                if (GUILayout.Button(exportCsvContent, GUILayout.Width(90f)))
                {
                    AuditResultSet exportResult = m_listView.CreateFilteredResultSet();
                    if (exportResult != null && exportResult.Items.Count > 0)
                    {
                        string path = EditorUtility.SaveFilePanel("导出审计结果", ProjectRoot(), SafeFileName(m_resultSet.Title), "csv");
                        if (!string.IsNullOrEmpty(path)) AuditUtility.ExportCsv(exportResult, path);
                    }
                }

                if (GUILayout.Button(exportJsonContent, GUILayout.Width(90f)))
                {
                    AuditResultSet exportResult = m_listView.CreateFilteredResultSet();
                    if (exportResult != null && exportResult.Items.Count > 0)
                    {
                        string path = EditorUtility.SaveFilePanel("导出审计结果", ProjectRoot(), SafeFileName(m_resultSet.Title), "json");
                        if (!string.IsNullOrEmpty(path)) AuditUtility.ExportJson(exportResult, path);
                    }
                }

                if (GUILayout.Button(exportTextContent, GUILayout.Width(90f)))
                {
                    ShowTextExportMenu();
                }
            }
            EditorGUILayout.EndHorizontal();
        }

        private void ShowTextExportMenu()
        {
            var menu = new GenericMenu();
            menu.AddItem(new GUIContent("简要"), false,
                () => ExportText(AuditTextExportMode.Brief));
            menu.AddItem(new GUIContent("详细"), false,
                () => ExportText(AuditTextExportMode.Detailed));
            menu.ShowAsContext();
        }

        private void ExportText(AuditTextExportMode exportMode)
        {
            AuditResultSet exportResult = m_listView.CreateFilteredResultSet();
            if (exportResult == null || exportResult.Items.Count == 0) return;

            string suffix = exportMode == AuditTextExportMode.Brief ? "_Brief" : "_Detailed";
            string path = EditorUtility.SaveFilePanel("导出审计结果", ProjectRoot(),
                SafeFileName(m_resultSet.Title) + suffix, "txt");
            if (!string.IsNullOrEmpty(path)) AuditUtility.ExportText(exportResult, path, exportMode);
        }

        private static string ProjectRoot()
        {
            return Directory.GetParent(Application.dataPath)?.FullName ?? Application.dataPath;
        }

        private static string SafeFileName(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return "AuditResult";
            foreach (char invalid in Path.GetInvalidFileNameChars()) value = value.Replace(invalid, '_');
            return value;
        }
    }
}
