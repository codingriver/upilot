using System;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowManagementWindow
    {
        internal Func<UPilotFlowRunnerConfig> ReadScanOptions = () => FlowRunnerSettings.Current;
        internal Func<UPilotFlowRunnerConfig, Task> SaveScanOptions = FlowRunnerSettings.SaveAsync;
        private bool _sourceOptionsSaving;
        private string _catalogTypePrefixPreferenceKey;
        private bool _showCatalogTypePrefix;

        internal void LoadCatalogTypePrefixPreference(string preferenceKey)
        {
            _catalogTypePrefixPreferenceKey = preferenceKey;
            _showCatalogTypePrefix = EditorPrefs.GetBool(preferenceKey, true);
        }

        internal GenericMenu CreateSourceTypesMenu()
        {
            var options = ReadScanOptions();
            var menu = new GenericMenu();
            menu.AddItem(new GUIContent("JSON、YAML 用例"), options.scanJsonYaml,
                () => _ = SetScanOptionsAsync(!options.scanJsonYaml, options.scanCSharp));
            menu.AddItem(new GUIContent("C# 用例"), options.scanCSharp,
                () => _ = SetScanOptionsAsync(options.scanJsonYaml, !options.scanCSharp));
            menu.AddSeparator("");
            menu.AddItem(new GUIContent("类型前缀", "在清单标题中显示 [JSON]、[YAML] 或 [C#]。"),
                _showCatalogTypePrefix, ToggleCatalogTypePrefix);
            menu.AddSeparator("");
            menu.AddItem(new GUIContent("刷新", "刷新运行状态；空闲时按当前勾选类型重新读取已知用例。"),
                false, RefreshFromCatalogScanMenu);
            return menu;
        }

        private void ToggleCatalogTypePrefix()
        {
            bool show = !_showCatalogTypePrefix;
            EditorPrefs.SetBool(_catalogTypePrefixPreferenceKey, show);
            _showCatalogTypePrefix = show;
            Repaint();
        }

        private void RefreshFromCatalogScanMenu()
        {
            Refresh(EditorApplication.timeSinceStartup);
            var gui = _sourceCatalogGui;
            if (!gui.Busy && (gui.ScanJsonYaml || gui.ScanCSharp) && !_sourceOptionsSaving && !_directoryPicking)
                _ = RefreshFlowSourcesAsync(gui.ConfiguredRoot);
        }

        private void ShowSourceTypes() => CreateSourceTypesMenu().ShowAsContext();

        internal async Task SetScanOptionsAsync(bool jsonYaml, bool csharp)
        {
            if (_sourceOptionsSaving || _sourceCatalogCts != null) return;
            _sourceOptionsSaving = true;
            try
            {
                await SaveScanOptions(new UPilotFlowRunnerConfig { scanJsonYaml = jsonYaml, scanCSharp = csharp });
                _sourceCatalogNotice = "用例类型已保存，下次扫描或刷新时应用。";
            }
            catch (Exception error)
            {
                FlowExecutionService.ReportFlowPresentationFailure("FlowRunner.Settings", "保存用例类型", error);
                _sourceCatalogNotice = "用例类型保存未确认，请重新选择后保存。";
            }
            finally { _sourceOptionsSaving = false; if (this != null) Repaint(); }
        }
    }
}
