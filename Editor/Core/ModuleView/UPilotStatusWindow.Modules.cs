// SPDX-License-Identifier: MIT
using System;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    public partial class UPilotStatusWindow
    {
        private static readonly string[] ModuleFilters = { "全部", "已启用", "未启用", "条件受限", "未知" };
        private UPilotModuleViewService _moduleView;
        private UPilotModuleTreeView _moduleTree;
        private ModuleViewSnapshot _modulePresentation;
        private ModuleViewRow _moduleDetail;
        private string _moduleQuery = "";
        private ModuleViewFilter _moduleFilter;
        private Vector2 _moduleDetailScroll;

        private void UpdateModuleView()
        {
            bool active = _activeTab == ModuleTab;
            if (_moduleView == null && active) _moduleView = new UPilotModuleViewService();
            if (_moduleView != null) _moduleView.Tick(UPilotBridge.Instance, active, EditorApplication.timeSinceStartup);
        }

        private void CloseModuleView()
        {
            _moduleView?.Dispose();
            _moduleView = null;
            _moduleTree = null;
            _modulePresentation = null;
            _moduleDetail = null;
        }

        private void DrawModuleView()
        {
            _moduleTree ??= new UPilotModuleTreeView();
            if (Event.current.type == EventType.Layout)
            {
                _modulePresentation = _moduleView?.Snapshot;
                _moduleTree.Synchronize(_modulePresentation, _moduleQuery, _moduleFilter);
                var selection = _moduleTree.Selected;
                if (selection?.Key != _moduleDetail?.Key) _moduleDetailScroll = Vector2.zero;
                _moduleDetail = selection;
            }
            var snapshot = _modulePresentation;
            using (new EditorGUILayout.HorizontalScope())
            {
                _moduleQuery = EditorGUILayout.TextField(_moduleQuery, EditorStyles.toolbarSearchField);
                _moduleFilter = (ModuleViewFilter)EditorGUILayout.Popup((int)_moduleFilter, ModuleFilters, GUILayout.Width(82));
                if (GUILayout.Button("刷新", GUILayout.Width(52))) _moduleView?.RequestRefresh();
            }
            var counts = snapshot?.ToolCount is int count ? $"{snapshot.Modules.Count} 个模块 · {count} 个工具" : "MCP 工具清单未获取";
            if (snapshot?.ObservedAt > 0)
                counts += " · " + DateTimeOffset.FromUnixTimeMilliseconds(snapshot.ObservedAt).ToLocalTime().ToString("HH:mm:ss");
            EditorGUILayout.LabelField(counts, EditorStyles.miniLabel);
            if (!string.IsNullOrEmpty(snapshot?.Notice))
                EditorGUILayout.HelpBox(snapshot.Notice, MessageType.Info);

            var treeRect = GUILayoutUtility.GetRect(0, 200, GUILayout.ExpandWidth(true), GUILayout.ExpandHeight(true));
            _moduleTree.OnGUI(treeRect);

            EditorGUILayout.LabelField(_moduleDetail?.Title ?? "选择模块或工具查看详情", EditorStyles.boldLabel);
            _moduleDetailScroll = EditorGUILayout.BeginScrollView(_moduleDetailScroll, GUILayout.Height(78));
            EditorGUILayout.LabelField(_moduleDetail?.Description ?? "", EditorStyles.wordWrappedLabel);
            EditorGUILayout.EndScrollView();
        }
    }
}
