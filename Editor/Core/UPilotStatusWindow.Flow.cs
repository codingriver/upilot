using System;
using CodingRiver.UPilot.Flow;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    public partial class UPilotStatusWindow
    {
        private UPilotFlowProviderSettingsPanel _flowProviderSettings;
        // The internal test package supplies this UI; ordinary installations have no smoke runner.
        internal static Action DrawFlowYamlExpansionSmoke;

        public static void OpenFlowSettings()
        {
            Open();
            if (!HasOpenInstances<UPilotStatusWindow>()) return;
            var window = GetWindow<UPilotStatusWindow>();
            window.SelectSettingsTab(FlowTab);
            window._mainScroll = Vector2.zero;
            window.Repaint();
        }

        private void DrawFlowSettings()
        {
            using (new EditorGUILayout.VerticalScope(_styleBox))
            {
                EditorGUILayout.LabelField("执行与调试", EditorStyles.boldLabel);
                EditorGUILayout.LabelField("以下选项修改后立即保存，仅影响当前项目。", EditorStyles.wordWrappedMiniLabel);
                FlowEditorModules.Current.DrawProjectSettings();
            }

            EditorGUILayout.Space(6);
            using (new EditorGUILayout.VerticalScope(_styleBox))
            {
                EditorGUILayout.LabelField("可选测试扩展", EditorStyles.boldLabel);
                if (_flowProviderSettings == null)
                {
                    _flowProviderSettings = new UPilotFlowProviderSettingsPanel(() => { if (this != null) Repaint(); });
                    _ = _flowProviderSettings.LoadAsync();
                }
                _flowProviderSettings.DrawGui();
            }

            EditorGUILayout.Space(6);
            using (new EditorGUILayout.VerticalScope(_styleBox))
            {
                EditorGUILayout.LabelField("开发验证", EditorStyles.boldLabel);
                EditorGUILayout.LabelField("运行仓库内置的 YAML 冒烟计划，验证导入、绑定、断言和资源清理。", EditorStyles.wordWrappedMiniLabel);
                if (DrawFlowYamlExpansionSmoke != null) DrawFlowYamlExpansionSmoke();
                else
                {
                    using (new EditorGUI.DisabledScope(true))
                        GUILayout.Button("Run YAML Expansion Smoke");
                    EditorGUILayout.HelpBox("仅在安装 UPilot 内部测试包的仓库验收项目中可用。", MessageType.Info);
                }
            }
        }
    }
}
