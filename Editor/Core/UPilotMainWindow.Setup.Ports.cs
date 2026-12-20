// SPDX-License-Identifier: MIT
using System;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    public sealed partial class UPilotMainWindow
    {
        private (string host, int ws, int http)? _committedSetupEndpoints;
        private bool HasSavedEndpoints => _committedSetupEndpoints.HasValue ||
            (_setupConfigurationAssessment?.Saved is UPilotSetupConfigurationSelection saved &&
             saved.WsPort > 0 && saved.HttpPort > 0);

        private void DrawSetupPorts()
        {
            using var box = new EditorGUILayout.VerticalScope(EditorStyles.helpBox);
            EditorGUILayout.LabelField("网络端口", EditorStyles.boldLabel);
            _setupManualPorts = GUILayout.Toolbar(_setupManualPorts ? 1 : 0, new[] { "自动分配", "手动指定" }) == 1;
            if (!_setupManualPorts)
            {
                EditorGUILayout.LabelField("保留可用的项目地址，自动分配时避开已登记和已占用的端口。", EditorStyles.wordWrappedMiniLabel);
                return;
            }

            EditorGUI.BeginChangeCheck();
            _setupHost = EditorGUILayout.TextField("Host", _setupHost);
            _setupWsPort = EditorGUILayout.IntField("Bridge WS", _setupWsPort);
            _setupHttpPort = EditorGUILayout.IntField("MCP HTTP", _setupHttpPort);
            if (EditorGUI.EndChangeCheck()) _setupPortMessage = "";
            if (GUILayout.Button("重新检测"))
            {
                try
                {
                    UPilotSetupWorkflow.SelectPorts(_setupHost, _setupWsPort, _setupHttpPort, false, false,
                        UPilotSetupWorkflow.SetupPortAvailable, null, null);
                    _setupPortMessage = "当前端口可用";
                    _setupPortMessageType = MessageType.Info;
                }
                catch (Exception error)
                {
                    _setupPortMessage = error.Message;
                    _setupPortMessageType = MessageType.Error;
                    Logger.ReportFailure("SETUP", "检测指定端口失败：", error);
                }
            }
            if (_setupPortMessage.Length > 0) EditorGUILayout.HelpBox(_setupPortMessage, _setupPortMessageType);
        }

        private async Task<bool> TryRepairPortConflictAsync()
        {
            var manager = UPilotMcpServerManager.Instance;
            var bridge = UPilotBridge.Instance;
            if (manager.LifecycleSnapshot.Operation?.Active == true || manager.LifecycleSnapshot.IsReady ||
                manager.GetStatus().ProcessOwnership == McpProcessOwnership.CurrentUPilot ||
                (UPilotSetupWorkflow.SetupPortAvailable(bridge.WsPort) && UPilotSetupWorkflow.SetupPortAvailable(bridge.HttpPort))) return false;

            // A repair command freezes its endpoints. Select new ones before dispatch, never in flight.
            _mainView = UPilotMainView.Setup;
            UPilotBootstrap.SuppressPendingAutomaticStartForConfiguration();
            InitializeSetupState();
            _editingExistingConfiguration = true;
            var generation = _setupInspectionGeneration;
            await _setupInspection;
            if (this == null || generation != _setupInspectionGeneration || _setupCompletionRunning ||
                _setupConfigurationAssessment == null ||
                _setupConfigurationAssessment.Kind == UPilotSetupConfigurationKind.InvalidConfiguration ||
                _setupConfigurationAssessment.Kind == UPilotSetupConfigurationKind.IntegrationBusy) return true;
            await RunSetupAsync();
            return true;
        }
    }
}
