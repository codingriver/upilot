// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace CodingRiver.UPilot
{
    // Editor enhancements have no dependency on the MCP service or its lifecycle.
    [InitializeOnLoad]
    internal static class UPilotEditorPluginManager
    {
        internal const string ConsoleId = "console-copy";
        internal const string HierarchyId = "hierarchy-tools";
        internal const string RendererId = "renderer-sorting";
        private static readonly Dictionary<string, string> Status = new Dictionary<string, string>();
        private static bool _applyScheduled;
        internal static bool RendererSortingActive { get; private set; }

        static UPilotEditorPluginManager()
        {
            if (AssetDatabase.IsAssetImportWorkerProcess()) return;
            UPilotUserPreferences.Changed += OnPreferencesChanged;
            RenderPipelineManager.activeRenderPipelineTypeChanged += ScheduleApply;
            AssemblyReloadEvents.beforeAssemblyReload += Shutdown;
            ScheduleApply();
        }

        internal static string GetStatus(string id)
        {
            if (id == "assetprobe" || id == "memory-explorer" || id == "ugui-layout" || id == "rendering-diagnostics")
                return UPilotEditorExtensions.Observe(id).StatusText;
            if (id == ConsoleId && Status.TryGetValue(id, out var appliedStatus) && appliedStatus == "已启用" &&
                !UPilotConsoleCopyExtension.IsEnabled && !string.IsNullOrEmpty(UPilotConsoleCopyExtension.UnavailableReason))
                return "已保存开启，但当前不可用：" + UPilotConsoleCopyExtension.UnavailableReason;
            return Status.TryGetValue(id, out var status) ? status : "等待应用已保存设置";
        }

        private static void OnPreferencesChanged(UPilotGeneralSettingsFields fields)
        {
            if ((fields & UPilotGeneralSettingsFields.EditorPlugins) != 0) ScheduleApply();
        }

        private static void ScheduleApply()
        {
            if (_applyScheduled) return;
            _applyScheduled = true;
            EditorApplication.delayCall += ApplyPreferences;
        }

        internal static void ApplyPreferences()
        {
            EditorApplication.delayCall -= ApplyPreferences;
            _applyScheduled = false;
            ApplySnapshot(UPilotUserPreferences.Current);
        }

        // Also used by isolated editor integration tests; never persists preferences.
        internal static void ApplySnapshot(UPilotUserPreferences.Snapshot preferences, Func<string, bool> typeExists = null)
        {
            typeExists = typeExists ?? IsTypeLoaded;
            UPilotEditorExtensions.ApplySavedPreferences(preferences);
            ApplyCallbackPlugin(ConsoleId, preferences.ConsoleCopyEnabled,
                "Codingriver.UniTool.Editor.Console.NativeConsoleCopyExtension", typeExists,
                UPilotConsoleCopyExtension.Enable, UPilotConsoleCopyExtension.Disable);
            ApplyCallbackPlugin(HierarchyId, preferences.HierarchyToolsEnabled,
                "Codingriver.UniTool.Editor.Hierarchy.HierarchyContextMenuExtension", typeExists,
                UPilotHierarchyTools.Enable, UPilotHierarchyTools.Disable);
            var wasActive = RendererSortingActive;
            RendererSortingActive = false;
            try
            {
                var conflict = typeExists("Codingriver.UniTool.Editor.Renderer.MeshRendererSortingInspector") ||
                               typeExists("Codingriver.UniTool.Editor.Renderer.SkinnedMeshRendererSortingInspector");
                var otherEditor = conflict ? "UniTool Renderer Inspector" : FindOtherRendererEditor();
                if (!string.IsNullOrEmpty(otherEditor))
                    Status[RendererId] = "检测到 " + otherEditor + "，存在 CustomEditor 冲突；UPilot 排序区域未启用。关闭开关不能注销包装器。";
                else if (!preferences.RendererSortingEnabled)
                    Status[RendererId] = "已关闭（保留原生 Inspector 包装器）";
                else
                {
                    var reason = UPilotRendererSortingInspector.ProbeAvailability();
                    RendererSortingActive = string.IsNullOrEmpty(reason);
                    Status[RendererId] = RendererSortingActive ? "已启用" : "已保存开启，但当前不可用：" + reason;
                }
            }
            catch (Exception ex)
            {
                Status[RendererId] = "已保存设置，但 Renderer 插件应用失败；详见 Console。";
                Logger.LogException(new InvalidOperationException("[UPilot] 应用 Renderer 排序插件失败。", ex));
            }
            if (wasActive != RendererSortingActive)
            {
                try { UPilotRendererSortingInspector.RepaintAll(); }
                catch (Exception ex)
                {
                    Status[RendererId] += "；Inspector 重绘失败，详见 Console。";
                    Logger.LogException(new InvalidOperationException("[UPilot] 刷新 Renderer 排序插件 Inspector 失败。", ex));
                }
            }
        }

        private static void ApplyCallbackPlugin(string id, bool enabled, string externalType,
            Func<string, bool> typeExists, Action enable, Action disable)
        {
            try
            {
                if (!enabled)
                {
                    disable();
                    Status[id] = "已关闭";
                }
                else if (typeExists(externalType))
                {
                    disable();
                    Status[id] = "检测到 UniTool，UPilot 已暂停重复挂接（已保存开启）";
                }
                else
                {
                    enable();
                    Status[id] = "已启用";
                }
            }
            catch (Exception ex)
            {
                try { disable(); }
                catch (Exception cleanup) { Logger.LogException(new InvalidOperationException("[UPilot] 解除插件回调失败：" + id, cleanup)); }
                Status[id] = "已保存设置，但插件加载失败：" + ex.GetType().Name + "；详见 Console。";
                Logger.LogException(new InvalidOperationException("[UPilot] 应用内置编辑器插件失败：" + id, ex));
            }
        }

        private static bool IsTypeLoaded(string fullName)
        {
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
                if (assembly.GetType(fullName, false) != null) return true;
            return false;
        }

        private static string FindOtherRendererEditor()
        {
            foreach (var type in TypeCache.GetTypesDerivedFrom<UnityEditor.Editor>())
            {
                if (typeof(UPilotRendererSortingInspector).IsAssignableFrom(type)) continue;
                var assembly = type.Assembly.GetName().Name;
                if (assembly == "UnityEditor" || assembly.StartsWith("UnityEditor.", StringComparison.Ordinal) ||
                    assembly.StartsWith("Unity.RenderPipelines.", StringComparison.Ordinal)) continue;
                foreach (var attribute in type.GetCustomAttributesData())
                {
                    if (!typeof(CustomEditor).IsAssignableFrom(attribute.AttributeType) || attribute.ConstructorArguments.Count == 0) continue;
                    var target = attribute.ConstructorArguments[0].Value as Type;
                    if (target == typeof(MeshRenderer) || target == typeof(SkinnedMeshRenderer) ||
                        (target == typeof(Renderer) && attribute.ConstructorArguments.Count > 1 && Equals(attribute.ConstructorArguments[1].Value, true)))
                        return type.FullName;
                }
            }
            return "";
        }

        private static void Shutdown()
        {
            UPilotEditorExtensions.ShutdownAll();
            RendererSortingActive = false;
            EditorApplication.delayCall -= ApplyPreferences;
            _applyScheduled = false;
            UPilotUserPreferences.Changed -= OnPreferencesChanged;
            RenderPipelineManager.activeRenderPipelineTypeChanged -= ScheduleApply;
            try { UPilotConsoleCopyExtension.Disable(); }
            catch (Exception ex) { Logger.LogException(new InvalidOperationException("[UPilot] 关闭 Console 复制插件失败。", ex)); }
            try { UPilotHierarchyTools.Disable(); }
            catch (Exception ex) { Logger.LogException(new InvalidOperationException("[UPilot] 关闭 Hierarchy 工具插件失败。", ex)); }
        }
    }
}
