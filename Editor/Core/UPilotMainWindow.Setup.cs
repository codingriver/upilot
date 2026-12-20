// -----------------------------------------------------------------------
// UPilot Editor - first setup view hosted by the main window.
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    public sealed partial class UPilotMainWindow
    {
        internal enum UPilotMainView
        {
            Dashboard,
            Setup,
            AutomaticFirstSetup,
        }

        private static readonly Color SetupPrimaryColor = new(0.25f, 0.56f, 0.90f);
        private static readonly Color SetupReadyColor = new(0.30f, 0.72f, 0.36f);
        internal const bool SetupApprovesProjectWritesByDefault = true;

        private UPilotMainView _mainView;
        private bool _setupAdvanced;
        private bool _showSetupDetails;
        private bool _setupManualPorts;
        private bool _setupManualRuntime;
        private string[] _setupClients = Array.Empty<string>();
        private UPilotSetupWorkflow _setupWorkflow;
        [NonSerialized] private bool _setupInitialized;
        [NonSerialized] private bool _setupCompletionRunning;
        private string _setupCompletionMessage = "";
        private MessageType _setupCompletionMessageType = MessageType.None;
        private Vector2 _setupScroll;
        private string _setupRecoveryFailure = "";
        private bool _showSetupRecoveryFailure;
        private UPilotSetupConfigurationAssessment _setupConfigurationAssessment;
        private bool _editingExistingConfiguration;
        private int _setupInspectionGeneration;
        private Task _setupInspection;

        private string _setupHost = UPilotBridge.DefaultWsHost;
        private int _setupWsPort = UPilotBridge.DefaultWsPort;
        private int _setupHttpPort = UPilotBridge.DefaultHttpPort;
        private string _setupPortMessage = "";
        private MessageType _setupPortMessageType;

        private bool _setupApproveProjectWrites = SetupApprovesProjectWritesByDefault;

        internal static UPilotMainView? InitialSetupView(UPilotSetupConfigurationKind kind, bool serviceReady)
        {
            if (serviceReady) return null;
            return kind == UPilotSetupConfigurationKind.FirstSetup || kind == UPilotSetupConfigurationKind.IncompleteConfiguration
                ? UPilotMainView.AutomaticFirstSetup : UPilotMainView.Dashboard;
        }

        internal static UPilotMainView ResolveAutomaticFirstSetup(EventType input, bool serviceReady)
        {
            // Once the user interacts, keep their edits even if bootstrap completes afterwards.
            if (input == EventType.MouseDown || input == EventType.KeyDown) return UPilotMainView.Setup;
            return input == EventType.Layout && serviceReady ? UPilotMainView.Dashboard : UPilotMainView.AutomaticFirstSetup;
        }

        private void EnterSetupView(UPilotMainView view = UPilotMainView.Setup)
        {
            if (_setupCompletionRunning) return;
            if (view == UPilotMainView.Setup)
                UPilotBootstrap.SuppressPendingAutomaticStartForConfiguration();
            _mainView = view;
            if (!_setupInitialized)
                InitializeSetupState();
            else if (_setupConfigurationAssessment == null && _setupInspection?.IsCompleted != false)
                _setupInspection = RefreshSetupConfigurationAsync();
            Repaint();
        }

        internal void EnterSetupRecovery(string failure)
        {
            if (_setupCompletionRunning) return;
            InitializeSetupState();
            _setupRecoveryFailure = failure ?? "";
            _editingExistingConfiguration = true;
            EnterSetupView();
        }

        private void InitializeSetupState()
        {
            _setupInitialized = true;
            _setupRecoveryFailure = "";
            _showSetupRecoveryFailure = false;
            _editingExistingConfiguration = UPilotSetupState.WasReset;
            _setupConfigurationAssessment = null;
            _setupWorkflow = null;
            _committedSetupEndpoints = null;
            _setupAdvanced = _showSetupDetails = false;
            _setupCompletionMessage = "";
            ResetAdvancedOptions();
            _setupApproveProjectWrites = SetupApprovesProjectWritesByDefault;
            _setupInspection = RefreshSetupConfigurationAsync();
        }

        private void ResetAdvancedOptions()
        {
            _setupManualPorts = _setupManualRuntime = false;
            _setupPortMessage = "";
            _setupScroll = Vector2.zero;
            ResetSetupRuntimeState();
            var saved = _setupConfigurationAssessment?.Saved;
            _setupHost = _committedSetupEndpoints?.host ??
                (string.IsNullOrWhiteSpace(saved?.WsHost) ? UPilotBridge.DefaultWsHost : saved.WsHost);
            _setupWsPort = _committedSetupEndpoints?.ws ?? (saved?.WsPort > 0 ? saved.WsPort : UPilotBridge.DefaultWsPort);
            _setupHttpPort = _committedSetupEndpoints?.http ?? (saved?.HttpPort > 0 ? saved.HttpPort : UPilotBridge.DefaultHttpPort);
        }

        internal static bool RequiresExistingSetupConfirmation(UPilotSetupConfigurationKind? kind, bool editing, bool serviceReady) =>
            kind == UPilotSetupConfigurationKind.ExistingConfiguration && !editing && !serviceReady;

        internal static string SetupActionLabel(bool serviceReady, bool retry, bool manualPorts, bool manualRuntime,
            bool hasSavedEndpoints)
        {
            if (serviceReady) return "保存配置";
            if (retry) return "重新配置并启动";
            if (manualPorts || manualRuntime) return "配置并启动";
            return hasSavedEndpoints ? "自动修复并启动" : "自动配置并启动";
        }

        private void LeaveSetupView()
        {
            ClearSetupRuntimeContinuation();
            _setupInspectionGeneration++;
            _setupInitialized = false;
            _mainView = UPilotMainView.Dashboard;
            RefreshSnapshot();
        }

        private void DrawSetupView()
        {
            var lifecycle = UPilotMcpServerManager.Instance.LifecycleSnapshot;
            var assessment = _setupConfigurationAssessment;
            var confirm = RequiresExistingSetupConfirmation(assessment?.Kind, _editingExistingConfiguration, lifecycle.IsReady);
            using var page = new EditorGUILayout.VerticalScope(new GUIStyle { padding = new RectOffset(14, 14, 12, 10) });
            if (_setupCompletionRunning && _setupWorkflow == null && _pendingSetupStart.IsBound)
            {
                EditorGUILayout.LabelField("启动并验证服务", _titleStyle);
                DrawServiceLifecycleStatus(lifecycle);
                return;
            }
            if (_setupCompletionRunning && _setupWorkflow != null)
            {
                DrawSetupProgress();
                return;
            }

            var fresh = assessment?.Kind == UPilotSetupConfigurationKind.FirstSetup;
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.LabelField(fresh ? "欢迎使用 UPilot" : "UPilot 配置", _titleStyle);
                using (new EditorGUI.DisabledScope(_setupCompletionRunning))
                    if (!fresh && GUILayout.Button("返回", GUILayout.Width(76), GUILayout.Height(24)))
                    {
                        LeaveSetupView();
                        return;
                    }
            }
            if (assessment == null || confirm || assessment.Kind == UPilotSetupConfigurationKind.InvalidConfiguration ||
                assessment.Kind == UPilotSetupConfigurationKind.IntegrationBusy)
            {
                using var check = new EditorGUILayout.ScrollViewScope(_setupScroll);
                _setupScroll = check.scrollPosition;
                DrawSetupConfigurationConfirmation(confirm);
                return;
            }

            EditorGUILayout.Space(6);
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                EditorGUILayout.LabelField("网络端口", _setupManualPorts ? $"WS {_setupWsPort}  /  HTTP {_setupHttpPort}" : "自动分配");
                EditorGUILayout.LabelField("Server 运行环境", _setupManualRuntime ? "指定 Python" : "自动配置");
                EditorGUILayout.LabelField("Agent 和 Skills", "自动同步");
                EditorGUILayout.LabelField(SetupClientSummary(_setupClients), EditorStyles.wordWrappedMiniLabel);
            }
            EditorGUILayout.Space(6);
            _setupApproveProjectWrites = EditorGUILayout.ToggleLeft("允许 Agent 通过 MCP 修改当前 Unity 项目", _setupApproveProjectWrites);
            var retry = _setupWorkflow != null && _setupCompletionMessageType == MessageType.Error;
            var repair = !_setupManualPorts && HasSavedEndpoints;
            var busy = UPilotSetupWorkflow.IsRunning || lifecycle.Operation?.Active == true ||
                UPilotServiceMaintenance.IsActive || UPilotServerRuntimeService.Instance.PythonEnvironmentState.IsRunning ||
                UPilotServerRuntimeService.Instance.DownloadState.IsRunning || UPilotUpdateService.Instance.IsServiceStartBlocked;
            using (new EditorGUI.DisabledScope(busy || _setupCompletionRunning))
            {
                var previous = GUI.backgroundColor;
                try
                {
                    GUI.backgroundColor = SetupPrimaryColor;
                    var label = SetupActionLabel(lifecycle.IsReady, retry, _setupManualPorts, _setupManualRuntime,
                        HasSavedEndpoints);
                    if (GUILayout.Button(label, GUILayout.Height(40)))
                    {
                        _ = RunSetupAsync();
                        return;
                    }
                }
                finally { GUI.backgroundColor = previous; }
            }
            EditorGUILayout.LabelField(busy ? "服务或环境任务正在进行，请等待操作结束。" :
                repair && !lifecycle.IsReady ? "端口冲突时自动更换并更新 Agent，请同步外部手填地址。" :
                _setupManualRuntime ? "将验证指定的 Python 并按需准备依赖。" : "优先复用本机环境，按需下载服务依赖。", EditorStyles.wordWrappedMiniLabel);
            _setupAdvanced = EditorGUILayout.Foldout(_setupAdvanced, "高级选项", true);
            if (fresh && GUILayout.Button("稍后设置", EditorStyles.centeredGreyMiniLabel, GUILayout.Height(24)))
            {
                LeaveSetupView();
                return;
            }
            using var options = new EditorGUILayout.ScrollViewScope(_setupScroll);
            _setupScroll = options.scrollPosition;
            if (!string.IsNullOrWhiteSpace(_setupCompletionMessage))
            {
                EditorGUILayout.HelpBox(_setupCompletionMessage, _setupCompletionMessageType);
                if (retry)
                    EditorGUILayout.LabelField("未完成阶段 · " + SetupPhaseLabel(_setupWorkflow.Current), EditorStyles.boldLabel);
            }
            else if (assessment.Kind == UPilotSetupConfigurationKind.IncompleteConfiguration)
                EditorGUILayout.HelpBox(assessment.Message, MessageType.Info);
            if (!string.IsNullOrEmpty(_setupRecoveryFailure))
            {
                _showSetupRecoveryFailure = EditorGUILayout.Foldout(_showSetupRecoveryFailure, "上次修复记录", true);
                if (_showSetupRecoveryFailure) EditorGUILayout.HelpBox(_setupRecoveryFailure, MessageType.None);
            }
            if (!_setupAdvanced) return;
            if (_setupWorkflow?.Current == UPilotSetupWorkflow.Step.Environment && _setupCompletionMessageType == MessageType.Error)
            {
                DrawSetupRuntimeOptions();
                DrawSetupPorts();
            }
            else
            {
                DrawSetupPorts();
                DrawSetupRuntimeOptions();
            }
            if (GUILayout.Button("恢复默认设置")) ResetAdvancedOptions();
        }

        private async Task RefreshSetupConfigurationAsync()
        {
            var generation = ++_setupInspectionGeneration;
            try
            {
                var assessment = await UPilotSetupState.InspectConfigurationAsync(manual: true);
                if (this == null || generation != _setupInspectionGeneration) return;
                _setupConfigurationAssessment = assessment;
                _setupClients = assessment.SuggestedClients;
                if (assessment.Saved is UPilotSetupConfigurationSelection saved)
                {
                    if (!string.IsNullOrWhiteSpace(saved.WsHost)) _setupHost = saved.WsHost;
                    if (saved.WsPort > 0) _setupWsPort = saved.WsPort;
                    if (saved.HttpPort > 0) _setupHttpPort = saved.HttpPort;
                    _setupApproveProjectWrites = saved.ProjectWriteAccessApproved ?? _setupApproveProjectWrites;
                    if (!_setupExistingPythonPathEdited && saved.RuntimeMode == "python" && System.IO.File.Exists(saved.RuntimePath))
                        _setupExistingPythonPath = saved.RuntimePath;
                }
                Repaint();
            }
            catch (Exception ex)
            {
                Logger.ReportFailure("SETUP", "[UPilot] 检查首次配置失败：", ex);
                if (this == null || generation != _setupInspectionGeneration) return;
                _setupConfigurationAssessment = new UPilotSetupConfigurationAssessment(
                    UPilotSetupConfigurationKind.InvalidConfiguration, "无法确认当前配置，请检查配置文件后重新检查。", Array.Empty<string>());
                Repaint();
            }
        }

        private bool DrawSetupConfigurationConfirmation(bool confirmExisting)
        {
            var assessment = _setupConfigurationAssessment;
            if (assessment == null)
            {
                EditorGUILayout.HelpBox("正在检查当前项目的已有配置…", MessageType.Info);
                return true;
            }
            if (assessment.Kind == UPilotSetupConfigurationKind.InvalidConfiguration ||
                assessment.Kind == UPilotSetupConfigurationKind.IntegrationBusy)
            {
                EditorGUILayout.HelpBox(assessment.Message,
                    assessment.Kind == UPilotSetupConfigurationKind.IntegrationBusy ? MessageType.Warning : MessageType.Error);
                foreach (var path in assessment.EvidencePaths) EditorGUILayout.LabelField(path, EditorStyles.wordWrappedMiniLabel);
                if (GUILayout.Button("重新检查配置")) { _setupConfigurationAssessment = null; _setupInspection = RefreshSetupConfigurationAsync(); }
                return true;
            }
            if (!confirmExisting) return false;
            EditorGUILayout.HelpBox(assessment.Message, MessageType.Info);
            foreach (var path in assessment.EvidencePaths) EditorGUILayout.LabelField(path, EditorStyles.wordWrappedMiniLabel);
            if (!string.IsNullOrEmpty(_setupCompletionMessage)) EditorGUILayout.HelpBox(_setupCompletionMessage, _setupCompletionMessageType);
            using (new EditorGUI.DisabledScope(_setupCompletionRunning))
            {
                if (GUILayout.Button("确认已有配置（不启动服务）")) _ = ConfirmExistingSetupAsync();
                if (GUILayout.Button("修改配置"))
                {
                    _editingExistingConfiguration = true;
                    _setupAdvanced = true;
                }
            }
            return true;
        }

        private async Task ConfirmExistingSetupAsync()
        {
            if (_setupCompletionRunning) return;
            _setupCompletionRunning = true;
            UPilotBootstrap.SuppressPendingAutomaticStartForConfiguration();
            try
            {
                var selection = _setupConfigurationAssessment.Saved;
                if (selection.RuntimeMode == "python" && selection.PythonBinding == null)
                {
                    await UPilotSetupState.VerifyServiceSelectionAsync(selection);
                    await UPilotServerRuntimeService.Instance.ApplyRuntimeSelectionAsync(UPilotServerRuntimeMode.Python,
                        selection.RuntimePath, allowDownload: false, validateBeforeSave: () =>
                        {
                            if (this == null || _setupConfigurationAssessment?.Saved != selection)
                                throw new OperationCanceledException("已离开当前配置确认，未迁移 Python 路径。");
                        });
                    selection = UPilotSetupState.CaptureSelection(selection.EnabledAgentClients, selection.ProjectWriteAccessApproved);
                }
                await UPilotSetupState.VerifyAndMarkCompletedAsync(selection);
                var registrations = UPilotAgentSetup.SyncSetupClients(selection);
                if (this == null) return;
                _setupInitialized = false;
                _mainView = UPilotMainView.Dashboard;
                RefreshSnapshot();
                ShowNotice("已有配置已确认，未启动服务。" + UPilotAgentSetup.RegistrationSummary(registrations) + "。请重新加载 Agent 客户端。");
            }
            catch (Exception ex)
            {
                Logger.ReportFailure("SETUP", "[UPilot] 已有配置确认失败：", ex);
                if (this != null)
                {
                    _setupCompletionMessage = "已有配置尚未确认：" + ex.Message;
                    _setupCompletionMessageType = MessageType.Error;
                    _setupConfigurationAssessment = null;
                    await RefreshSetupConfigurationAsync();
                }
            }
            finally
            {
                if (this != null) { _setupCompletionRunning = false; Repaint(); }
            }
        }
    }
}
