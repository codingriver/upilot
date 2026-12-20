using System;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowManagementWindow
    {
        private bool _directoryPicking;
        private string _directoryNotice;

        private void DrawScanDirectory(string root, bool busy)
        {
            const string hint = "选择文件用例的扫描目录。支持 Assets 或已注册 UPM 包（Packages/<包名>）内的目录；"
                + "选择包内目录时按 Unity 已注册包解析为 Packages/<包名>/…，其他位置不支持。"
                + "仅限制 JSON/YAML；C# 按已加载程序集发现。";
            var label = new GUIContent("目录：" + (root?.TrimEnd('/').Split('/')[^1] ?? "—"), root + "\n" + hint);
            Rect rect;
            using (new EditorGUI.DisabledScope(busy || _directoryPicking))
                if (DrawCatalogDropdown(label, out rect, GUILayout.MinWidth(85), GUILayout.ExpandWidth(true))) ShowScanDirectories(root);
            ObserveAt("扫描目录", root, rect);
            ObserveAt("扫描目录标题", label.text, rect);
        }

        private void ShowScanDirectories(string root) => CreateScanDirectoryMenu(root).ShowAsContext();

        internal GenericMenu CreateScanDirectoryMenu(string root)
        {
            var menu = new GenericMenu();
            menu.AddDisabledItem(new GUIContent("Assets 外仅支持已注册 UPM 包（Packages/<包名>）内的目录"));
            menu.AddSeparator("");
            menu.AddItem(new GUIContent("选择目录…"), false, () => _ = PickScanDirectoryAsync(root, openDialog: true));
            string selected = Selection.activeObject != null ? AssetDatabase.GetAssetPath(Selection.activeObject) : "";
            if (!string.IsNullOrEmpty(selected) && AssetDatabase.IsValidFolder(selected))
                menu.AddItem(new GUIContent("使用 Project 中选中的文件夹"), false, () => _ = PickScanDirectoryAsync(root, selected));
            else menu.AddDisabledItem(new GUIContent("使用 Project 中选中的文件夹"));
            menu.AddItem(new GUIContent("恢复为默认（Assets）"), false, () => _ = PickScanDirectoryAsync(root, "Assets"));
            return menu;
        }

        private async Task PickScanDirectoryAsync(string original, string requested = null, bool openDialog = false)
        {
            if (this == null || CatalogBusy || _sourceRestoreCts != null || _directoryPicking || ReadCatalogRoot() != original) return;
            _directoryPicking = true;
            try
            {
                var paths = FlowSourcePaths.Capture();
                if (openDialog)
                {
                    string initial = await Task.Run(() => {
                        try { return paths.Resolve(paths.SelectDirectory(original)); }
                        catch (Exception error) when (error is ArgumentException || error is System.IO.IOException)
                        {
                            CodingRiver.UPilot.Logger.LogException(error);
                            return paths.Resolve("Assets");
                        }
                    });
                    if (this == null || ReadCatalogRoot() != original) return;
                    requested = EditorUtility.OpenFolderPanel("选择 Flow 用例目录", initial, "");
                    if (string.IsNullOrEmpty(requested)) return;
                }
                _directoryNotice = null;
                string logical = await Task.Run(() => paths.SelectDirectory(requested));
                if (this == null || CatalogBusy || ReadCatalogRoot() != original || logical == original) return;
                var settings = UPilotFlowProjectSettings.instance;
                settings.CaseRootDirectory = logical;
                try { settings.SaveSettings(); }
                catch { settings.CaseRootDirectory = original; throw; }
                _sourceCatalogNotice = "根目录已改为 " + logical + "，请重新扫描。";
            }
            catch (Exception error)
            {
                CodingRiver.UPilot.Logger.LogException(error);
                if (this != null) _directoryNotice = "无法更改扫描目录：" + error.Message;
            }
            finally
            {
                _directoryPicking = false;
                if (this != null) Repaint();
            }
        }
    }
}
