// SPDX-License-Identifier: MIT
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CodingRiver.UPilot.Lifecycle;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    public sealed partial class UPilotMainWindow
    {
        internal static bool ShouldStartAfterSetup(bool requested, bool serviceReady) => requested && !serviceReady;

        private static string SetupClientSummary(string[] clients) =>
            string.Join("  ·  ", clients.Select(id => id switch {
                "codex" => "Codex", "claude-code" => "Claude Code", "cursor" => "Cursor", "opencode" => "OpenCode", _ => id
            }));

        // Only this window's submitted setup survives a script reload. A manual edit has no binding.
        [Serializable]
        internal struct SetupStart
        {
            public string RequestId, OperationId, RegistrationSummary;
            public MessageType NoticeType;
            internal bool IsBound => !string.IsNullOrEmpty(RequestId) && !string.IsNullOrEmpty(OperationId);

            internal static SetupStart From(string requestId, string operationId, AgentMcpConfigStatus[] registrations) =>
                new SetupStart {
                    RequestId = requestId, OperationId = operationId,
                    RegistrationSummary = UPilotAgentSetup.RegistrationSummary(registrations),
                    NoticeType = registrations.All(status => status.IsConfigured) ? MessageType.Info : MessageType.Warning
                };
        }

        [SerializeField] private SetupStart _pendingSetupStart;

        internal void ResumeSetupStart(LifecycleSnapshot snapshot)
        {
            if (!_pendingSetupStart.IsBound || _mainView != UPilotMainView.Setup) return;
            _setupCompletionRunning = true;
            UPilotQuickStart.ConfiguredStartRecovered -= RecoverSetupStart;
            UPilotQuickStart.ConfiguredStartRecovered += RecoverSetupStart;
            RecoverSetupStart(snapshot);
        }

        internal void RecoverSetupStart(LifecycleSnapshot snapshot)
        {
            var pending = _pendingSetupStart;
            if (!pending.IsBound || snapshot.State == LifecycleState.Restoring) return;
            var receipt = Array.Find(snapshot.Requests, item =>
                item.Request?.RequestId == pending.RequestId && item.OperationId == pending.OperationId);
            if (receipt?.Outcome == LifecycleOutcome.Running) return;

            UPilotQuickStart.ConfiguredStartRecovered -= RecoverSetupStart;
            _pendingSetupStart = default;
            _setupCompletionRunning = false;
            if (_mainView != UPilotMainView.Setup) return;
            if (receipt?.Outcome == LifecycleOutcome.Succeeded && snapshot.IsReady &&
                snapshot.Operation.Id == pending.OperationId)
            {
                ShowSetupSuccess(pending);
                return;
            }

            var canceled = receipt?.Outcome == LifecycleOutcome.Canceled;
            _editingExistingConfiguration = true;
            _setupCompletionMessageType = canceled ? MessageType.Info : MessageType.Error;
            _setupCompletionMessage = receipt?.Outcome == LifecycleOutcome.Succeeded
                ? "配置已保存，原启动已完成，当前服务状态已变化。"
                : (canceled ? "配置已保存，服务启动已取消。" : "配置已保存，服务启动未完成。") +
                  (receipt == null ? "未找到原启动回执。" : receipt.Reason);
            Repaint();
        }

        private void ShowSetupSuccess(SetupStart result)
        {
            _pendingSetupStart = default;
            _setupInitialized = false;
            _mainView = UPilotMainView.Dashboard;
            RefreshSnapshot();
            ShowNotice("UPilot 已就绪。" + result.RegistrationSummary +
                "。请重新加载 Agent 客户端以刷新工具。", result.NoticeType);
        }

        private async Task RunSetupAsync()
        {
            if (_setupCompletionRunning || UPilotSetupWorkflow.IsRunning) return;
            _mainView = UPilotMainView.Setup;
            _setupCompletionMessage = "";
            _setupPortMessage = "";
            _setupScroll = Vector2.zero;
            _showSetupDetails = false;
            ClearSetupRuntimeContinuation();
            var saved = _setupConfigurationAssessment.Saved;
            var keepStandalone = !_setupManualRuntime && saved?.RuntimeMode == "exe" && !saved.SourcePackage &&
                UPilotServerRuntimeService.SupportsStandaloneOnCurrentPlatform && File.Exists(saved.RuntimePath);
            // Switching back to automatic keeps the manual draft out of the submitted endpoints.
            var previous = _committedSetupEndpoints;
            var host = _setupManualPorts ? _setupHost : previous?.host ??
                (string.IsNullOrWhiteSpace(saved?.WsHost) ? UPilotBridge.DefaultWsHost : saved.WsHost);
            var ws = _setupManualPorts ? _setupWsPort : previous?.ws ?? saved?.WsPort ?? UPilotBridge.DefaultWsPort;
            var http = _setupManualPorts ? _setupHttpPort : previous?.http ?? saved?.HttpPort ?? UPilotBridge.DefaultHttpPort;
            var work = _setupWorkflow = new UPilotSetupWorkflow(host, ws, http,
                !_setupManualPorts, HasSavedEndpoints, _setupManualRuntime ? _setupExistingPythonPath : null,
                _setupPythonMakeDefault, keepStandalone, _setupApproveProjectWrites);
            var generation = _setupInspectionGeneration;
            _setupCompletionRunning = true;
            try
            {
                UPilotBootstrap.SuppressPendingAutomaticStartForConfiguration();
                var start = ShouldStartAfterSetup(true, UPilotMcpServerManager.Instance.LifecycleSnapshot.IsReady);
                await work.RunAsync(start, (requestId, operationId) =>
                {
                    if (this != null && generation == _setupInspectionGeneration)
                        _pendingSetupStart = SetupStart.From(requestId, operationId, work.Registrations);
                });
                if (this == null || generation != _setupInspectionGeneration) return;
                ShowSetupSuccess(_pendingSetupStart.IsBound ? _pendingSetupStart :
                    SetupStart.From("", "", work.Registrations));
                await RefreshAgentConfigsAsync();
            }
            catch (OperationCanceledException ex)
            {
                if (this == null || generation != _setupInspectionGeneration) return;
                _setupCompletionMessage = (work.Current == UPilotSetupWorkflow.Step.Start ?
                    "配置已保存，服务启动已取消。" : "配置已取消。") + ex.Message;
                _setupCompletionMessageType = MessageType.Info;
            }
            catch (Exception ex)
            {
                Logger.ReportFailure("SETUP", $"[UPilot] 配置失败，阶段={work.Current}。", ex);
                if (this == null || generation != _setupInspectionGeneration) return;
                _setupCompletionMessage = (work.Current == UPilotSetupWorkflow.Step.Start ?
                    "配置已保存，服务启动未完成。" : "配置未完成。") + ex.Message;
                _setupCompletionMessageType = MessageType.Error;
                _setupAdvanced = work.Current == UPilotSetupWorkflow.Step.Ports || work.Current == UPilotSetupWorkflow.Step.Environment;
            }
            finally
            {
                if (this != null)
                {
                    if (generation == _setupInspectionGeneration && work.PortsCommitted)
                        _committedSetupEndpoints = (work.Host, work.WsPort, work.HttpPort);
                    _pendingSetupStart = default;
                    _setupCompletionRunning = false;
                    Repaint();
                }
            }
        }

        private static string SetupPhaseLabel(UPilotSetupWorkflow.Step step) => step switch
        {
            UPilotSetupWorkflow.Step.Ports => "网络端口",
            UPilotSetupWorkflow.Step.Environment => "Server 运行环境",
            UPilotSetupWorkflow.Step.Agents => "Agent 和 Skills",
            _ => "启动并验证服务"
        };

        private void DrawSetupProgress()
        {
            var work = _setupWorkflow;
            EditorGUILayout.LabelField("正在配置 UPilot", _titleStyle);
            EditorGUILayout.Space(8);
            using var scroll = new EditorGUILayout.ScrollViewScope(_setupScroll);
            _setupScroll = scroll.scrollPosition;
            var phase = (int)work.Current;
            for (var index = 0; index <= (int)UPilotSetupWorkflow.Step.Start; index++)
            {
                using var row = new EditorGUILayout.HorizontalScope(EditorStyles.helpBox);
                var active = phase == index;
                var marker = phase > index ? "✓" : active
                    ? new string('.', 1 + (int)(EditorApplication.timeSinceStartup * 3) % 3) : "–";
                GUILayout.Label(marker, GUILayout.Width(20), GUILayout.Height(20));
                EditorGUILayout.LabelField(SetupPhaseLabel((UPilotSetupWorkflow.Step)index), active ? EditorStyles.boldLabel : EditorStyles.label);
                GUILayout.Label(active ? "进行中" : phase > index ? "已完成" : "等待中", GUILayout.Width(54));
            }
            if (work.Current == UPilotSetupWorkflow.Step.Environment)
            {
                var state = UPilotServerRuntimeService.Instance.PythonEnvironmentState;
                EditorGUILayout.LabelField(state.IsRunning ? state.Phase : "正在验证指定的运行环境…", EditorStyles.wordWrappedLabel);
            }
            if (work.Current == UPilotSetupWorkflow.Step.Start)
                DrawServiceLifecycleStatus(UPilotMcpServerManager.Instance.LifecycleSnapshot);
            _showSetupDetails = EditorGUILayout.Foldout(_showSetupDetails, "详细信息", true);
            if (_showSetupDetails)
            {
                EditorGUILayout.LabelField($"Host {work.Host}    WS {work.WsPort}    HTTP {work.HttpPort}");
                EditorGUILayout.LabelField(work.Interpreter ?? "自动配置运行环境", EditorStyles.wordWrappedMiniLabel);
                EditorGUILayout.LabelField(SetupClientSummary(work.Clients), EditorStyles.wordWrappedMiniLabel);
            }
            if (work.CanCancel && GUILayout.Button("取消配置")) work.Cancel();
        }
    }

    public static partial class UPilotAgentSetup
    {
        internal static void SyncSetupRules(UPilotSetupConfigurationSelection selection)
        {
            IntegrationSummary(SyncAgentIntegrationsAt(selection.ProjectRoot, selection.PackageRoot,
                selection.HttpPort, apply: true, trigger: "setup"));
        }
    }
}
