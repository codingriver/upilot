// -----------------------------------------------------------------------
// upilot Editor — https://github.com/codingriver/upilot
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Lifecycle;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    public partial class UPilotStatusWindow : EditorWindow
    {
        // ── Volatile state written by background threads ───────────────────────
        private volatile string _diagResult  = "";
        private volatile bool   _diagRunning = false;
        private long            _diagResultAtMs;

        // ── Layout ────────────────────────────────────────────────────────────
        private Vector2 _logScroll;
        private Vector2 _diagScroll;
        private Vector2 _opLogScroll;
        private Vector2 _mainScroll;
        private bool    _autoScroll = true;
        private bool    _opAutoScroll = true;
        private double  _lastRepaint;

        // ── GUI event-stable snapshots (Layout -> Repaint) ───────────────────
        private BridgeStatus         _guiStatusSnapshot;
        private UStatusView          _guiUStatusView;
        private UPilotCompileTaskView _guiCompileTaskView;
        private McpServerStatus      _guiMcpStatusSnapshot;
        private LifecycleSnapshot    _guiLifecycleSnapshot;
        private UPilotUpmRequestObservation[] _guiUpmObservations = Array.Empty<UPilotUpmRequestObservation>();
        private AgentMcpConfigStatus[] _guiAgentConfigSnapshot = Array.Empty<AgentMcpConfigStatus>();
        private List<BridgeLogEntry> _guiLogsSnapshot = new();
        private string               _guiDiagResultSnapshot = "";
        private bool                 _guiDiagRunningSnapshot;
        private long                 _guiDiagResultAtMsSnapshot;
        private bool                 _guiSnapshotInitialized;
        private int                  _guiActiveTab;
        private bool                 _guiManualRestartInProgress;
        private string               _guiToastMessage = "";
        private MessageType          _guiToastType;
        private bool _guiCanEditServiceLaunchSettings;
        private bool _guiFlowRequested;
        private bool _guiFlowCompiled;
        private bool _tracerWindowAvailable;
        private string _guiLaunchSettingsBlockedReason = "";

        // ── Log filter ────────────────────────────────────────────────────────
        private bool _showInfo    = true;
        private bool _showWarn    = true;
        private bool _showError   = true;
        private bool _showCompile = true;
        private bool _showNetwork = true;

        // ── UI state ──────────────────────────────────────────────────────────
        private string _toastMessage = "";
        private MessageType _toastType = MessageType.Info;
        private double _toastExpireAt;

        // ── Operation log tab ──────────────────────────────────────────────
        private bool _opFilterAll   = true;
        private bool _opFilterFail  = false;
        private bool _opFilterStuck = false;
        private List<OperationLogEntry> _guiOpLogsSnapshot = new();

        private const string PythonLaunchProbeTimeoutLabel = "Python 启动检查总时限（秒）";
        private const string LogLevelLabel = "日志级别";
        internal const int SettingsTab = 0;
        internal const int AgentTab = 1;
        internal const int MaintenanceTab = 2;
        internal const int PluginTab = 3;
        internal const int FlowTab = 4;
        internal const int ModuleTab = 5;
        private static readonly string[] TabLabels = { "设置", "Agent", "维护", "插件", "Flow", "MCP 工具" };
        private int _activeTab;
        [NonSerialized] private UPilotGeneralSettingsDraft _settingsDraft = new UPilotGeneralSettingsDraft();
        // Project defaults resolve package identity through Unity APIs; initialize in OnEnable, after deserialization.
        [NonSerialized] private UPilotProjectSettingsDraft _projectSettingsDraft;
        [NonSerialized] private bool _settingsSaving;
        private bool _showUserSettings = true;
        private bool _showProjectSettings = true;
        private bool _showProjectRuntime;
        private bool _showUserExpertSettings;
        private bool _showConnectionTiming;
        private bool _showPackageTiming;
        private bool _showWindowTiming;
        private bool _scrollToRuntimeSettings;
        private string _validationControl = "";
        private string _projectSettingsError = "";
        private string _settingsSaveResult = "";
        private MessageType _settingsSaveResultType;
        private string _generalSettingsError = "";
        // Credentials stay in this window's memory and the explicit user settings file only.
        private string _githubTokenError = "";
        private bool _showGithubToken;
        private Task _githubTokenTest;
        private CancellationTokenSource _githubTokenTestCancellation;
        private string _githubTokenTestResult = "";
        private MessageType _githubTokenTestResultType;
        private bool _showConnectionDetails;
        private bool _showServiceDangerousOperations;
        private bool _showDangerousDiagnostics;
        private bool _showAgentOtherActions;
        private bool _showDiagnosticDetails;
        private bool _showMaintenanceEvidence;
        private int _selectedRestartHistory = -1;

        // ── Styles (lazy-init on main thread) ─────────────────────────────────
        private GUIStyle _styleInfo;
        private GUIStyle _styleWarn;
        private GUIStyle _styleError;
        private GUIStyle _styleBox;
        private Texture2D _texCardError;
        private Texture2D _texCardStuck;
        private Texture2D _texCardActive;
        /// <summary>连接状态面板：与 Inspector 一致，略收紧内边距；行间间距用标准 vertical spacing。</summary>
        private GUIStyle _styleBoxConnection;
        private GUIStyle _styleLogCard;
        private bool     _stylesInit;
        private static bool _tcpProbeErrorLogged;
        private static bool _processExePathErrorLogged;
        private static bool _parentProcessErrorLogged;
        private static bool _processNameErrorLogged;
        private static bool _commandLineErrorLogged;
        private static bool _listeningPortsErrorLogged;
        private static readonly Vector2 MinimumWindowSize = new Vector2(500, 540);

        [MenuItem("UPilot/高级设置", false, 101)]
        public static void Open()
        {
            try
            {
                UPilotWindowPlacement.Open<UPilotStatusWindow>("UPilot 高级设置", MinimumWindowSize);
            }
            catch (Exception ex)
            {
                ReportStatusWindowException("打开 UPilot 高级设置失败", ex);
            }
        }

        /// <summary>打开高级设置的服务运行方式，供异常提示和更新中心直接跳转。</summary>
        public static void OpenRuntimeSettings()
        {
            try
            {
                var win = UPilotWindowPlacement.Open<UPilotStatusWindow>("UPilot 高级设置", MinimumWindowSize);
                win.SelectRuntimeSettings();
                win.Repaint();
            }
            catch (Exception ex)
            {
                ReportStatusWindowException("打开服务运行方式设置失败", ex);
            }
        }

        private void SelectRuntimeSettings()
        {
            SelectSettingsTab(SettingsTab);
            _showProjectSettings = true;
            _showProjectRuntime = true;
            _scrollToRuntimeSettings = true;
            _mainScroll = Vector2.zero;
        }

        internal void SelectSettingsTab(int tab)
        {
            if (tab < SettingsTab || tab > ModuleTab) throw new ArgumentOutOfRangeException(nameof(tab));
            _activeTab = tab;
        }

        private void SelectUserScenePolicySettings()
        {
            SelectSettingsTab(SettingsTab);
            _showUserSettings = true;
            _validationControl = "未保存场景统一策略";
            _mainScroll = Vector2.zero;
        }

        private void SelectUserAuthorizationSettings()
        {
            SelectSettingsTab(SettingsTab);
            _showUserSettings = true;
            _validationControl = "Agent 授权";
            _mainScroll = Vector2.zero;
        }

        private void OnEnable()
        {
            try
            {
                ReloadGeneralSettings();
                RefreshAgentConfigSnapshot();
                foreach (var type in TypeCache.GetTypesDerivedFrom<EditorWindow>())
                    if (type.FullName == "CodingRiver.UPilot.UPilotMonoHookWindow")
                    { _tracerWindowAvailable = true; break; }
            }
            catch (Exception ex)
            {
                ReportStatusWindowException("UPilot 高级设置初始化失败", ex);
                ShowExceptionToast("UPilot 高级设置初始化失败", ex);
            }
            EditorApplication.update -= OnEditorUpdate;
            EditorApplication.update += OnEditorUpdate;
        }

        private void OnFocus()
        {
            ReloadGeneralSettings();
            Repaint();
        }

        private void OnDisable()
        {
            CloseModuleView();
            ClearGithubTokenTest();
            _flowProviderSettings = null;
            Logger.CloseDiagnostics("settings-maintenance-evidence");
            if (_settingsDraft != null) _settingsDraft.GithubToken = _settingsDraft.SavedGithubToken = "";
            _showGithubToken = false;
            EditorApplication.update -= OnEditorUpdate;
            try
            {
                UPilotWindowDiagnostics.OnWindowClosed();
            }
            catch (Exception ex)
            {
                ReportStatusWindowException("UPilot 高级设置关闭处理失败", ex);
            }
        }

        private void OnEditorUpdate()
        {
            try
            {
                ObserveGithubTokenTest();
                UpdateModuleView();
                if (EditorApplication.timeSinceStartup - _lastRepaint > UPilotTimingSettings.DebugWindowRefreshMs / 1000d)
                {
                    _lastRepaint = EditorApplication.timeSinceStartup;
                    Repaint();
                }
            }
            catch (Exception ex)
            {
                EditorApplication.update -= OnEditorUpdate;
                ReportStatusWindowException("UPilot 高级设置刷新回调失败", ex);
            }
        }

        private void InitStyles()
        {
            if (_stylesInit) return;
            _stylesInit = true;

            _styleBox = new GUIStyle(GUI.skin.box)
            {
                padding = new RectOffset(10, 10, 8, 8),
                margin  = new RectOffset(4, 4, 3, 3),
            };
            _styleBoxConnection = new GUIStyle(GUI.skin.box)
            {
                padding = new RectOffset(10, 10, 7, 7),
                margin  = new RectOffset(4, 4, 3, 3),
            };
            _styleInfo = new GUIStyle(EditorStyles.label)
            {
                fontSize = 11,
                wordWrap = true,
                normal   = { textColor = EditorGUIUtility.isProSkin ? new Color(0.75f, 0.75f, 0.75f) : Color.black },
            };
            _styleWarn  = new GUIStyle(_styleInfo) { normal = { textColor = new Color(1f, 0.78f, 0.15f) } };
            _styleError = new GUIStyle(_styleInfo) { normal = { textColor = new Color(1f, 0.35f, 0.35f) } };

            _styleLogCard = new GUIStyle(EditorStyles.helpBox)
            {
                padding = new RectOffset(10, 10, 8, 8),
                margin  = new RectOffset(6, 6, 0, 12),
            };

            _texCardError = MakeSolidTex(new Color(0.4f, 0.1f, 0.1f, 0.3f));
            _texCardStuck = MakeSolidTex(new Color(0.5f, 0.35f, 0.05f, 0.3f));
            _texCardActive = MakeSolidTex(new Color(0.1f, 0.3f, 0.5f, 0.2f));
        }

        private static Texture2D MakeSolidTex(Color c)
        {
            var t = new Texture2D(1, 1);
            t.SetPixel(0, 0, c);
            t.Apply();
            t.hideFlags = HideFlags.HideAndDontSave;
            return t;
        }

        // ─────────────────────────────────── GUI ──────────────────────────────
        // IMPORTANT: snapshot all background-thread-written state here once,
        // so the Layout pass and Repaint pass see identical control counts.

        private void OnGUI()
        {
            try
            {
                DrawStatusWindowGui();
            }
            catch (Exception ex) when (!UPilotMainWindow.IsExitGUIException(ex))
            {
                ReportStatusWindowException("UPilot 高级设置绘制失败", ex);
                DrawExceptionFallback("UPilot 高级设置绘制失败", ex, new Rect(Vector2.zero, position.size));
            }
        }

        private void DrawStatusWindowGui()
        {
            InitStyles();

            var bridge = UPilotBridge.Instance;

            if (ShouldRefreshGuiSnapshot(Event.current.type, _guiSnapshotInitialized))
            {
                CaptureGuiPresentationSnapshot(EditorApplication.timeSinceStartup);
                _guiStatusSnapshot       = bridge.GetStatus();
                _guiUStatusView           = UStatusService.DetailedStatus;
                _guiCompileTaskView = new UPilotCompileTaskView(UPilotCompileService.Instance.ReadCommittedObservation());
                _guiMcpStatusSnapshot    = UPilotMcpServerManager.Instance.GetStatus();
                _guiLifecycleSnapshot    = UPilotMcpServerManager.Instance.LifecycleSnapshot;
                _guiFlowRequested        = UPilotFeatureManager.IsFlowRequested;
                _guiFlowCompiled         = UPilotFeatureManager.IsFlowCompiled;
                _guiCanEditServiceLaunchSettings = UPilotMcpServerManager.Instance.CanEditServiceLaunchSettings(out _guiLaunchSettingsBlockedReason);
                _guiUpmObservations = UPilotUpmRequestObservation.Diagnostics();
                _guiLogsSnapshot         = bridge.GetLogsCopy();
                _guiDiagResultSnapshot   = _diagResult;
                _guiDiagRunningSnapshot  = _diagRunning;
                _guiDiagResultAtMsSnapshot = _diagResultAtMs;
                _guiOpLogsSnapshot       = UPilotOperationTracker.Instance.GetEntriesCopy();

                _guiSnapshotInitialized = true;
            }

            UPilotWindowDiagnostics.RecordWindow(position.width, position.height, _activeTab);
            UPilotLogsTabDiagnostics.ClearNotOnLogsTab();

            if (_guiActiveTab == ModuleTab)
            {
                DrawSettingsToolbar();
                DrawModuleView();
                return;
            }

            _mainScroll.x = 0f;
            var mainContentWidth = Mathf.Max(280f, position.width - 20f);
            _mainScroll = EditorGUILayout.BeginScrollView(
                _mainScroll,
                false,
                true,
                GUIStyle.none,
                GUI.skin.verticalScrollbar,
                GUI.skin.scrollView);
            try
            {
                using (new EditorGUILayout.VerticalScope(GUILayout.Width(mainContentWidth)))
                {
                    DrawTopStatusOverview(_guiStatusSnapshot, _guiMcpStatusSnapshot);
                    DrawToastIfAny();

                    EditorGUILayout.Space(4);
                    DrawRuntimeTab(
                        bridge,
                        _guiStatusSnapshot,
                        _guiMcpStatusSnapshot,
                        _guiDiagResultSnapshot,
                        _guiDiagRunningSnapshot,
                        _guiDiagResultAtMsSnapshot);
                }
            }
            finally
            {
                EditorGUILayout.EndScrollView();
            }
        }

        internal static bool ShouldRefreshGuiSnapshot(EventType eventType, bool snapshotInitialized)
        {
            return !snapshotInitialized || eventType == EventType.Layout;
        }

        internal void CaptureGuiPresentationSnapshot(double now)
        {
            // Navigation and notifications may change during input/update callbacks.
            // Keep their control structure fixed until the next Layout, just like service observations.
            _guiActiveTab = _activeTab;
            _guiManualRestartInProgress = UPilotQuickStart.IsManualRestartInProgress;
            if (now > _toastExpireAt) _toastMessage = string.Empty;
            _guiToastMessage = _toastMessage;
            _guiToastType = _toastType;
        }

        private void DrawSettingsToolbar() =>
            SelectSettingsTab(GUILayout.Toolbar(Mathf.Clamp(_activeTab, SettingsTab, ModuleTab), TabLabels));

        private void DrawRuntimeTab(
            UPilotBridge bridge,
            BridgeStatus status,
            McpServerStatus mcpStatus,
            string diagResult,
            bool diagRunning,
            long diagResultAtMs)
        {
            DrawSettingsToolbar();

            EditorGUILayout.Space(4);

            if (_guiActiveTab == SettingsTab)
            {
                DrawGeneralSettings();
            }
            else if (_guiActiveTab == PluginTab)
            {
                DrawPluginSettings();
            }
            else if (_guiActiveTab == FlowTab)
            {
                DrawFlowSettings();
            }
            else if (_guiActiveTab == AgentTab)
            {
                EditorGUILayout.HelpBox("本页的客户端接入和授权操作按提示立即生效，不由设置页的保存按钮提交。", MessageType.Info);
                DrawAgentSetupSection(_guiAgentConfigSnapshot);
                using (new EditorGUILayout.VerticalScope(_styleBox))
                {
                    EditorGUILayout.LabelField("场景策略执行授权", EditorStyles.boldLabel);
                    EditorGUILayout.LabelField("未保存场景策略和自动处置授权由用户设置统一管理，当前系统用户的全部项目共享。", EditorStyles.wordWrappedMiniLabel);
                    if (GUILayout.Button("编辑用户统一场景策略")) SelectUserScenePolicySettings();
                }
                using (new EditorGUILayout.VerticalScope(_styleBox))
                {
                    EditorGUILayout.LabelField("Agent 授权（用户共享）", EditorStyles.boldLabel);
                    EditorGUILayout.LabelField("队列清理和自动处置权限在用户设置中编辑，点击保存设置后生效。项目写入许可和 AI 服务维护许可继续按项目管理。", EditorStyles.wordWrappedMiniLabel);
                    if (GUILayout.Button("前往用户授权设置")) SelectUserAuthorizationSettings();
                }
            }
            else
            {
                DrawRuntimeSummary(mcpStatus);
                DrawServiceSection(bridge, status, mcpStatus, diagRunning);
                DrawIssueGuidanceSection(bridge, status, mcpStatus);
                DrawDiagnosticsSection(bridge, status, mcpStatus, diagResult, diagRunning, diagResultAtMs);
                DrawQueueOperations();
                EditorGUILayout.Space(4);
                _showMaintenanceEvidence = EditorGUILayout.Foldout(_showMaintenanceEvidence, "详细证据与维护历史", true, EditorStyles.foldoutHeader);
                if (_showMaintenanceEvidence)
                {
                    DrawConnectionSection(status);
                    DrawOperationEvidence();
                    DrawProcessEvidence(mcpStatus);
                    DrawMaintenanceEvidence();
                    using (new EditorGUILayout.VerticalScope(_styleBox)) DrawRestartDiagnostics();
                }
                EditorGUILayout.Space(4);
                DrawLogFileSection();
                DrawMaintenanceOperations(status, mcpStatus, diagRunning);
            }
        }

        private void ReloadGeneralSettings() => ReloadGeneralSettings(UPilotUserSettings.ConfigPath);

        internal void EnsureSettingsDrafts()
        {
            // Existing windows can survive a script reload with newly introduced managed fields unset.
            // Drafts stay in memory only; reload never restores an unsaved credential or project edit.
            if (_settingsDraft == null) _settingsDraft = new UPilotGeneralSettingsDraft();
            if (_projectSettingsDraft == null) _projectSettingsDraft = new UPilotProjectSettingsDraft();
        }

        internal void ReloadGeneralSettings(string userSettingsPath)
        {
            EnsureSettingsDrafts();
            if (_settingsSaving) return;
            _projectSettingsDraft.Reload(out _projectSettingsError);
            var previousToken = _settingsDraft.GithubToken;
            _settingsDraft.Reload(userSettingsPath, out var error, out var tokenError);
            if (previousToken != _settingsDraft.GithubToken) ClearGithubTokenTest();
            _generalSettingsError = string.IsNullOrEmpty(error)
                ? "" : "读取当前用户设置失败，受影响字段的运行时值使用默认值；已保留当前输入和保存基准。\n" + error;
            _githubTokenError = string.IsNullOrEmpty(tokenError)
                ? "" : "读取 GitHub API Token 失败，运行时使用空 Token 继续匿名请求；已保留当前输入和保存基准。\n" + tokenError;
        }

        private void DrawGeneralSettings()
        {
            using (new EditorGUI.DisabledScope(_settingsSaving))
            {
                using (new EditorGUILayout.VerticalScope(_styleBox))
                {
                    _showUserSettings = EditorGUILayout.Foldout(_showUserSettings, "用户设置（跨项目）", true, EditorStyles.foldoutHeader);
                    if (_showUserSettings) DrawUserSettingsFields();
                }
                EditorGUILayout.Space(6);
                using (new EditorGUILayout.VerticalScope(_styleBox))
                {
                    _showProjectSettings = EditorGUILayout.Foldout(_showProjectSettings, "项目设置（当前项目）", true, EditorStyles.foldoutHeader);
                    if (_showProjectSettings) DrawProjectSettingsFields();
                }
            }
            DrawSettingsSaveFooter();
        }

        private void DrawPluginSettings()
        {
            EditorGUILayout.LabelField("编辑器插件（用户共享）", EditorStyles.boldLabel);
            EditorGUILayout.LabelField("当前系统用户的全部项目共享。保存后应用，其他已打开项目获得焦点后刷新。", EditorStyles.wordWrappedMiniLabel);
            using (new EditorGUI.DisabledScope(_settingsSaving))
            {
                _settingsDraft.ConsoleCopyEnabled = DrawPluginToggle("Console 日志复制", "console-copy",
                    _settingsDraft.ConsoleCopyEnabled, _settingsDraft.SavedDownloads.consoleCopyEnabled,
                    "在 Console 中右键复制选中日志的正文；关闭后取消右键事件监听。");
                _settingsDraft.HierarchyToolsEnabled = DrawPluginToggle("Hierarchy 工具", "hierarchy-tools",
                    _settingsDraft.HierarchyToolsEnabled, _settingsDraft.SavedDownloads.hierarchyToolsEnabled,
                    "提供统计、复制名称与路径、打印树形结构的右键菜单；关闭只隐藏入口。");
                _settingsDraft.RendererSortingEnabled = DrawPluginToggle("Renderer 排序编辑", "renderer-sorting",
                    _settingsDraft.RendererSortingEnabled, _settingsDraft.SavedDownloads.rendererSortingEnabled,
                    "在 MeshRenderer、SkinnedMeshRenderer Inspector 底部编辑 Sorting Layer 和 Order。关闭后隐藏排序区域，CustomEditor 包装器仍注册并转发原生 Inspector。");
                _settingsDraft.AssetProbeEnabled = DrawPluginToggle("AssetProbe 资源工作台", "assetprobe",
                    _settingsDraft.AssetProbeEnabled, _settingsDraft.SavedDownloads.assetProbeEnabled,
                    "资源分析、编辑与执行工作台：资源审计、Collider 编辑与 Sprite 批量引用替换。开启不自动执行；写入失败停止并记录错误，不自动重试。与独立 AssetProbe 包不可同时安装。");
                var audit = UPilotEditorExtensions.Observe("assetprobe");
                using (new EditorGUI.DisabledScope(!audit.Known || !audit.Available || !audit.Enabled || audit.CleanupPending))
                    if (GUILayout.Button("打开资产工作台")) UPilotEditorExtensions.Open("assetprobe");
                _settingsDraft.MemoryExplorerEnabled = DrawPluginToggle("Memory Explorer 内存分析", "memory-explorer",
                    _settingsDraft.MemoryExplorerEnabled, _settingsDraft.SavedDownloads.memoryExplorerEnabled,
                    "离线快照、对象与引用、根路径、堆段、比较和导出。采集能力由当前 Unity 版本提供；开启不自动采集。");
                DrawExtensionOpenButton("memory-explorer", "打开 Memory Explorer");
                _settingsDraft.UGUILayoutEnabled = DrawPluginToggle("UGUI Layout 布局工作台", "ugui-layout",
                    _settingsDraft.UGUILayoutEnabled, _settingsDraft.SavedDownloads.uguiLayoutEnabled,
                    "布局、层级、控件创建、Prefab 文档、参考图和 PNG。对象修改先预览再应用；需要 UGUI。");
                DrawExtensionOpenButton("ugui-layout", "打开 UGUI Layout");
                _settingsDraft.RenderingDiagnosticsEnabled = DrawPluginToggle("Rendering Diagnostics 渲染诊断", "rendering-diagnostics",
                    _settingsDraft.RenderingDiagnosticsEnabled, _settingsDraft.SavedDownloads.renderingDiagnosticsEnabled,
                    "只读 Mesh/Renderer、合批候选、视锥与 Bounds 诊断。实验仅操作自有样例，与 AssetProbe 独立启用。");
                DrawExtensionOpenButton("rendering-diagnostics", "打开 Rendering Diagnostics");
                if (GUILayout.Button("恢复插件默认值")) RestorePluginSettingsDefaults();
            }
            DrawSettingsSaveFooter();
        }

        private static void DrawExtensionOpenButton(string id, string label)
        {
            var state = UPilotEditorExtensions.Observe(id);
            using (new EditorGUI.DisabledScope(!state.Known || !state.Available || !state.Enabled || state.CleanupPending))
                if (GUILayout.Button(label)) UPilotEditorExtensions.Open(id);
        }

        private static bool DrawPluginToggle(string label, string id, bool draft, bool saved, string description)
        {
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                draft = EditorGUILayout.ToggleLeft(label, draft, EditorStyles.boldLabel);
                EditorGUILayout.LabelField(description, EditorStyles.wordWrappedMiniLabel);
                EditorGUILayout.LabelField("已保存：" + (saved ? "启用" : "关闭") + "；当前状态：" + UPilotEditorPluginManager.GetStatus(id), EditorStyles.wordWrappedMiniLabel);
                if (draft != saved) EditorGUILayout.LabelField("草稿待保存：" + (draft ? "启用" : "关闭"), EditorStyles.wordWrappedMiniLabel);
            }
            return draft;
        }

        private void RestorePluginSettingsDefaults()
        {
            _settingsDraft.ConsoleCopyEnabled = false;
            _settingsDraft.HierarchyToolsEnabled = true;
            _settingsDraft.RendererSortingEnabled = false;
            _settingsDraft.AssetProbeEnabled = false;
            _settingsDraft.MemoryExplorerEnabled = false;
            _settingsDraft.UGUILayoutEnabled = false;
            _settingsDraft.RenderingDiagnosticsEnabled = false;
        }

        private void DrawSettingsSaveFooter()
        {
            EditorGUILayout.Space(6);
            EditorGUILayout.LabelField("修改、清空和恢复默认仅更新草稿，点击保存设置后统一提交设置页、插件页及项目草稿。保存运行配置不会启动或重启服务。", EditorStyles.wordWrappedMiniLabel);
            using (new EditorGUI.DisabledScope(_settingsSaving))
                if (GUILayout.Button(_settingsSaving ? "正在保存…" : "保存设置", GUILayout.Height(28))) SaveGeneralSettings();
            if (!string.IsNullOrEmpty(_generalSettingsError))
                EditorGUILayout.HelpBox(_generalSettingsError, MessageType.Error);
            if (!string.IsNullOrEmpty(_projectSettingsError))
                EditorGUILayout.HelpBox(_projectSettingsError, MessageType.Error);
            if (!string.IsNullOrEmpty(_settingsSaveResult))
                EditorGUILayout.HelpBox(_settingsSaveResult, _settingsSaveResultType);
        }

        private void DrawUserSettingsFields()
        {
            EditorGUILayout.LabelField("当前系统用户的全部项目共享。", EditorStyles.wordWrappedMiniLabel);
            EditorGUILayout.LabelField("配置文件：" + UPilotUserSettings.ConfigPath, EditorStyles.wordWrappedMiniLabel);
            EditorGUILayout.LabelField("下载", EditorStyles.miniBoldLabel);
            _settingsDraft.SegmentSizeKiB = DrawSettingsTextField("分片大小上限（KiB）", _settingsDraft.SegmentSizeKiB);
            _settingsDraft.ConcurrentDownloads = DrawSettingsTextField("最大并发下载数", _settingsDraft.ConcurrentDownloads);
            EditorGUILayout.LabelField("正整数，默认 512 KiB、8 个并发请求；仅影响下一次下载。", EditorStyles.wordWrappedMiniLabel);
            EditorGUILayout.Space(4);
            EditorGUILayout.LabelField("自动更新", EditorStyles.miniBoldLabel);
            _settingsDraft.AutoUpdateEnabled = EditorGUILayout.ToggleLeft("启用自动检查并安装更新", _settingsDraft.AutoUpdateEnabled);
            _settingsDraft.AutoUpdateCheckIntervalMinutes = DrawSettingsTextField("自动检查更新间隔（分钟）", _settingsDraft.AutoUpdateCheckIntervalMinutes, "正整数，默认 60");
            EditorGUILayout.LabelField("保存后生效。UPilot 启动稳定 10 秒后首次检查，之后按间隔检查；仅在 EditMode 触发，到期处于 PlayMode 时跳过本次。发现新版本后自动打开主界面并安装，安装期间阻止进入 PlayMode。", EditorStyles.wordWrappedMiniLabel);
            EditorGUILayout.Space(4);
            EditorGUILayout.LabelField("界面与采集", EditorStyles.miniBoldLabel);
            _settingsDraft.MainWindowRefreshMs = DrawSettingsTextField("主窗口刷新（ms）", _settingsDraft.MainWindowRefreshMs, "100～5000，默认 400");
            _settingsDraft.DebugWindowRefreshMs = DrawSettingsTextField("设置／调试／更新刷新（ms）", _settingsDraft.DebugWindowRefreshMs, "100～5000，默认 300");
            _settingsDraft.StepWindowRefreshMs = DrawSettingsTextField("Step 管理窗口刷新（ms）", _settingsDraft.StepWindowRefreshMs, "100～5000，默认 1000");
            _settingsDraft.ProfilerCaptureDefaultDurationSeconds = DrawSettingsTextField("Profiler 默认采集（秒）", _settingsDraft.ProfilerCaptureDefaultDurationSeconds, "1～3600，默认 30；运行中采集不变");
            _settingsDraft.LogToUnityConsole = EditorGUILayout.ToggleLeft("同步普通日志到 Unity Console", _settingsDraft.LogToUnityConsole);
            EditorGUILayout.LabelField("达到所选日志级别的警告始终显示，错误和异常始终报红。显式采集时长优先，已开始的采集保留原参数。", EditorStyles.wordWrappedMiniLabel);
            EditorGUILayout.Space(4);
            DrawUnsavedScenePolicySection();
            EditorGUILayout.Space(4);
            DrawAutomationAuthorizationSection();
            EditorGUILayout.Space(4);
            DrawGithubTokenSettings();
            EditorGUILayout.Space(4);
            DrawUserExpertSettings();
            if (GUILayout.Button("恢复当前用户默认值（保留 Token）")) RestoreUserSettingsDefaults();
            EditorGUILayout.Space(4);
            EditorGUILayout.LabelField("端口登记", EditorStyles.miniBoldLabel);
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("打印端口登记列表")) UPilotPortRegistry.ForUser().Print();
                if (GUILayout.Button("清除端口登记列表")) UPilotPortRegistry.ForUser().Clear();
            }
            EditorGUILayout.LabelField("端口登记操作立即执行，无需保存设置。登记仅供参考；清除不改变项目端点，不影响运行中的服务。", EditorStyles.wordWrappedMiniLabel);
        }

        private void RestoreUserSettingsDefaults()
        {
            _settingsDraft.SegmentSizeKiB = "512";
            _settingsDraft.ConcurrentDownloads = "8";
            RestorePluginSettingsDefaults();
            _settingsDraft.AutoUpdateEnabled = false;
            _settingsDraft.AutoUpdateCheckIntervalMinutes = "60";
            _settingsDraft.MainWindowRefreshMs = "400";
            _settingsDraft.DebugWindowRefreshMs = "300";
            _settingsDraft.StepWindowRefreshMs = "1000";
            _settingsDraft.ProfilerCaptureDefaultDurationSeconds = "30";
            _settingsDraft.LogToUnityConsole = true;
            _settingsDraft.UnsavedScenePolicy = UPilotSafetyConfig.UnsavedScenePolicyBlock;
            _settingsDraft.AiQueueCleanupAllowed = true;
            _settingsDraft.AgentAuthorization = UPilotAutomationAuthorizationConfig.CreateDefault();
            RestoreUserExpertDefaults();
        }

        private void RestoreUserExpertDefaults()
        {
            _settingsDraft.HeartbeatIntervalSeconds = "3";
            _settingsDraft.HealthCheckIntervalSeconds = "20";
            _settingsDraft.WatchdogIntervalSeconds = "2";
            _settingsDraft.BridgeReconnectDelaySeconds = "1";
            _settingsDraft.ServiceOperationTimeoutSeconds = "120";
            _settingsDraft.PythonLaunchProbeTimeoutSeconds = UPilotUserSettingsData.DefaultPythonLaunchProbeTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
            _settingsDraft.UpmRequestObservationTimeoutSeconds = "600";
            _settingsDraft.UpmCompletionCheckIntervalMs = "100";
            _settingsDraft.PackageUpdateRecoveryTimeoutSeconds = "600";
            _settingsDraft.UpdateCenterPostOperationDelaySeconds = "10";
            _settingsDraft.WindowObservationTimeoutMs = "5000";
            _settingsDraft.ModalCheckIntervalMs = "100";
        }

        private void DrawUserExpertSettings()
        {
            _showUserExpertSettings = EditorGUILayout.Foldout(_showUserExpertSettings, "专家参数", true);
            if (!_showUserExpertSettings) return;
            EditorGUILayout.LabelField("当前用户全部项目共享。保存后更新当前项目的心跳、Health 和 Watchdog 调度；其他已打开项目在获得焦点后刷新。", EditorStyles.wordWrappedMiniLabel);
            EditorGUILayout.LabelField("已开始的服务、重连、包操作和窗口观察保留原参数与期限，新值用于之后的操作。", EditorStyles.wordWrappedMiniLabel);
            _showConnectionTiming = EditorGUILayout.Foldout(_showConnectionTiming, "连接与服务", true);
            if (_showConnectionTiming)
            {
                var previousWidth = EditorGUIUtility.labelWidth;
                try
                {
                    var requiredWidth = EditorStyles.label.CalcSize(new GUIContent(PythonLaunchProbeTimeoutLabel)).x + 8f;
                    EditorGUIUtility.labelWidth = Mathf.Max(previousWidth, requiredWidth);
                    _settingsDraft.HeartbeatIntervalSeconds = DrawSettingsTextField("Bridge 心跳间隔（秒）", _settingsDraft.HeartbeatIntervalSeconds, "1～600，默认 3");
                    _settingsDraft.HealthCheckIntervalSeconds = DrawSettingsTextField("HTTP Health 诊断间隔（秒）", _settingsDraft.HealthCheckIntervalSeconds, "1～600，默认 20");
                    _settingsDraft.WatchdogIntervalSeconds = DrawSettingsTextField("命令 Watchdog 检查（秒）", _settingsDraft.WatchdogIntervalSeconds, "1～60，默认 2；不改变命令超时");
                    _settingsDraft.BridgeReconnectDelaySeconds = DrawSettingsTextField("Bridge 重连等待（秒）", _settingsDraft.BridgeReconnectDelaySeconds, "1～60，默认 1");
                    _settingsDraft.ServiceOperationTimeoutSeconds = DrawSettingsTextField("服务操作默认总期限（秒）", _settingsDraft.ServiceOperationTimeoutSeconds, "30～600，默认 120；仅用于新接纳的操作");
                    _settingsDraft.PythonLaunchProbeTimeoutSeconds = DrawSettingsTextField(PythonLaunchProbeTimeoutLabel, _settingsDraft.PythonLaunchProbeTimeoutSeconds, "1～600，默认 15。两次 Python 检查共享时限，受服务操作剩余时间限制；保存后用于下次启动。");
                }
                finally
                {
                    EditorGUIUtility.labelWidth = previousWidth;
                }
            }
            _showPackageTiming = EditorGUILayout.Foldout(_showPackageTiming, "包操作与更新", true);
            if (_showPackageTiming)
            {
                _settingsDraft.UpmRequestObservationTimeoutSeconds = DrawSettingsTextField("UPM 请求观察期限（秒）", _settingsDraft.UpmRequestObservationTimeoutSeconds, "30～3600，默认 600");
                _settingsDraft.UpmCompletionCheckIntervalMs = DrawSettingsTextField("UPM 完成检查间隔（ms）", _settingsDraft.UpmCompletionCheckIntervalMs, "50～1000，默认 100");
                _settingsDraft.PackageUpdateRecoveryTimeoutSeconds = DrawSettingsTextField("包更新恢复等待（秒）", _settingsDraft.PackageUpdateRecoveryTimeoutSeconds, "30～3600，默认 600");
                _settingsDraft.UpdateCenterPostOperationDelaySeconds = DrawSettingsTextField("更新完成后检查延迟（秒）", _settingsDraft.UpdateCenterPostOperationDelaySeconds, "1～60，默认 10");
                EditorGUILayout.LabelField("观察超时后，包操作仍可能继续执行；请先检查原操作结果。", EditorStyles.wordWrappedMiniLabel);
            }
            _showWindowTiming = EditorGUILayout.Foldout(_showWindowTiming, "窗口自动化", true);
            if (_showWindowTiming)
            {
                var previousTimeout = _settingsDraft.WindowObservationTimeoutMs;
                _settingsDraft.WindowObservationTimeoutMs = DrawSettingsTextField("窗口／模态观察（ms）", previousTimeout, "500～30000，默认 5000");
                if (_settingsDraft.WindowObservationTimeoutMs != previousTimeout &&
                    IsNumberInRange(_settingsDraft.WindowObservationTimeoutMs, 500, 30000) &&
                    IsNumberInRange(_settingsDraft.ModalCheckIntervalMs, 50, 1000))
                    _settingsDraft.ModalCheckIntervalMs = Math.Min(int.Parse(_settingsDraft.ModalCheckIntervalMs, CultureInfo.InvariantCulture),
                        int.Parse(_settingsDraft.WindowObservationTimeoutMs, CultureInfo.InvariantCulture) / 2).ToString(CultureInfo.InvariantCulture);
                _settingsDraft.ModalCheckIntervalMs = DrawSettingsTextField("模态检查间隔（ms）", _settingsDraft.ModalCheckIntervalMs, "50～1000，默认 100；须不超过观察期限的一半");
            }
            if (GUILayout.Button("恢复专家参数默认值")) RestoreUserExpertDefaults();
        }

        private void DrawProjectSettingsFields()
        {
            var values = _projectSettingsDraft.Values;
            var projectPath = UPilotProjectConfig.ProjectRoot;
            EditorGUILayout.LabelField("项目名称：" + new DirectoryInfo(projectPath).Name, EditorStyles.wordWrappedMiniLabel);
            EditorGUILayout.LabelField("完整路径：" + projectPath, EditorStyles.wordWrappedMiniLabel);
            EditorGUILayout.LabelField("仅影响当前项目。项目配置与本机项目偏好保留原存储位置；任务开始后保留原参数和期限。", EditorStyles.wordWrappedMiniLabel);
            var canEditLaunch = _guiCanEditServiceLaunchSettings;
            var launchBlockedReason = _guiLaunchSettingsBlockedReason;
            EditorGUILayout.Space(4);
            _showProjectRuntime = EditorGUILayout.Foldout(_showProjectRuntime, "服务与连接", true, EditorStyles.foldoutHeader);
            if (_showProjectRuntime)
            {
                values.autoStart = EditorGUILayout.ToggleLeft("Unity 初始化后自动启动 UPilot", values.autoStart);
                var runtimeRect = EditorGUILayout.GetControlRect(false, 1);
                if (_scrollToRuntimeSettings && Event.current.type == EventType.Repaint)
                {
                    _mainScroll.y = Mathf.Max(0, runtimeRect.y - 65);
                    _scrollToRuntimeSettings = false;
                    Repaint();
                }
                if (!canEditLaunch)
                {
                    EditorGUILayout.HelpBox(launchBlockedReason, MessageType.Info);
                    if (GUILayout.Button("停止 UPilot 以修改运行设置…") && EditorUtility.DisplayDialog(
                        "停止 UPilot？", "Agent 将暂时无法操作 Unity。停止完成后可编辑运行设置；保存不会自动启动服务。", "停止 UPilot", "取消"))
                        RunStatusAction("停止 UPilot 失败", UPilotQuickStart.Stop);
                }
                using (new EditorGUI.DisabledScope(!canEditLaunch))
                {
                    EditorGUILayout.LabelField("运行方式", "Python 环境");
                    EditorGUILayout.LabelField("已配置解释器", values.pythonPath, EditorStyles.wordWrappedMiniLabel);
                    if (GUILayout.Button("配置 Python 环境…"))
                        UPilotMainWindow.OpenPythonSetup(values.runtimeMode == UPilotServerRuntimeMode.Python
                            ? values.pythonPath : "");
                    if (UPilotServerRuntimeService.IsSourceUpdateChannel())
                        values.pythonEntryPath = DrawPathDraft("Python 入口", values.pythonEntryPath);
                    values.wsHost = DrawSettingsTextField("主机地址", values.wsHost);
                    values.wsPort = DrawProjectInt("Unity WS 端口", values.wsPort, 1, 65535);
                    values.httpPort = DrawProjectInt(UPilotMainWindow.McpPortLabel, values.httpPort, 1, 65535);
                    if (GUILayout.Button("确认连接地址（随保存提交）")) ConfirmConnectionSettings(false);
                    if (GUILayout.Button("恢复默认连接地址")) ConfirmConnectionSettings(true);
                }
                EditorGUILayout.LabelField("保存后使用维护页的启动操作。端点必须为不同的有效端口，端口登记仅作参考。", EditorStyles.wordWrappedMiniLabel);
            }
            EditorGUILayout.Space(4);
            EditorGUILayout.LabelField("输出文件", EditorStyles.miniBoldLabel);
            values.debugWireLogs = EditorGUILayout.ToggleLeft("调试通信日志（完整通信 payload）", values.debugWireLogs);
            values.entityIdLogs = EditorGUILayout.ToggleLeft("对象 ID 转换日志", values.entityIdLogs);
            values.outputRetentionDays = DrawProjectInt("输出保留天数", values.outputRetentionDays, 1, 365);
            EditorGUILayout.Space(4);
            DrawUpdateReminderSettings(values);
            EditorGUILayout.Space(4);
            DrawOptionalFeatureSettings();
            EditorGUILayout.Space(4);
            if (GUILayout.Button("恢复项目普通偏好默认值")) _projectSettingsDraft.RestoreDefaults();
            EditorGUILayout.LabelField("恢复默认不会修改连接地址、运行方式、运行文件或 Python 入口。", EditorStyles.wordWrappedMiniLabel);
        }

        private void DrawUpdateReminderSettings(UPilotProjectSettingsValues values)
        {
            EditorGUILayout.LabelField("更新提醒", EditorStyles.miniBoldLabel);
            EditorGUILayout.LabelField("已忽略版本", string.IsNullOrEmpty(values.skippedReleaseReminderVersion)
                ? "无" : values.skippedReleaseReminderVersion);
            using (new EditorGUI.DisabledScope(string.IsNullOrEmpty(values.skippedReleaseReminderVersion)))
                if (GUILayout.Button("恢复此版本提醒（随保存提交）")) values.skippedReleaseReminderVersion = "";
            EditorGUILayout.LabelField("仅影响当前项目。恢复提醒需点击保存设置，不会自动检查、下载或安装更新。", EditorStyles.wordWrappedMiniLabel);
        }

        private void DrawOptionalFeatureSettings()
        {
            EditorGUILayout.LabelField("可选功能", EditorStyles.miniBoldLabel);
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.LabelField("Flow", "基础框架常驻；在 Flow 页签配置");
                if (GUILayout.Button("设置…", GUILayout.Width(70)))
                    SelectSettingsTab(FlowTab);
            }
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.LabelField("追踪器", _tracerWindowAvailable ? "可用，手动管理" : "当前不可用");
                using (new EditorGUI.DisabledScope(!_tracerWindowAvailable))
                    if (GUILayout.Button("打开…", GUILayout.Width(70)))
                        RunStatusAction("打开追踪器失败", () => ExecuteSettingsMenu("UPilot/追踪器"));
            }
            EditorGUILayout.LabelField("Flow 配置位于 Flow 页签；追踪器在专用窗口管理。", EditorStyles.wordWrappedMiniLabel);
        }

        private static void ExecuteSettingsMenu(string path)
        {
            if (!EditorApplication.ExecuteMenuItem(path))
                throw new InvalidOperationException("当前菜单不可用：" + path);
        }

        private string DrawSettingsTextField(string label, string value, string tooltip = "")
        {
            GUI.SetNextControlName(label);
            var result = EditorGUILayout.TextField(new GUIContent(label, tooltip), value);
            FocusValidationField(label);
            return result;
        }

        internal bool ConfirmConnectionSettings(bool restoreDefaults)
        {
            string error;
            var confirmed = restoreDefaults
                ? _projectSettingsDraft.RestoreEndpointDefaults(out error)
                : _projectSettingsDraft.ConfirmEndpoints(out error);
            _settingsSaveResult = confirmed ? "连接地址已确认，点击保存设置后提交。" : "连接地址尚未确认：" + error;
            _settingsSaveResultType = confirmed ? MessageType.Info : MessageType.Error;
            if (!confirmed)
            {
                Logger.LogError("SETTINGS", "[UPilot] 确认连接地址失败：" + error);
                LocateValidationError(error, false);
            }
            return confirmed;
        }

        private int DrawProjectInt(string label, int value, int min, int max)
        {
            GUI.SetNextControlName(label);
            var result = EditorGUILayout.IntField(new GUIContent(label, $"范围 {min}～{max}；保存时验证"), value);
            FocusValidationField(label);
            return result;
        }

        private string DrawPathDraft(string label, string value)
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                value = DrawSettingsTextField(label, value);
                if (GUILayout.Button("选择…", GUILayout.Width(54)))
                {
                    var selected = EditorUtility.OpenFilePanel("选择 " + label, "", "");
                    if (!string.IsNullOrWhiteSpace(selected)) value = selected;
                }
            }
            return value;
        }

        private void DrawProjectLogLevel(UPilotProjectSettingsValues values)
        {
            var levels = UPilotOutputsConfig.LogLevels;
            var index = Array.IndexOf(levels, values.logLevel);
            EditorGUI.BeginChangeCheck();
            GUI.SetNextControlName(LogLevelLabel);
            var selected = EditorGUILayout.Popup(LogLevelLabel, index < 0 ? 1 : index, levels);
            FocusValidationField(LogLevelLabel);
            if (EditorGUI.EndChangeCheck()) values.logLevel = levels[selected];
        }

        private void FocusValidationField(string label)
        {
            if (_validationControl != label || Event.current.type != EventType.Repaint) return;
            _mainScroll.y = Mathf.Max(0, GUILayoutUtility.GetLastRect().y - 65);
            GUI.FocusControl(label);
            _validationControl = "";
            Repaint();
        }

        internal void LocateValidationError(string error, bool userSettings)
        {
            SelectSettingsTab(SettingsTab);
            _scrollToRuntimeSettings = false;
            if (userSettings)
            {
                _showUserSettings = true;
                var names = new[] {
                    ("maxSegmentSizeBytes", "分片大小上限（KiB）"), ("分片大小", "分片大小上限（KiB）"),
                    ("maxConcurrentSegmentRequests", "最大并发下载数"), ("并发", "最大并发下载数"),
                    ("mainWindowRefreshMs", "主窗口刷新（ms）"), ("主窗口", "主窗口刷新（ms）"),
                    ("debugWindowRefreshMs", "设置／调试／更新刷新（ms）"), ("高级设置窗口", "设置／调试／更新刷新（ms）"),
                    ("stepWindowRefreshMs", "Step 管理窗口刷新（ms）"), ("Step 窗口", "Step 管理窗口刷新（ms）"),
                    ("profilerCaptureDefaultDurationSeconds", "Profiler 默认采集（秒）"), ("Profiler", "Profiler 默认采集（秒）"),
                    ("unsavedScenePolicy", "未保存场景统一策略"), ("场景策略", "未保存场景统一策略"),
                    ("Token", "API Token"),
                    ("autoUpdateCheckIntervalMinutes", "自动检查更新间隔（分钟）"), ("自动检查更新间隔", "自动检查更新间隔（分钟）"),
                };
                if (!long.TryParse(_settingsDraft.SegmentSizeKiB, NumberStyles.Integer, CultureInfo.InvariantCulture, out var segment) ||
                    segment <= 0 || segment > long.MaxValue / 1024) { _validationControl = "分片大小上限（KiB）"; return; }
                if (!IsNumberInRange(_settingsDraft.ConcurrentDownloads, 1, int.MaxValue)) { _validationControl = "最大并发下载数"; return; }
                if (!IsNumberInRange(_settingsDraft.AutoUpdateCheckIntervalMinutes, 1, int.MaxValue)) { _validationControl = "自动检查更新间隔（分钟）"; return; }
                if (!IsNumberInRange(_settingsDraft.MainWindowRefreshMs, 100, 5000)) { _validationControl = "主窗口刷新（ms）"; return; }
                if (!IsNumberInRange(_settingsDraft.DebugWindowRefreshMs, 100, 5000)) { _validationControl = "设置／调试／更新刷新（ms）"; return; }
                if (!IsNumberInRange(_settingsDraft.StepWindowRefreshMs, 100, 5000)) { _validationControl = "Step 管理窗口刷新（ms）"; return; }
                if (!IsNumberInRange(_settingsDraft.ProfilerCaptureDefaultDurationSeconds, 1, 3600)) { _validationControl = "Profiler 默认采集（秒）"; return; }
                var expertFields = new[] {
                    ("heartbeatIntervalSeconds", "Bridge 心跳间隔（秒）", _settingsDraft.HeartbeatIntervalSeconds, 1, 600, 1),
                    ("healthCheckIntervalSeconds", "HTTP Health 诊断间隔（秒）", _settingsDraft.HealthCheckIntervalSeconds, 1, 600, 1),
                    ("watchdogIntervalSeconds", "命令 Watchdog 检查（秒）", _settingsDraft.WatchdogIntervalSeconds, 1, 60, 1),
                    ("bridgeReconnectDelaySeconds", "Bridge 重连等待（秒）", _settingsDraft.BridgeReconnectDelaySeconds, 1, 60, 1),
                    ("serviceOperationTimeoutSeconds", "服务操作默认总期限（秒）", _settingsDraft.ServiceOperationTimeoutSeconds, 30, 600, 1),
                    ("pythonLaunchProbeTimeoutSeconds", PythonLaunchProbeTimeoutLabel, _settingsDraft.PythonLaunchProbeTimeoutSeconds, 1, UPilotUserSettingsData.MaxPythonLaunchProbeTimeoutSeconds, 1),
                    ("upmRequestObservationTimeoutSeconds", "UPM 请求观察期限（秒）", _settingsDraft.UpmRequestObservationTimeoutSeconds, 30, 3600, 2),
                    ("upmCompletionCheckIntervalMs", "UPM 完成检查间隔（ms）", _settingsDraft.UpmCompletionCheckIntervalMs, 50, 1000, 2),
                    ("packageUpdateRecoveryTimeoutSeconds", "包更新恢复等待（秒）", _settingsDraft.PackageUpdateRecoveryTimeoutSeconds, 30, 3600, 2),
                    ("updateCenterPostOperationDelaySeconds", "更新完成后检查延迟（秒）", _settingsDraft.UpdateCenterPostOperationDelaySeconds, 1, 60, 2),
                    ("windowObservationTimeoutMs", "窗口／模态观察（ms）", _settingsDraft.WindowObservationTimeoutMs, 500, 30000, 3),
                    ("modalCheckIntervalMs", "模态检查间隔（ms）", _settingsDraft.ModalCheckIntervalMs, 50, 1000, 3),
                };
                var invalidExpert = expertFields.FirstOrDefault(field => !IsNumberInRange(field.Item3, field.Item4, field.Item5));
                if (invalidExpert.Item1 == null)
                    invalidExpert = expertFields.FirstOrDefault(field => (error ?? "").IndexOf(field.Item1, StringComparison.OrdinalIgnoreCase) >= 0);
                if (invalidExpert.Item1 == null && ((error ?? "").Contains("模态") ||
                    int.Parse(_settingsDraft.ModalCheckIntervalMs, CultureInfo.InvariantCulture) > int.Parse(_settingsDraft.WindowObservationTimeoutMs, CultureInfo.InvariantCulture) / 2))
                    invalidExpert = expertFields.First(field => field.Item1 == "modalCheckIntervalMs");
                if (invalidExpert.Item1 != null)
                {
                    _showUserExpertSettings = true;
                    _showConnectionTiming |= invalidExpert.Item6 == 1;
                    _showPackageTiming |= invalidExpert.Item6 == 2;
                    _showWindowTiming |= invalidExpert.Item6 == 3;
                    _validationControl = invalidExpert.Item2;
                    return;
                }
                _validationControl = "API Token";
                foreach (var (key, label) in names)
                    if ((error ?? "").IndexOf(key, StringComparison.OrdinalIgnoreCase) >= 0) { _validationControl = label; break; }
                return;
            }
            _showProjectSettings = true;
            if ((error ?? "").Contains("logLevel"))
            {
                SelectSettingsTab(MaintenanceTab);
                _validationControl = LogLevelLabel;
                return;
            }
            var fields = new[] {
                ("wsHost", "主机地址", 1), ("主机", "主机地址", 1),
                ("httpPort", UPilotMainWindow.McpPortLabel, 1), ("wsPort", "Unity WS 端口", 1), ("端口", "Unity WS 端口", 1),
                ("pythonEntryPath", "Python 入口", 1), ("pythonPath", "Python 解释器", 1), ("serverExePath", "独立服务文件", 1),
                ("runtimeMode", "运行方式", 1),
                ("outputRetentionDays", "输出保留天数", 0),
            };
            var section = 1;
            _validationControl = _projectSettingsDraft.Values.runtimeMode == UPilotServerRuntimeMode.Python ? "Python 解释器" : "独立服务文件";
            foreach (var (key, label, group) in fields)
                if ((error ?? "").IndexOf(key, StringComparison.OrdinalIgnoreCase) >= 0) { _validationControl = label; section = group; break; }
            if (section == 1) _showProjectRuntime = true;
        }

        private static bool IsNumberInRange(string text, int min, int max) =>
            int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) && number >= min && number <= max;

        private void DrawGithubTokenSettings()
        {
            using (new EditorGUILayout.VerticalScope(_styleBox))
            {
                EditorGUILayout.LabelField("GitHub API Token", EditorStyles.boldLabel);
                EditorGUILayout.LabelField("明文保存，当前系统用户所有项目共享。用于官方 GitHub Release 检查与下载，以及手动 Token 认证测试；留空使用匿名模式。", EditorStyles.wordWrappedMiniLabel);
                EditorGUILayout.LabelField("保存时去除首尾空白；Token 内部不能包含空白、控制字符或非 ASCII 字符。", EditorStyles.wordWrappedMiniLabel);
                using (new EditorGUILayout.HorizontalScope())
                {
                    GUI.SetNextControlName("API Token");
                    SetGithubTokenDraft(_showGithubToken
                        ? EditorGUILayout.TextField("API Token", _settingsDraft.GithubToken)
                        : EditorGUILayout.PasswordField("API Token", _settingsDraft.GithubToken));
                    FocusValidationField("API Token");
                    if (GUILayout.Button(_showGithubToken ? "隐藏" : "显示", GUILayout.Width(48)))
                        _showGithubToken = !_showGithubToken;
                }
                using (new EditorGUILayout.HorizontalScope())
                {
                    using (new EditorGUI.DisabledScope(_githubTokenTest != null || string.IsNullOrWhiteSpace(_settingsDraft.GithubToken)))
                        if (GUILayout.Button(_githubTokenTest != null ? "测试中…" : "测试 Token")) StartGithubTokenTest();
                    if (GUILayout.Button("清空 Token")) SetGithubTokenDraft("");
                }
                EditorGUILayout.LabelField("测试当前输入的 Token，不保存设置；最长等待 30 秒。", EditorStyles.wordWrappedMiniLabel);
                if (!string.IsNullOrEmpty(_githubTokenTestResult))
                    EditorGUILayout.HelpBox(_githubTokenTestResult, _githubTokenTestResultType);
                if (!string.IsNullOrEmpty(_githubTokenError))
                    EditorGUILayout.HelpBox(_githubTokenError, MessageType.Error);
            }
        }

        private void SetGithubTokenDraft(string draft)
        {
            if (_settingsDraft.GithubToken == draft) return;
            ClearGithubTokenTest();
            _settingsDraft.GithubToken = draft;
        }

        private void ClearGithubTokenTest()
        {
            _githubTokenTestCancellation?.Cancel();
            _githubTokenTestCancellation?.Dispose();
            _githubTokenTestCancellation = null;
            // Observe faults even if editing/closing discards the pending result.
            _githubTokenTest?.ContinueWith(task => Logger.ReportFailure("SETTINGS", "[UPilot] 已结束的 GitHub Token 测试失败。", new UPilotGitHubConfigurationException(task.Exception.GetBaseException())),
                TaskContinuationOptions.OnlyOnFaulted);
            _githubTokenTest = null;
            _githubTokenTestResult = "";
        }

        private void StartGithubTokenTest()
        {
            if (_githubTokenTest != null) return;
            ClearGithubTokenTest();
            _githubTokenTestCancellation = new CancellationTokenSource();
            _githubTokenTestResult = "正在验证当前输入的 Token…";
            _githubTokenTestResultType = MessageType.Info;
            _githubTokenTest = UPilotGitHubReleaseClient.TestTokenAsync(_settingsDraft.GithubToken, _githubTokenTestCancellation.Token);
        }

        private void ObserveGithubTokenTest()
        {
            if (_githubTokenTest == null || !_githubTokenTest.IsCompleted) return;
            try
            {
                _githubTokenTest.GetAwaiter().GetResult();
                _githubTokenTestResult = "测试成功：GitHub 已确认当前 Token 有效。此结果不代表所有仓库或下载权限均已验证。";
                _githubTokenTestResultType = MessageType.Info;
            }
            catch (Exception ex)
            {
                var safe = new UPilotGitHubConfigurationException(ex);
                _githubTokenTestResult = "测试失败：" + (ex is UPilotGitHubRequestException ? ex.Message : "无法完成认证请求，请检查网络后重试。");
                _githubTokenTestResultType = MessageType.Error;
                Logger.ReportFailure("SETTINGS", "[UPilot] GitHub API Token 测试失败。", safe);
            }
            _githubTokenTest = null;
            _githubTokenTestCancellation?.Dispose();
            _githubTokenTestCancellation = null;
            Repaint();
        }

        private async void SaveGeneralSettings() => await SaveSettingsAsync(UPilotUserSettings.ConfigPath);

        // Keep the page's save coordination testable with isolated storage and credential refresh.
        internal async Task SaveSettingsAsync(string userSettingsPath, Action refreshToken = null)
        {
            if (_settingsSaving) return;
            UPilotGeneralSettingsFields requested;
            try
            {
                requested = _settingsDraft.GetChanges(out var candidate, out var token);
                UPilotUserSettings.ValidateGeneralSettings(candidate, token, requested);
                if (!_projectSettingsDraft.TryValidate(out var error))
                {
                    _settingsSaveResult = "尚未保存：" + error;
                    _settingsSaveResultType = MessageType.Error;
                    Logger.LogError("SETTINGS", "[UPilot] 当前项目设置验证失败：" + error);
                    LocateValidationError(error, false);
                    return;
                }
            }
            catch (Exception ex)
            {
                _settingsSaveResult = "尚未保存：" + ex.Message;
                _settingsSaveResultType = MessageType.Error;
                Logger.ReportFailure("SETTINGS", "[UPilot] 高级设置验证失败。", new UPilotGitHubConfigurationException(ex));
                LocateValidationError(ex.Message, true);
                return;
            }
            _settingsSaving = true;
            _settingsSaveResult = "";
            var messages = new List<string>();
            var succeeded = false;
            var failed = false;
            try
            {
                try
                {
                    if (_settingsDraft.TrySave(userSettingsPath, out var saved, out var error))
                    {
                        if (saved != UPilotGeneralSettingsFields.None)
                        {
                            succeeded = true;
                            _settingsDraft.ApplyPendingFields |= saved & UPilotGeneralSettingsFields.GithubToken;
                            messages.Add("当前用户设置已保存。");
                        }
                    }
                    else
                    {
                        failed = true;
                        messages.Add("当前用户设置保存失败，无法确认保存结果，请再次点击保存。\n" + error);
                    }
                }
                catch (Exception ex)
                {
                    failed = true;
                    messages.Add("当前用户设置保存失败，无法确认保存结果，请再次点击保存。");
                    Logger.ReportFailure("SETTINGS", "[UPilot] 当前用户设置保存失败。", new UPilotGitHubConfigurationException(ex));
                }
                try
                {
                    var projectResult = await _projectSettingsDraft.SaveAsync();
                    if (projectResult.HasChanges || !projectResult.Success)
                    {
                        messages.Add("当前项目：" + projectResult.Message);
                        succeeded |= projectResult.Success || projectResult.PartialSuccess;
                        failed |= !projectResult.Success;
                    }
                }
                catch (Exception ex)
                {
                    failed = true;
                    messages.Add("当前项目保存失败，无法确认保存结果，请再次点击保存。");
                    ReportStatusWindowException("当前项目设置保存失败", ex);
                }
                try
                {
                    var refreshPending = _settingsDraft.ApplyPendingFields != UPilotGeneralSettingsFields.None;
                    ApplyPendingUserSettings(refreshToken);
                    if (refreshPending)
                    {
                        messages.Add("GitHub 认证状态已刷新。");
                        succeeded = true;
                    }
                }
                catch (Exception ex)
                {
                    failed = true;
                    messages.Add("文件保存结果如上，但运行时设置刷新失败；再次点击保存可重试刷新。");
                    if (!(ex is UPilotGitHubConfigurationException))
                        Logger.ReportFailure("SETTINGS", "[UPilot] 运行时设置刷新失败。", new UPilotGitHubConfigurationException(ex));
                }
                if (messages.Count == 0)
                    messages.Add(requested == UPilotGeneralSettingsFields.None ? "没有需要保存的修改" : "设置已保存。");
                _settingsSaveResult = (failed && succeeded ? "部分设置已保存。\n" : "") + string.Join("\n", messages);
                _settingsSaveResultType = failed ? MessageType.Error : MessageType.Info;
            }
            catch (Exception ex)
            {
                _settingsSaveResult = string.Join("\n", messages) + "\n保存失败，无法确认保存结果，请再次点击保存。";
                _settingsSaveResultType = MessageType.Error;
                Logger.ReportFailure("SETTINGS", "[UPilot] 高级设置保存失败。", new UPilotGitHubConfigurationException(ex));
            }
            finally
            {
                _settingsSaving = false;
                if (this != null) Repaint();
            }
        }

        private void ApplyPendingUserSettings(Action refreshToken)
        {
            var pending = _settingsDraft.ApplyPendingFields;
            if ((pending & UPilotGeneralSettingsFields.GithubToken) != 0)
            {
                (refreshToken ?? UPilotGitHubConfiguration.TokenSaved)();
                _settingsDraft.ApplyPendingFields &= ~UPilotGeneralSettingsFields.GithubToken;
            }
        }

        private void DrawRuntimeSummary(McpServerStatus server)
        {
            using (new EditorGUILayout.VerticalScope(_styleBox))
            {
                EditorGUILayout.LabelField("运行配置", EditorStyles.boldLabel);
                var runtime = UPilotServerRuntimeService.Instance;
                EditorGUILayout.LabelField("运行方式", UPilotMainWindow.GetRuntimeSelectionModeLabel(runtime.GetConfiguredMode()));
                EditorGUILayout.LabelField("HTTP / WS", $"{UPilotBridge.Instance.HttpPort} / {UPilotBridge.Instance.WsPort}");
                var autoStart = UPilotBootstrap.IsEnabled && UPilotMcpServerManager.Instance.AutoStartEnabled;
                EditorGUILayout.LabelField("自动启动", autoStart ? "已开启" : "已关闭");
                if (GUILayout.Button("编辑运行与连接设置")) SelectRuntimeSettings();
            }
        }

        private void DrawOperationEvidence()
        {
            using (new EditorGUILayout.VerticalScope(_styleBox))
            {
                EditorGUILayout.LabelField("操作观察证据", EditorStyles.boldLabel);
                foreach (var observation in _guiUpmObservations)
                {
                    var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    var elapsed = observation.StartedAtUtcMs == 0 ? 0 : Math.Max(0, (observation.IsEnded ? observation.EndedAtUtcMs : now) - observation.StartedAtUtcMs);
                    var remaining = observation.Status == "observing" ? Math.Max(0, observation.DeadlineUtcMs - now) : 0;
                    EditorGUILayout.LabelField(observation.Kind + " · " + observation.Id, EditorStyles.wordWrappedMiniLabel);
                    EditorGUILayout.LabelField($"冻结参数：{observation.TimeoutSeconds}s / {observation.CheckIntervalMs}ms；{observation.Status}；已用 {elapsed / 1000d:F1}s；剩余 {remaining / 1000d:F1}s", EditorStyles.wordWrappedMiniLabel);
                    EditorGUILayout.LabelField("结束原因：" + observation.EndReason, EditorStyles.wordWrappedMiniLabel);
                }
                var manager = UPilotMcpServerManager.Instance;
                var lifecycle = manager.LifecycleSnapshot;
                var stop = manager.StopObservation;
                if (stop != null && lifecycle.Operation?.Id == stop.id)
                {
                    var operation = lifecycle.Operation;
                    var elapsed = Math.Max(0, (operation.Active ? lifecycle.CapturedAtMs : operation.EndedAtMs) - operation.StartedAtMs) / 1000d;
                    var budget = Math.Max(0, operation.DeadlineMs - operation.StartedAtMs) / 1000d;
                    EditorGUILayout.LabelField($"停止：{stop.id} · {operation.Origin} · {stop.status}", EditorStyles.wordWrappedMiniLabel);
                    EditorGUILayout.LabelField($"原始预算 {budget:F2}s；已用 {elapsed:F2}s；剩余 {lifecycle.RemainingMs / 1000d:F2}s", EditorStyles.wordWrappedMiniLabel);
                    EditorGUILayout.LabelField($"进程退出：{stop.processesExited}；端口释放：{stop.portsAvailable}；原因：{stop.reason}", EditorStyles.wordWrappedMiniLabel);
                }
            }
        }

        private void DrawLogsTab(UPilotBridge bridge, List<BridgeLogEntry> logs)
        {
            var tabMaxW = Mathf.Max(100f, position.width);
            using (new EditorGUILayout.VerticalScope(_styleBox, GUILayout.MaxWidth(tabMaxW)))
            {
                DrawLogToolbar(logs, bridge);

                float logHeight = Mathf.Clamp(position.height * 0.68f, 220f, 640f);
                _logScroll.x = 0f;

                var vBarW = GUI.skin.verticalScrollbar.fixedWidth > 0f
                    ? GUI.skin.verticalScrollbar.fixedWidth
                    : 15f;
                // 滚动区域内容宽度不得超过视口，否则会出现横向滚动条
                var scrollViewportW = Mathf.Max(80f, position.width - 28f - vBarW);
                var labelMaxW = Mathf.Max(60f, scrollViewportW - 28f);

                _logScroll = EditorGUILayout.BeginScrollView(
                    _logScroll,
                    false,
                    true,
                    GUIStyle.none,
                    GUI.skin.verticalScrollbar,
                    GUI.skin.scrollView,
                    GUILayout.Height(logHeight),
                    GUILayout.MaxWidth(tabMaxW));

                using (new EditorGUILayout.VerticalScope(GUILayout.MaxWidth(scrollViewportW)))
                {
                    foreach (var entry in logs)
                    {
                        if (!ShouldShowLogEntry(entry)) continue;

                        var fullText = BuildLogEntryDisplayText(entry);
                        var labelStyle = GetLogLabelStyle(entry);
                        var blockH = labelStyle.CalcHeight(new GUIContent(fullText), labelMaxW);
                        blockH = Mathf.Max(blockH, EditorGUIUtility.singleLineHeight * 2f);

                        using (new EditorGUILayout.VerticalScope(_styleLogCard))
                        {
                            EditorGUILayout.LabelField(
                                fullText,
                                labelStyle,
                                GUILayout.Width(labelMaxW),
                                GUILayout.MaxWidth(labelMaxW),
                                GUILayout.Height(blockH),
                                GUILayout.ExpandWidth(false));
                        }
                    }
                }

                EditorGUILayout.EndScrollView();

                if (_autoScroll && logs.Count > 0)
                    _logScroll = new Vector2(0, float.MaxValue);

                UPilotLogsTabDiagnostics.RecordLogsTab(position.width, scrollViewportW, labelMaxW, _logScroll);
                UPilotWindowDiagnostics.RecordSection("logScroll", labelMaxW, scrollViewportW);
            }
        }

        // ── Operation Log Tab ──────────────────────────────────────────────

        private void DrawOperationLogTab(List<OperationLogEntry> entries)
        {
            var tabMaxW = Mathf.Max(100f, position.width);
            using (new EditorGUILayout.VerticalScope(_styleBox, GUILayout.MaxWidth(tabMaxW)))
            {
                DrawOperationLogToolbar(entries);

                float logHeight = Mathf.Clamp(position.height * 0.72f, 240f, 800f);

                var vBarW = GUI.skin.verticalScrollbar.fixedWidth > 0f
                    ? GUI.skin.verticalScrollbar.fixedWidth
                    : 15f;
                var scrollViewportW = Mathf.Max(80f, position.width - 28f - vBarW);
                var labelMaxW = Mathf.Max(60f, scrollViewportW - 28f);

                _opLogScroll = EditorGUILayout.BeginScrollView(
                    _opLogScroll,
                    false,
                    true,
                    GUIStyle.none,
                    GUI.skin.verticalScrollbar,
                    GUI.skin.scrollView,
                    GUILayout.Height(logHeight),
                    GUILayout.MaxWidth(tabMaxW));

                using (new EditorGUILayout.VerticalScope(GUILayout.MaxWidth(scrollViewportW)))
                {
                    foreach (var entry in entries)
                    {
                        if (!ShouldShowOpEntry(entry)) continue;
                        DrawOperationLogCard(entry, labelMaxW);
                    }
                }

                EditorGUILayout.EndScrollView();

                if (_opAutoScroll && entries.Count > 0)
                    _opLogScroll = new Vector2(0, float.MaxValue);
            }
        }

        private void DrawOperationLogToolbar(List<OperationLogEntry> entries)
        {
            var tracker = UPilotOperationTracker.Instance;

            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.LabelField("操作日志", EditorStyles.boldLabel, GUILayout.Width(52));
                GUILayout.FlexibleSpace();

                var statsStyle = EditorStyles.miniLabel;
                var active = tracker.ActiveCount;
                var total  = tracker.TotalCount;
                var failed = tracker.FailedCount;
                var stuck  = tracker.StuckCount;

                var statsColor = (stuck > 0 || failed > 0) ? new Color(1f, 0.5f, 0.3f) : Color.white;
                var prevColor = GUI.color;
                GUI.color = statsColor;
                EditorGUILayout.LabelField(
                    $"活跃:{active}  总计:{total}  失败:{failed}  卡住:{stuck}",
                    statsStyle, GUILayout.Width(200));
                GUI.color = prevColor;
            }

            EditorGUILayout.Space(2);
            using (new EditorGUILayout.HorizontalScope())
            {
                _opFilterAll   = GUILayout.Toggle(_opFilterAll,   "全部",       EditorStyles.miniButtonLeft, GUILayout.Width(40));
                _opFilterFail  = GUILayout.Toggle(_opFilterFail,  "仅失败",     EditorStyles.miniButtonMid,  GUILayout.Width(44));
                _opFilterStuck = GUILayout.Toggle(_opFilterStuck, "仅卡住",     EditorStyles.miniButtonRight, GUILayout.Width(44));

                if (_opFilterFail || _opFilterStuck) _opFilterAll = false;
                if (!_opFilterFail && !_opFilterStuck) _opFilterAll = true;

                GUILayout.FlexibleSpace();

                if (GUILayout.Button("打开日志文件", EditorStyles.miniButton, GUILayout.Width(88)))
                {
                    RunStatusAction("打开操作日志失败", () =>
                    {
                        tracker.RevealLogFile();
                        if (File.Exists(Logger.LogFilePath)) ShowToast("已定位到 " + Logger.LogFilePath);
                    });
                }


                _opAutoScroll = GUILayout.Toggle(_opAutoScroll, "自动滚动", EditorStyles.miniButton, GUILayout.Width(60));

                if (GUILayout.Button("清除", EditorStyles.miniButton, GUILayout.Width(36)))
                {
                    RunStatusAction("清除操作日志失败", () =>
                    {
                        tracker.ClearEntries();
                        ShowToast("操作日志已清除");
                    });
                }
            }

            EditorGUILayout.Space(2);
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.FlexibleSpace();

                var prevColor = GUI.color;
                GUI.color = new Color(1f, 0.6f, 0.6f);
                if (GUILayout.Button("强制重启 Unity", EditorStyles.miniButton, GUILayout.Width(100)))
                {
                    if (EditorUtility.DisplayDialog("确认操作", "确定要强制关闭并重启当前 Unity 项目吗？\n未保存的更改将丢失！", "确定", "取消"))
                    {
                        RunStatusAction("强制重启 Unity 失败", UPilotEditorRestartService.ForceRestartUnityEditor);
                    }
                }
                GUI.color = prevColor;
            }
        }

        private bool ShouldShowOpEntry(OperationLogEntry entry)
        {
            if (_opFilterAll) return true;
            if (_opFilterFail && (entry.Phase == "failed" || entry.Phase == "agent_error" || entry.Phase == "critical")) return true;
            if (_opFilterStuck && entry.IsStuck) return true;
            if (_opFilterFail && entry.Phase == "disconnected") return true;
            return false;
        }

        private void DrawOperationLogCard(OperationLogEntry entry, float maxW)
        {
            var isError  = entry.Phase == "failed" || entry.Phase == "agent_error" || entry.Phase == "critical";
            var isStuck  = entry.IsStuck;
            var isSystem = entry.Phase == "system" || entry.Phase == "stopped" || entry.Phase == "disconnected";
            var isActive = !entry.CompletedAt.HasValue && entry.Phase != "agent_error" && !isSystem;

            var cardStyle = new GUIStyle(_styleLogCard);
            if (isError)
                cardStyle.normal.background = _texCardError;
            else if (isStuck)
                cardStyle.normal.background = _texCardStuck;
            else if (isActive)
                cardStyle.normal.background = _texCardActive;

            using (new EditorGUILayout.VerticalScope(cardStyle))
            {
                // Header line: time + description + elapsed/status
                using (new EditorGUILayout.HorizontalScope())
                {
                    var timeStr = UPilotRestartDiagnosticView.Time(new DateTimeOffset(entry.ReceivedAt).ToUnixTimeMilliseconds());
                    string statusIcon;
                    if (isError) statusIcon = "✗";
                    else if (isStuck) statusIcon = "⚠";
                    else if (isActive) statusIcon = "⏳";
                    else if (entry.Phase == "disconnected") statusIcon = "⚡";
                    else if (isSystem) statusIcon = "●";
                    else statusIcon = "✓";

                    var headerStyle = new GUIStyle(EditorStyles.boldLabel) { fontSize = 11 };
                    if (isError) headerStyle.normal.textColor = new Color(1f, 0.35f, 0.35f);
                    else if (isStuck) headerStyle.normal.textColor = new Color(1f, 0.78f, 0.15f);
                    else if (entry.Phase == "disconnected") headerStyle.normal.textColor = new Color(1f, 0.6f, 0.3f);
                    else if (isSystem) headerStyle.normal.textColor = new Color(0.5f, 0.8f, 1f);

                    EditorGUILayout.LabelField(
                        $"{statusIcon} {timeStr}  {entry.Description}",
                        headerStyle, GUILayout.MaxWidth(maxW * 0.65f));

                    GUILayout.FlexibleSpace();

                    if (entry.CompletedAt.HasValue)
                    {
                        EditorGUILayout.LabelField($"[{entry.ElapsedMs}ms]",
                            EditorStyles.miniLabel, GUILayout.Width(80));
                    }
                    else if (isActive)
                    {
                        var elapsed = (long)(DateTime.Now - entry.ReceivedAt).TotalMilliseconds;
                        EditorGUILayout.LabelField($"⏳ {elapsed / 1000.0:F1}s",
                            EditorStyles.miniLabel, GUILayout.Width(80));
                    }
                }

                // Command name + id
                EditorGUILayout.LabelField(
                    $"  cmd: {entry.CommandName}  id: {entry.CommandId}",
                    _styleInfo, GUILayout.MaxWidth(maxW));

                // Step records
                List<OperationStepRecord> steps;
                lock (entry.Steps) steps = new List<OperationStepRecord>(entry.Steps);

                foreach (var step in steps)
                {
                    var stepTime = UPilotRestartDiagnosticView.Time(new DateTimeOffset(step.Time).ToUnixTimeMilliseconds());
                    var stepText = step.Detail != null
                        ? $"  ├ {stepTime}  {step.Step} | {step.Detail}"
                        : $"  ├ {stepTime}  {step.Step}";

                    GUIStyle stepStyle;
                    if (step.Step.StartsWith("⚠") || step.Step.StartsWith("失败") || step.Step.Contains("Agent上报"))
                        stepStyle = step.Step.StartsWith("失败") ? _styleError : _styleWarn;
                    else
                        stepStyle = _styleInfo;

                    EditorGUILayout.LabelField(stepText, stepStyle, GUILayout.MaxWidth(maxW));
                }

                // Progress bar (if applicable)
                if (entry.Progress >= 0 && isActive)
                {
                    var rect = GUILayoutUtility.GetRect(0, 14, GUILayout.MaxWidth(maxW - 20));
                    EditorGUI.ProgressBar(rect, entry.Progress / 100f, $"{entry.Progress}%");
                }

                // Error info
                if (isError && !string.IsNullOrEmpty(entry.ErrorMessage))
                {
                    EditorGUILayout.LabelField(
                        $"  └ {entry.ErrorCode}: {entry.ErrorMessage}",
                        _styleError, GUILayout.MaxWidth(maxW));
                }
            }
        }

        private GUIStyle GetLogLabelStyle(BridgeLogEntry entry)
        {
            if (entry.Level == "warn") return _styleWarn;
            if (entry.Level == "error") return _styleError;
            return _styleInfo;
        }

        private static string BuildLogEntryDisplayText(BridgeLogEntry entry)
        {
            if (!entry.IsWireStructured)
                return "[" + UPilotRestartDiagnosticView.Time(new DateTimeOffset(entry.Time).ToUnixTimeMilliseconds()) + "] " + entry.Message;

            var tag = entry.WireDirection == "TX" ? "[send]" : "[recv]";
            var ts = entry.WireEnvelopeUnixMs > 0
                ? UPilotRestartDiagnosticView.Time(entry.WireEnvelopeUnixMs)
                : UPilotRestartDiagnosticView.Time(new DateTimeOffset(entry.Time).ToUnixTimeMilliseconds());
            var line1 =
                $"{tag}  {ts}  |  sessionId={entry.WireSessionId}  |  name={entry.WireName}  |  type={entry.WireType}  |  id={entry.WireId}";

            if (!entry.WireIsRaw)
                return line1 + Environment.NewLine + entry.WireDetail;

            var body = UPilotWireJson.StripEnvelopeForDisplay(entry.WireDetail);
            return line1 + Environment.NewLine + body;
        }

        private void DrawTopStatusOverview(BridgeStatus status, McpServerStatus mcpStatus)
        {
            var mcpHealthy = mcpStatus.IsRunning && mcpStatus.HttpPortListening && mcpStatus.WsPortListening;
            var lifecycle = _guiLifecycleSnapshot;
            var isReady = lifecycle?.IsReady == true;

            using (new EditorGUILayout.VerticalScope(_styleBox))
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    var dotColor = isReady ? Color.green : lifecycle?.State == LifecycleState.Faulted ? Color.red
                        : lifecycle == null || lifecycle.State == LifecycleState.Offline ? Color.gray : new Color(1f, 0.6f, 0f);

                    var prev = GUI.color;
                    GUI.color = dotColor;
                    GUILayout.Label("●", GUILayout.Width(18));
                    GUI.color = prev;

                    var stateText = isReady ? "服务已连接" : LifecycleStateLabel(lifecycle);
                    var unityText = status.IsAuthenticated ? "Unity 已连接" : status.IsWsOpen ? "Unity 待认证" : "Unity 未连接";
                    var mcpText = mcpHealthy ? "MCP 正常" : mcpStatus.IsRunning ? "MCP 异常" : "MCP 已停止";

                    EditorGUILayout.LabelField(
                        $"{stateText} · {unityText} · {mcpText}",
                        EditorStyles.miniBoldLabel);
                    GUILayout.FlexibleSpace();

                    if (GUILayout.Button("刷新", EditorStyles.miniButton, GUILayout.Width(48)))
                    {
                        UPilotMcpServerManager.Instance.InvalidateStatusCache();
                        RefreshAgentConfigSnapshot();
                        ShowToast("状态已刷新");
                    }
                }
                if (_guiUStatusView != null)
                {
                    EditorGUILayout.LabelField("UStatus：" + _guiUStatusView.Summary, _styleInfo);
                    if (_guiCompileTaskView != null)
                        EditorGUILayout.LabelField("编译任务：" + _guiCompileTaskView.Summary, _styleInfo);
                }
                if (!string.IsNullOrEmpty(_guiCompileTaskView?.EvidenceNotice))
                    EditorGUILayout.HelpBox(_guiCompileTaskView.EvidenceNotice, MessageType.Warning);
            }
        }

        internal static string LifecycleStateLabel(LifecycleSnapshot snapshot)
        {
            if (snapshot == null) return "状态未知";
            switch (snapshot.State)
            {
                case LifecycleState.Restoring: return "正在恢复状态";
                case LifecycleState.Offline: return "已停止";
                case LifecycleState.WaitingForEditor: return "等待编辑器恢复后连接";
                case LifecycleState.Preparing: return snapshot.Operation?.Kind == LifecycleOperationKind.Repair ? "正在检查修复条件" : "准备中";
                case LifecycleState.Stopping: return "正在停止";
                case LifecycleState.Launching: return "正在启动";
                case LifecycleState.Connecting: return "正在连接";
                case LifecycleState.Authenticating: return "正在认证";
                case LifecycleState.Synchronizing: return "正在同步";
                case LifecycleState.ApplyingUpdate: return "正在应用更新";
                case LifecycleState.WaitingForReload: return "等待更新重载";
                case LifecycleState.VerifyingUpdate: return "正在验证更新";
                case LifecycleState.Repairing: return "正在修复服务环境";
                case LifecycleState.CleaningUp: return "正在清理失败操作";
                case LifecycleState.Ready: return snapshot.IsReady ? "服务已连接" : "服务结果待确认";
                case LifecycleState.Faulted: return "服务故障";
                default: return "状态未知";
            }
        }

        private void DrawResponsiveStatusGrid(BridgeStatus status, McpServerStatus mcpStatus)
        {
            var (heartbeatText, heartbeatOk) = GetHeartbeatText(status);
            var mcpHealthy = mcpStatus.IsRunning && mcpStatus.HttpPortListening && mcpStatus.WsPortListening;
            DrawStatusGridRow(
                ("Unity 连接", status.IsWsOpen ? "已连接" : "未连接", status.IsWsOpen),
                ("MCP 服务", mcpHealthy ? "运行中" : mcpStatus.IsRunning ? "监听异常" : "已停止", mcpHealthy));
            DrawStatusGridRow(
                ("认证", status.IsAuthenticated ? "已完成" : "未完成", status.IsAuthenticated),
                ("Unity 状态", UStatusService.Describe(status.UnityStatus), UStatusService.IsIdle(status.UnityStatus)));
            DrawStatusGridRow(
                ("编译任务", _guiCompileTaskView?.Summary ?? "无", _guiCompileTaskView?.HasFailure != true &&
                    string.IsNullOrEmpty(_guiCompileTaskView?.EvidenceNotice)),
                ("播放模式", status.PlayModeState ?? "unknown", !UStatusService.IsBusy(status.UnityStatus)));
            DrawStatusGridRow(
                ("心跳", heartbeatText, heartbeatOk),
                ("Console 错误", status.LastErrorCount.ToString(), status.LastErrorCount == 0));
        }

        private void DrawStatusGridRow(
            (string label, string value, bool ok) left,
            (string label, string value, bool ok) right)
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                DrawStatusCell(left.label, left.value, left.ok);
                DrawStatusCell(right.label, right.value, right.ok);
            }
        }

        private void DrawStatusCell(string label, string value, bool ok)
        {
            var prev = GUI.color;
            GUI.color = ok
                ? new Color(0.2f, 0.75f, 0.3f, 0.14f)
                : new Color(0.95f, 0.45f, 0.2f, 0.16f);
            using (new EditorGUILayout.VerticalScope(GUI.skin.box, GUILayout.MinWidth(120)))
            {
                GUI.color = prev;
                using (new EditorGUILayout.HorizontalScope())
                {
                    GUILayout.Label(label, EditorStyles.miniBoldLabel);
                    GUILayout.FlexibleSpace();
                    GUILayout.Label(value, EditorStyles.miniLabel);
                }
            }
            GUI.color = prev;
        }

        private void DrawQuickStartSection(
            BridgeStatus status,
            McpServerStatus mcpStatus,
            AgentMcpConfigStatus[] configStatuses)
        {
            var configuredCount = CountConfiguredAgents(configStatuses);
            var total = configStatuses?.Length ?? 0;
            var mcpHealthy = mcpStatus.IsRunning && mcpStatus.HttpPortListening && mcpStatus.WsPortListening;
            using (new EditorGUILayout.VerticalScope(_styleBox))
            {
                EditorGUILayout.LabelField("快速开始", EditorStyles.boldLabel);
                DrawSetupStep("1", "首次设置", UPilotSetupState.IsCompleted, UPilotSetupState.IsCompleted ? "已完成" : "等待一键配置");
                DrawSetupStep("2", "MCP 服务", mcpHealthy, mcpHealthy ? "运行中" : mcpStatus.IsRunning ? "监听异常" : "尚未启动");
                DrawSetupStep("3", "Unity 桥接器", status.IsAuthenticated, status.IsAuthenticated ? "已连接并认证" : status.IsStarted ? "等待连接" : "尚未启动");
                DrawSetupStep(
                    "4",
                    "Agent 配置",
                    total > 0 && configuredCount == total,
                    total > 0 ? UPilotAgentSetup.RegistrationSummary(configStatuses) : "检查中");
                DrawSetupStep("5", "Agent 连接", mcpStatus.HttpClientCount > 0, mcpStatus.HttpClientCount > 0 ? $"已连接 {mcpStatus.HttpClientCount} 个" : "等待 Agent 客户端连接");

                EditorGUILayout.Space(4);
                if (!UPilotSetupState.IsCompleted)
                {
                    if (GUILayout.Button("打开一键配置", GUILayout.Height(24)))
                        UPilotMainWindow.OpenSetup();
                }
                else
                {
                    DrawAgentQuickActions();
                }
            }
        }

        private void DrawSetupStep(string number, string label, bool complete, string detail)
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.Label(number + ".", EditorStyles.miniBoldLabel, GUILayout.Width(18));
                var prev = GUI.color;
                GUI.color = complete ? Color.green : new Color(1f, 0.65f, 0.2f);
                GUILayout.Label(complete ? "✓" : "•", EditorStyles.boldLabel, GUILayout.Width(18));
                GUI.color = prev;
                GUILayout.Label(label, GUILayout.Width(82));
                GUILayout.Label(detail, EditorStyles.miniLabel);
            }
        }

        private void DrawAgentQuickActions()
        {
            EditorGUILayout.LabelField("配置 Agent", EditorStyles.miniBoldLabel);
            if (position.width < 500f)
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    DrawAgentConfigButton("Codex", "Codex", () => UPilotAgentSetup.WriteCodexMcpConfig());
                    DrawAgentConfigButton("Claude", "Claude Code", () => UPilotAgentSetup.WriteClaudeCodeMcpConfig());
                }
                using (new EditorGUILayout.HorizontalScope())
                {
                    DrawAgentConfigButton("Cursor", "Cursor", () => UPilotAgentSetup.WriteCursorMcpConfig());
                    DrawAgentConfigButton("OpenCode", "OpenCode", () => UPilotAgentSetup.WriteOpenCodeMcpConfig());
                }
                using (new EditorGUILayout.HorizontalScope())
                {
                    if (GUILayout.Button("写入规则", GUILayout.Height(22)))
                    {
                        Logger.Log("SETTINGS", "[UPilot] Agent rules:\n" + UPilotAgentSetup.WriteAgentRules(overwriteExisting: false));
                        ShowToast("Agent 规则已检查/写入");
                    }
                }
            }
            else
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    DrawAgentConfigButton("Codex", "Codex", () => UPilotAgentSetup.WriteCodexMcpConfig());
                    DrawAgentConfigButton("Claude", "Claude Code", () => UPilotAgentSetup.WriteClaudeCodeMcpConfig());
                    DrawAgentConfigButton("Cursor", "Cursor", () => UPilotAgentSetup.WriteCursorMcpConfig());
                    DrawAgentConfigButton("OpenCode", "OpenCode", () => UPilotAgentSetup.WriteOpenCodeMcpConfig());
                    if (GUILayout.Button("写入规则", GUILayout.Height(22)))
                    {
                        Logger.Log("SETTINGS", "[UPilot] Agent rules:\n" + UPilotAgentSetup.WriteAgentRules(overwriteExisting: false));
                        ShowToast("Agent 规则已检查/写入");
                    }
                }
            }
        }

        private void DrawAgentConfigButton(string label, string clientName, Func<string> configure)
        {
            if (!GUILayout.Button(label, GUILayout.Height(22)))
                return;

            HandleAgentConfigResult(label, configure());
        }

        private static int CountConfiguredAgents(AgentMcpConfigStatus[] statuses)
        {
            var count = 0;
            if (statuses == null) return count;
            foreach (var status in statuses)
            {
                if (status.IsConfigured)
                    count++;
            }
            return count;
        }

        private void RefreshAgentConfigSnapshot()
        {
            _guiAgentConfigSnapshot = UPilotAgentSetup.GetMcpConfigStatuses();
        }

        private void DrawIssueGuidanceSection(
            UPilotBridge bridge,
            BridgeStatus status,
            McpServerStatus mcpStatus)
        {
            var manager = UPilotMcpServerManager.Instance;
            var pythonEntryValid = manager.IsPythonEntryValid(out var pythonEntryPath);
            var portsKnown = manager.HasCurrentPortObservation(mcpStatus);
            var partialListeners = portsKnown && mcpStatus.IsRunning &&
                                   (!mcpStatus.HttpPortListening || !mcpStatus.WsPortListening);
            var suspectedPortConflict = portsKnown && mcpStatus.IsRunning &&
                                        !mcpStatus.ProcessId.HasValue &&
                                        (mcpStatus.HttpPortListening || mcpStatus.WsPortListening);
            var authenticationFailed = !string.IsNullOrEmpty(status.AuthenticationError) ||
                                       (status.IsWsOpen && !status.IsAuthenticated);
            var bridgeDisconnected = portsKnown && status.IsStarted &&
                                     mcpStatus.WsPortListening &&
                                     !status.IsWsOpen;

            using (new EditorGUILayout.VerticalScope(_styleBox))
            {
                EditorGUILayout.LabelField("运行检查", EditorStyles.boldLabel);

                var issueCount = 0;
                if (UPilotServerRuntimeService.Instance.GetConfiguredMode() == UPilotServerRuntimeMode.Python && !pythonEntryValid)
                {
                    issueCount++;
                    DrawGuidanceItem(
                        "Python 入口无效",
                        string.IsNullOrEmpty(pythonEntryPath) ? "未找到 MCP 服务启动脚本。" : pythonEntryPath,
                        "自动修复入口",
                        RepairPythonEntry);
                }

                if (suspectedPortConflict)
                {
                    issueCount++;
                    DrawGuidanceItem(
                        "端口可能被其他进程占用",
                        $"HTTP {manager.HttpPort} 或 WS {manager.WsPort} 已监听，但没有识别到 UPilot MCP 进程。",
                        "硬重启 UPilot",
                        RequestHardRestart);
                }
                else if (partialListeners)
                {
                    issueCount++;
                    DrawGuidanceItem(
                        "MCP 服务监听不完整",
                        $"HTTP：{UPilotMainWindow.GetListeningStateLabel(portsKnown, mcpStatus.HttpPortListening)}；WS：{UPilotMainWindow.GetListeningStateLabel(portsKnown, mcpStatus.WsPortListening)}。",
                        "硬重启 UPilot",
                        RequestHardRestart);
                }

                if (authenticationFailed)
                {
                    issueCount++;
                    DrawGuidanceItem(
                        "Unity 认证未完成",
                        string.IsNullOrEmpty(status.AuthenticationError)
                            ? "MCP 服务与 Unity 尚未完成会话认证。" : status.AuthenticationError,
                        "硬重启 UPilot",
                        RequestHardRestart);
                }
                else if (bridgeDisconnected)
                {
                    issueCount++;
                    DrawGuidanceItem(
                        "Unity 桥接器未连接",
                        "MCP 服务正在监听，但 Unity WebSocket 尚未连接。",
                        "硬重启 UPilot",
                        RequestHardRestart);
                }

                if (issueCount == 0)
                {
                    EditorGUILayout.LabelField(
                        mcpStatus.IsRunning || status.IsStarted
                            ? "✓ 未发现需要处理的连接异常"
                            : "服务当前已停止，可使用上方按钮启动。",
                        EditorStyles.miniLabel);
                }
            }
        }

        private void DrawGuidanceItem(string title, string detail, string actionLabel, Action action)
        {
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                EditorGUILayout.LabelField(title, EditorStyles.miniBoldLabel);
                EditorGUILayout.LabelField(detail, _styleInfo);
                if (GUILayout.Button(actionLabel, GUILayout.Height(22)))
                    RunStatusAction(actionLabel + "失败", action);
            }
        }

        private void RequestHardRestart() => RequestHardRestart(emergency: false);

        private async void RequestHardRestart(bool emergency)
        {
            try
            {
                var restart = UPilotQuickStart.RestartAsync(emergency);
                if (!restart.IsCompleted) ShowToast("UPilot 正在硬重启…");
                var message = await restart;
                if (this != null) ShowToast(message, MessageType.Info, 5);
            }
            catch (OperationCanceledException)
            {
                if (this != null) ShowToast("硬重启已取消，请查看原服务操作。", MessageType.Info, 5);
            }
            catch (Exception ex)
            {
                ReportStatusWindowException("UPilot 硬重启失败", ex);
                if (this != null) ShowExceptionToast("UPilot 硬重启失败", ex);
            }
        }

        private void RepairPythonEntry()
        {
            var manager = UPilotMcpServerManager.Instance;
            manager.PreparePythonEntryForRepair();

            ShowToast(
                manager.IsPythonEntryValid(out var path)
                    ? "Python 入口已修复：" + path
                    : "未能自动找到 Python 入口，请在设置 > 项目设置 > 服务与连接中选择。",
                manager.IsPythonEntryValid(out _) ? MessageType.Info : MessageType.Error,
                4d);
        }

        private void DrawOverviewRuntimeSection(BridgeStatus status)
        {
            using (new EditorGUILayout.VerticalScope(_styleBox))
            {
                EditorGUILayout.LabelField("运行状态", EditorStyles.boldLabel);
                var playMode = string.IsNullOrEmpty(status.PlayModeState) || status.PlayModeState == "edit"
                    ? "编辑模式"
                    : status.PlayModeState;
                DrawRow("Unity 模式", playMode, true);
                var workspace = NormalizeMcpWorkspacePathForUi(status.McpWorkspaceAbsolutePath);
                DrawRow("工作区", string.IsNullOrEmpty(workspace) ? "—" : workspace, status.IsAuthenticated);

                EditorGUILayout.Space(2);
                if (GUILayout.Button("查看连接详情", GUILayout.Height(22)))
                {
                    _activeTab = 2;
                    _showConnectionDetails = true;
                }
            }
        }

        private void DrawToastIfAny()
        {
            if (!string.IsNullOrEmpty(_guiToastMessage))
                EditorGUILayout.HelpBox(_guiToastMessage, _guiToastType);
        }

        private void ShowToast(string message, MessageType type = MessageType.Info, double seconds = 2.6)
        {
            _toastMessage = message;
            _toastType = type;
            _toastExpireAt = EditorApplication.timeSinceStartup + seconds;
        }

        private void ShowExceptionToast(string context, Exception ex)
        {
            try
            {
                ShowToast(context + "：" + ex.Message, MessageType.Error, 8d);
            }
            catch (Exception toastEx)
            {
                Logger.ReportFailure("SETTINGS", "[UPilot] 高级设置错误提示失败：" + toastEx.Message, toastEx);
            }
        }

        private void RunStatusAction(string context, Action action)
        {
            try
            {
                action?.Invoke();
            }
            catch (Exception ex) when (!UPilotMainWindow.IsExitGUIException(ex))
            {
                ReportStatusWindowException(context, ex);
                ShowExceptionToast(context, ex);
            }
        }

        private static void ReportStatusWindowException(string context, Exception ex)
        {
            Logger.ReportFailure("SETTINGS", "[UPilot] " + context + "：" + ex.Message, ex);
        }

        private static void LogStatusProbeErrorOnce(ref bool logged, string context, Exception ex)
        {
            if (logged)
                return;

            logged = true;
            Logger.ReportFailure("SETTINGS", "[UPilot] " + context + "：" + ex.Message, ex);
        }

        internal static void DrawExceptionFallback(string context, Exception ex, Rect bounds)
        {
            try
            {
                // A failed draw has no matching GUILayout entries for an error message.
                if (Event.current.type != EventType.Repaint) return;
                var rect = new Rect(bounds.x + 8f, bounds.y + 8f,
                    Mathf.Max(1f, bounds.width - 16f), Mathf.Min(80f, Mathf.Max(1f, bounds.height - 16f)));
                EditorGUI.HelpBox(rect, context + "：" + ex.Message, MessageType.Error);
            }
            catch (Exception fallbackEx) when (!UPilotMainWindow.IsExitGUIException(fallbackEx))
            {
                Logger.ReportFailure("SETTINGS", "[UPilot] 高级设置错误提示绘制失败：" + fallbackEx.Message, fallbackEx);
            }
        }

        private void DrawServiceSection(UPilotBridge bridge, BridgeStatus status, McpServerStatus mcpStatus, bool diagRunning)
        {
            var manager = UPilotMcpServerManager.Instance;
            var ready = _guiLifecycleSnapshot?.IsReady == true;
            var active = mcpStatus.IsRunning || status.IsStarted;
            var serviceStartBlocked = UPilotUpdateService.Instance.IsServiceStartBlocked;

            using (new EditorGUILayout.VerticalScope(_styleBox))
            {
                EditorGUILayout.LabelField("UPilot 服务", EditorStyles.boldLabel);

                EditorGUILayout.Space(4);
                if (serviceStartBlocked)
                    EditorGUILayout.HelpBox(UPilotUpdateService.ServicePausedForUpdateMessage, MessageType.Info);

                if (_guiManualRestartInProgress)
                {
                    using (new EditorGUI.DisabledScope(true))
                        GUILayout.Button("硬重启中…", GUILayout.Height(28));
                }
                else if (!active)
                {
                    using (new EditorGUI.DisabledScope(serviceStartBlocked))
                    {
                        if (GUILayout.Button("启动 UPilot", GUILayout.Height(28)))
                        {
                            RunStatusAction("启动 UPilot 失败", () =>
                            {
                                UPilotQuickStart.Start();
                                ShowToast("UPilot 启动中…");
                            });
                        }
                    }
                }
                else
                {
                    var buttonRow = EditorGUILayout.GetControlRect(false, 28f);
                    const float buttonGap = 4f;
                    var primaryWidth = (buttonRow.width - buttonGap) * (2f / 3f);
                    var primaryRect = new Rect(buttonRow.x, buttonRow.y, primaryWidth, buttonRow.height);
                    var stopRect = new Rect(primaryRect.xMax + buttonGap, buttonRow.y, buttonRow.xMax - primaryRect.xMax - buttonGap, buttonRow.height);
                    using (new EditorGUI.DisabledScope(serviceStartBlocked))
                    {
                        if (GUI.Button(primaryRect, new GUIContent("硬重启 UPilot", "重启 Server 和 Bridge，可能中断在途任务。")))
                            RequestHardRestart();
                    }

                    using (new EditorGUI.DisabledScope(status.IsCompiling && mcpStatus.IsRunning))
                    {
                        var previousBackground = GUI.backgroundColor;
                        GUI.backgroundColor = new Color(0.9f, 0.28f, 0.24f);
                        var stopClicked = GUI.Button(stopRect, "停止");
                        GUI.backgroundColor = previousBackground;

                        if (stopClicked && EditorUtility.DisplayDialog(
                                "停止 UPilot？",
                                "停止后 Agent 将暂时无法操作 Unity。",
                                "停止 UPilot",
                                "取消"))
                        {
                            RunStatusAction("停止 UPilot 失败", () =>
                            {
                                UPilotQuickStart.Stop();
                                ShowToast("UPilot 正在停止…", MessageType.Warning);
                            });
                        }
                    }

                    if (status.IsCompiling && mcpStatus.IsRunning)
                        EditorGUILayout.LabelField("Unity 编译中，停止操作暂不可用。", EditorStyles.miniLabel);
                }

                EditorGUILayout.Space(4);
                _showServiceDangerousOperations = EditorGUILayout.Foldout(
                    _showServiceDangerousOperations,
                    "危险操作",
                    true,
                    EditorStyles.foldoutHeader);
                if (_showServiceDangerousOperations)
                {
                    EditorGUILayout.HelpBox(
                        "仅在普通停止无效、残留进程持续占用端口时结束进程。",
                        MessageType.Warning);
                    using (new EditorGUI.DisabledScope(diagRunning))
                    {
                        var prev = GUI.backgroundColor;
                        GUI.backgroundColor = new Color(1f, 0.45f, 0.45f);
                        if (GUILayout.Button("查看全部UPilot MCP服务器进程列表", GUILayout.Height(24)))
                        {
                            RunStatusAction("打开 MCP 进程列表失败", UPilotServerProcessWindow.Open);
                        }
                        GUI.backgroundColor = prev;
                    }
                }
            }
        }

        private static string GetServiceSummary(BridgeStatus status, McpServerStatus mcpStatus)
        {
            var mcpHealthy = mcpStatus.IsRunning && mcpStatus.HttpPortListening && mcpStatus.WsPortListening;
            if (mcpHealthy && status.IsWsOpen && status.IsAuthenticated)
                return "Agent 可以操作 Unity";
            if (!mcpStatus.IsRunning && !status.IsStarted)
                return "服务当前已停止";
            if (mcpStatus.IsRunning && !mcpHealthy)
                return "服务监听异常";
            if (status.IsWsOpen && !status.IsAuthenticated)
                return "等待 Unity 认证";
            return "正在建立连接";
        }

        private void DrawUnsavedScenePolicySection()
        {
            var current = UPilotSafetyConfig.NormalizeUnsavedScenePolicy(_settingsDraft.UnsavedScenePolicy);
            var values = new[]
            {
                UPilotSafetyConfig.UnsavedScenePolicyBlock,
                UPilotSafetyConfig.UnsavedScenePolicyAutoSave,
                UPilotSafetyConfig.UnsavedScenePolicyIgnore,
            };
            var labels = new[] { "阻止", "自动保存后继续", "忽略修改后继续" };
            var index = Array.IndexOf(values, current);
            if (index < 0)
                index = 0;

            using (new EditorGUILayout.VerticalScope())
            {
                EditorGUILayout.LabelField("测试与场景（当前用户全部项目共享）", EditorStyles.miniBoldLabel);
                GUI.SetNextControlName("未保存场景统一策略");
                EditorGUI.BeginChangeCheck();
                var selected = EditorGUILayout.Popup("未保存场景统一策略", index, labels);
                if (EditorGUI.EndChangeCheck()) _settingsDraft.UnsavedScenePolicy = current = values[selected];
                FocusValidationField("未保存场景统一策略");
                EditorGUILayout.LabelField("点击保存设置后生效；自动保存或忽略修改还需在下方 Agent 授权中开启“执行已选未保存场景策略”。已接纳任务保留原策略。", EditorStyles.wordWrappedMiniLabel);

                if (current == UPilotSafetyConfig.UnsavedScenePolicyAutoSave)
                {
                    EditorGUILayout.HelpBox(
                        "保存已有路径的脏场景；未命名场景保存为 Assets/UPilotAutoSave_<编号>.unity，绝不覆盖现有文件。",
                        MessageType.Info);
                }
                else if (current == UPilotSafetyConfig.UnsavedScenePolicyIgnore)
                {
                    EditorGUILayout.HelpBox(
                        "运行前会丢弃修改：已有路径场景从磁盘重载，未命名场景关闭而不保存。此操作不可恢复。",
                        MessageType.Warning);
                }
                else
                {
                    EditorGUILayout.HelpBox(
                        "发现未保存场景时阻止测试或验收，并返回场景列表供确认。这是统一默认策略。",
                        MessageType.Info);
                }
            }
        }

        private void DrawMaintenanceEvidence()
        {
            using (new EditorGUILayout.VerticalScope(_styleBox))
            {
                EditorGUILayout.LabelField("最近服务维护", EditorStyles.boldLabel);
                try
                {
                    UPilotServiceMaintenance.RequireValidProjectConfiguration();
                    var record = UPilotServiceMaintenance.Current;
                    if (record != null)
                    {
                        EditorGUILayout.LabelField("最近维护", record.maintenanceId, EditorStyles.miniLabel);
                        EditorGUILayout.LabelField("状态", record.status + " / " + record.phase);
                        EditorGUILayout.LabelField("活动队列重置", record.queueReset ? "已完成（不代表底层同步代码已停止）" : "尚未完成或存在错误");
                        if (!string.IsNullOrEmpty(record.queueResetError))
                            EditorGUILayout.HelpBox("队列重置：" + record.queueResetError, MessageType.Warning);
                        if (record.Active)
                        {
                            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                            EditorGUILayout.HelpBox("正在验证：" + record.phase +
                                $"；已耗时 {Math.Max(0, now - record.acceptedAtUtcMs) / 1000} 秒 / 剩余 {Math.Max(0, record.deadlineAtUtcMs - now) / 1000} 秒；" +
                                $"探测 {record.healthProbeCount} 次；最近错误：{record.healthProbeError}", MessageType.Info);
                        }
                        if (!string.IsNullOrEmpty(record.error))
                            EditorGUILayout.HelpBox(record.errorCode + ": " + record.error, MessageType.Warning);
                    }
                    if (!string.IsNullOrEmpty(UPilotServiceMaintenance.StorageError))
                        EditorGUILayout.HelpBox(UPilotServiceMaintenance.StorageError, MessageType.Error);
                    Logger.CloseDiagnostics("settings-maintenance-evidence");
                }
                catch (Exception ex)
                {
                    Logger.ReportFailure("Settings", "读取服务维护证据失败", ex, scope: "settings-maintenance-evidence");
                    EditorGUILayout.HelpBox(ex.Message, MessageType.Error);
                }
            }
        }

        private void DrawQueueOperations()
        {
            using (new EditorGUILayout.VerticalScope(_styleBox))
            {
                EditorGUILayout.LabelField("任务操作", EditorStyles.boldLabel);
                if (GUILayout.Button("查看当前任务队列")) UPilotQueueWindow.Open();
                if (GUILayout.Button("软停止全部任务…")) UPilotQueueCleanupWindow.Open();
                using (new EditorGUI.DisabledScope(_guiManualRestartInProgress ||
                    UPilotServiceMaintenance.IsActive || UPilotMcpServerManager.Instance.IsServiceTransitionActive))
                    if (GUILayout.Button("硬停止全部任务并重启 UPilot…") && EditorUtility.DisplayDialog(
                        "硬停止当前项目全部任务", "影响当前项目所有聊天的任务；跳过软收尾，清空活动队列并重启 Server/Bridge。旧任务不恢复，历史产物不删除。不重启 Unity，也不能强行中断已进入 Unity 主线程的同步代码。", "硬停止并重启", "取消"))
                        RequestHardRestart(emergency: true);
            }
        }

        private void DrawAutomationAuthorizationSection()
        {
            var authorization = _settingsDraft.AgentAuthorization ??= UPilotAutomationAuthorizationConfig.CreateDefault();
            using (new EditorGUILayout.VerticalScope(_styleBox))
            {
                EditorGUILayout.LabelField("Agent 授权（当前用户全部项目共享）", EditorStyles.boldLabel);
                GUI.SetNextControlName("Agent 授权");
                _settingsDraft.AiQueueCleanupAllowed = EditorGUILayout.ToggleLeft("允许 AI 清理当前连接项目的队列占用", _settingsDraft.AiQueueCleanupAllowed);
                FocusValidationField("Agent 授权");
                EditorGUILayout.HelpBox("独立持续授权，默认开启。AI 可精确取消或停止当前连接项目的任务，任务可以来自其他聊天；保留日志产物。下方全选仅控制自动处置权限。所有修改点击保存设置后生效。", MessageType.Info);
                EditorGUILayout.Space(4);
                bool full = UPilotAutomationAuthorizationCatalog.IsFull(authorization);
                bool any = (authorization.automationAuthorizationScopes ?? Array.Empty<string>()).Length > 0;
                EditorGUI.showMixedValue = any && !full;
                bool selected = EditorGUILayout.ToggleLeft("完全授权所有已列项目", full);
                EditorGUI.showMixedValue = false;
                if (selected != full)
                    UPilotAutomationAuthorizationCatalog.SetAll(authorization, selected);
                using (new EditorGUILayout.HorizontalScope())
                {
                    if (GUILayout.Button("清空自动处置授权")) UPilotAutomationAuthorizationCatalog.SetAll(authorization, false);
                    if (GUILayout.Button("恢复授权默认值"))
                    {
                        _settingsDraft.AiQueueCleanupAllowed = true;
                        _settingsDraft.AgentAuthorization = authorization = UPilotAutomationAuthorizationConfig.CreateDefault();
                    }
                }
                EditorGUILayout.HelpBox("使用 UPilot 即默认持续授权全部已建模操作；未保存选择时使用完整当前权限目录，已保存的选择保持不变。全选仅覆盖保存时的目录。项目写入、队列清理和 AI 服务维护也默认开启。每次操作仍绑定当前项目的精确目标，并保留预览与确认令牌校验，无需逐次人工批准。", MessageType.Info);
                foreach (var scope in UPilotAutomationAuthorizationCatalog.All)
                {
                    bool enabled = UPilotAutomationAuthorizationCatalog.Has(authorization, scope.key);
                    bool updated = EditorGUILayout.ToggleLeft(scope.label, enabled);
                    if (updated != enabled)
                        UPilotAutomationAuthorizationCatalog.SetScope(authorization, scope.key, updated);
                    EditorGUILayout.LabelField($"  风险：{scope.risk}  目标：{scope.targetRequirement}", EditorStyles.miniLabel);
                }
            }
        }

        private void DrawProcessEvidence(McpServerStatus mcpStatus)
        {
            using (new EditorGUILayout.VerticalScope(_styleBox))
            {
                EditorGUILayout.LabelField("进程与监听证据", EditorStyles.boldLabel);
                var manager = UPilotMcpServerManager.Instance;
                var launch = manager.LaunchIdentity;
                if (launch != null)
                    EditorGUILayout.LabelField($"启动 PID（记录）={(launch.launcherPid > 0 ? launch.launcherPid.ToString() : "未提供")}；" +
                        $"服务 PID（诊断）={(mcpStatus.ProcessId.GetValueOrDefault() > 0 ? mcpStatus.ProcessId.Value.ToString() : "未提供")}", EditorStyles.wordWrappedMiniLabel);
                var portsKnown = manager.HasCurrentPortObservation(mcpStatus);
                DrawRow("HTTP", $"{manager.HttpPort} · {UPilotMainWindow.GetListeningStateLabel(portsKnown, mcpStatus.HttpPortListening)}", !portsKnown || mcpStatus.HttpPortListening);
                DrawRow("WS", $"{manager.WsPort} · {UPilotMainWindow.GetListeningStateLabel(portsKnown, mcpStatus.WsPortListening)}", !portsKnown || mcpStatus.WsPortListening);
                DrawRow("客户端", $"Unity {mcpStatus.WsClientCount} · Agent {mcpStatus.HttpClientCount}", true);
                if (!string.IsNullOrEmpty(mcpStatus.ProcessCommandLine))
                    EditorGUILayout.LabelField("进程命令：" + mcpStatus.ProcessCommandLine, EditorStyles.wordWrappedMiniLabel);
            }
        }

        // ── Connection status ─────────────────────────────────────────────────

        private void DrawConnectionSection(BridgeStatus status)
        {
            InitStyles();
            // var prevVs = EditorGUIUtility.standardVerticalSpacing;
            // EditorGUIUtility.standardVerticalSpacing = 2f;
            try
            {
                using (new EditorGUILayout.VerticalScope(_styleBoxConnection))
                {
                    _showConnectionDetails = EditorGUILayout.Foldout(
                        _showConnectionDetails,
                        "连接详情",
                        true,
                        EditorStyles.foldoutHeader);
                    if (!_showConnectionDetails)
                    {
                        EditorGUILayout.LabelField(
                            status.IsAuthenticated ? "Unity 与 MCP 已建立认证连接" : "尚未建立完整连接",
                            EditorStyles.miniLabel);
                        return;
                    }

                    {
                        var pathUi = NormalizeMcpWorkspacePathForUi(status.McpWorkspaceAbsolutePath);
                        if (status.IsAuthenticated && !string.IsNullOrEmpty(pathUi))
                            DrawMcpWorkspaceRow("MCP 工作区", pathUi, true);
                        else
                            DrawRow("MCP 工作区", "—", false);
                    }
                    DrawRow("Session ID", string.IsNullOrEmpty(status.SessionId) ? "—" : status.SessionId, true);
                    {
                        string mcpVal;
                        bool mcpOk;
                        if (status.IsAuthenticated)
                        {
                            var ep = $"ws://{status.McpServerHost}:{status.McpServerPort}";
                            mcpVal = string.IsNullOrEmpty(status.McpLabel) ? ep : $"{status.McpLabel}  ·  {ep}";
                            mcpOk = true;
                        }
                        else
                        {
                            mcpVal = "—";
                            mcpOk = false;
                        }
                        DrawRow("MCP 服务", mcpVal, mcpOk);
                    }

                    // Show Bridge actual WS endpoint for diagnostics
                    var bridge = UPilotBridge.Instance;
                    DrawRow("Unity WS 地址", $"ws://{bridge.WsHost}:{bridge.WsPort}", !status.IsStarted || status.IsWsOpen);
                }
            }
            finally
            {
                // EditorGUIUtility.standardVerticalSpacing = prevVs;
            }
        }

        private void DrawAgentSetupSection(AgentMcpConfigStatus[] statuses)
        {
            using (new EditorGUILayout.VerticalScope(_styleBox))
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    EditorGUILayout.LabelField("Agent", EditorStyles.boldLabel);
                    GUILayout.FlexibleSpace();
                    if (GUILayout.Button("刷新", EditorStyles.miniButton, GUILayout.Width(48)))
                    {
                        RunStatusAction("刷新 Agent 配置状态失败", () =>
                        {
                            RefreshAgentConfigSnapshot();
                            ShowToast("Agent 配置状态已刷新");
                        });
                    }
                }

                DrawProjectWriteAccessSection();
                EditorGUILayout.Space(4);

                using (new EditorGUILayout.HorizontalScope())
                {
                    EditorGUILayout.LabelField("MCP 地址：" + UPilotAgentSetup.McpUrl, EditorStyles.miniLabel);
                    GUILayout.FlexibleSpace();
                    if (GUILayout.Button("复制", EditorStyles.miniButton, GUILayout.Width(44)))
                    {
                        RunStatusAction("复制 MCP 地址失败", () =>
                        {
                            GUIUtility.systemCopyBuffer = UPilotAgentSetup.McpUrl;
                            ShowToast("MCP 地址已复制");
                        });
                    }
                }
                EditorGUILayout.Space(3);

                if (statuses != null)
                {
                    foreach (var configStatus in statuses)
                        DrawAgentConfigStatusRow(configStatus);
                }

                EditorGUILayout.Space(4);
                _showAgentOtherActions = EditorGUILayout.Foldout(
                    _showAgentOtherActions,
                    "其他操作",
                    true,
                    EditorStyles.foldoutHeader);
                if (_showAgentOtherActions && GUILayout.Button("检查并写入 Agent 识别规则", GUILayout.Height(22)))
                {
                    Logger.Log("SETTINGS", "[UPilot] Agent rules:\n" + UPilotAgentSetup.WriteAgentRules(overwriteExisting: false));
                    ShowToast("Agent 识别规则已检查/写入");
                }
            }
        }

        private void DrawProjectWriteAccessSection()
        {
            UPilotWriteAccessUi.DrawDetailedControl();
        }

        private void DrawAgentConfigStatusRow(AgentMcpConfigStatus status)
        {
            using (new EditorGUILayout.HorizontalScope(EditorStyles.helpBox))
            {
                var prev = GUI.color;
                GUI.color = status.IsConfigured ? Color.green : new Color(1f, 0.65f, 0.2f);
                GUILayout.Label(
                    status.IsConfigured ? "✓" : "!",
                    EditorStyles.boldLabel,
                    GUILayout.Width(18));
                GUI.color = prev;

                using (new EditorGUILayout.VerticalScope())
                {
                    EditorGUILayout.LabelField(status.ClientName, EditorStyles.miniBoldLabel);
                    EditorGUILayout.LabelField(
                        new GUIContent(status.StateText, status.ConfigPath +
                            (string.IsNullOrEmpty(status.ErrorMessage) ? "" : "\n" + status.ErrorMessage)),
                        EditorStyles.miniLabel);
                }

                if (status.IsConfigured)
                {
                    EditorGUILayout.LabelField("正常", EditorStyles.miniLabel, GUILayout.Width(42));
                }
                else
                {
                    if (GUILayout.Button("重新配置", GUILayout.Width(72), GUILayout.Height(22)))
                        RunStatusAction(status.ClientName + " MCP 配置处理失败", () => ConfigureAgentClient(status.ClientName));
                }
            }
        }

        private void ConfigureAgentClient(string clientName)
        {
            try
            {
                HandleAgentConfigResult(clientName, UPilotAgentSetup.WriteAgentMcpConfig(clientName));
            }
            catch (Exception ex)
            {
                ReportStatusWindowException(clientName + " MCP 配置处理失败", ex);
                ShowExceptionToast(clientName + " MCP 配置处理失败", ex);
            }
        }

        private void HandleAgentConfigResult(string clientName, string result)
        {
            Logger.Log("SETTINGS", $"[UPilot] {clientName} MCP config:\n" + result);
            RefreshAgentConfigSnapshot();
            ShowToast($"{clientName} MCP 配置已处理");
        }

        // ── Diagnostics ───────────────────────────────────────────────────────

        private void DrawRestartDiagnostics()
        {
            EditorGUILayout.LabelField("服务诊断 · " + UPilotRestartDiagnosticView.ZoneLabel(), EditorStyles.boldLabel);
            var current = UPilotServerRestartDiagnostics.Current;
            EditorGUILayout.LabelField(UPilotRestartDiagnosticView.Summary(current), EditorStyles.wordWrappedLabel);
            UPilotRestartDiagnosticView.DrawGateTable(current, true);
            EditorGUILayout.LabelField(UPilotRestartDiagnosticView.Identity(current), EditorStyles.wordWrappedLabel);
            EditorGUILayout.LabelField(UPilotRestartDiagnosticView.Details(current), EditorStyles.wordWrappedLabel);
            var serverLog = UPilotMcpServerManager.ServerLogPath;
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("复制当前诊断", GUILayout.Width(105)))
                    GUIUtility.systemCopyBuffer = UPilotRestartDiagnosticView.Full(current, true);
                using (new EditorGUI.DisabledScope(!File.Exists(serverLog)))
                    if (GUILayout.Button("打开 Server 日志", GUILayout.Width(116))) EditorUtility.RevealInFinder(serverLog);
                var unityLog = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Unity", "Editor", "Editor.log");
                using (new EditorGUI.DisabledScope(!File.Exists(unityLog)))
                    if (GUILayout.Button("打开 Unity 日志", GUILayout.Width(110))) EditorUtility.RevealInFinder(unityLog);
            }
            if (!File.Exists(serverLog)) EditorGUILayout.LabelField("Server 日志不可用：文件不存在。", EditorStyles.miniLabel);
            var unityLogPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Unity", "Editor", "Editor.log");
            if (!File.Exists(unityLogPath)) EditorGUILayout.LabelField("Unity 日志不可用：文件不存在。", EditorStyles.miniLabel);
            var history = UPilotServerRestartDiagnostics.ReadHistory(out var warning);
            if (!string.IsNullOrEmpty(warning)) EditorGUILayout.HelpBox(warning, MessageType.Warning);
            EditorGUILayout.LabelField("最近重启历史（最多 10 条）", EditorStyles.miniBoldLabel);
            for (var i = 0; i < history.Length; i++)
            {
                var entry = history[i];
                var text = UPilotRestartDiagnosticView.Result(entry) + " | " +
                    UPilotRestartDiagnosticView.Time(entry.requestedAtUtcMs) + " | " +
                    UPilotRestartDiagnosticView.Time(entry.endedAtUtcMs) + " | " +
                    UPilotRestartDiagnosticView.Duration(entry.requestedAtUtcMs, entry.endedAtUtcMs) + " | " +
                    entry.projectPath + " | PID " + entry.newProcessId + " | " +
                    entry.newBridgeSessionId + " | " + entry.errorCode;
                if (GUILayout.Button(text, EditorStyles.miniButton)) _selectedRestartHistory = i;
            }
            if (_selectedRestartHistory >= 0 && _selectedRestartHistory < history.Length)
            {
                var selected = history[_selectedRestartHistory];
                EditorGUILayout.LabelField(UPilotRestartDiagnosticView.Summary(selected), EditorStyles.wordWrappedLabel);
                UPilotRestartDiagnosticView.DrawGateTable(selected, true);
                EditorGUILayout.LabelField(UPilotRestartDiagnosticView.Identity(selected) + UPilotRestartDiagnosticView.Details(selected), EditorStyles.wordWrappedLabel);
                if (GUILayout.Button("复制选中历史", GUILayout.Width(105)))
                    GUIUtility.systemCopyBuffer = UPilotRestartDiagnosticView.Full(selected, true);
            }
        }

        private void DrawDiagnosticsSection(
            UPilotBridge bridge,
            BridgeStatus status,
            McpServerStatus mcpStatus,
            string diagResult,
            bool diagRunning,
            long diagResultAtMs)
        {
            using (new EditorGUILayout.VerticalScope(_styleBox))
            {
                EditorGUILayout.LabelField("诊断", EditorStyles.boldLabel);
                using (new EditorGUILayout.HorizontalScope())
                {
                    using (new EditorGUI.DisabledScope(diagRunning))
                    {
                        if (GUILayout.Button("运行完整诊断", GUILayout.Height(24)))
                        {
                            RunStatusAction("运行完整诊断失败", () =>
                            {
                                var snap = bridge.GetStatus();
                                var mcpSnap = UPilotMcpServerManager.Instance.GetStatus();
                                RunDiag(() => BuildFullDiagnosticResult(snap, mcpSnap, bridge.WsHost, bridge.WsPort));
                                ShowToast("已开始诊断");
                            });
                        }
                    }

                }

                if (!string.IsNullOrEmpty(diagResult))
                {
                    EditorGUILayout.Space(2);
                    using (new EditorGUILayout.HorizontalScope())
                    {
                        EditorGUILayout.LabelField("诊断日志", EditorStyles.miniBoldLabel, GUILayout.Width(48));
                        GUILayout.FlexibleSpace();
                        if (GUILayout.Button("复制", EditorStyles.miniButton, GUILayout.Width(36)))
                        {
                            RunStatusAction("复制诊断结果失败", () =>
                            {
                                GUIUtility.systemCopyBuffer = diagResult;
                                ShowToast("已复制诊断结果");
                            });
                        }
                    }

                    _diagScroll = EditorGUILayout.BeginScrollView(_diagScroll, GUILayout.Height(110));
                    DrawDiagLines(diagResult, diagResultAtMs);
                    EditorGUILayout.EndScrollView();

                    _showDiagnosticDetails = EditorGUILayout.Foldout(
                        _showDiagnosticDetails,
                        "原始结果",
                        true);
                    if (_showDiagnosticDetails)
                        EditorGUILayout.TextArea(diagResult, GUILayout.MinHeight(70));
                }

                if (diagRunning)
                    EditorGUILayout.LabelField("正在诊断…", EditorStyles.centeredGreyMiniLabel);

            }
        }

        private void DrawMaintenanceOperations(BridgeStatus status, McpServerStatus mcpStatus, bool diagRunning)
        {
            using (new EditorGUILayout.VerticalScope(_styleBox))
            {
                EditorGUILayout.Space(6);
                _showDangerousDiagnostics = EditorGUILayout.Foldout(
                    _showDangerousDiagnostics,
                    "高级修复与重置",
                    true,
                    EditorStyles.foldoutHeader);
                if (_showDangerousDiagnostics)
                {
                    EditorGUILayout.HelpBox(
                        "这些操作用于故障排查。重置偏好不会修改 .upilot/config.json，也不会删除 Agent 配置文件。",
                        MessageType.Warning);

                    using (new EditorGUI.DisabledScope(!UPilotMenuItems.ValidateRestartBridge()))
                    {
                        if (GUILayout.Button("硬重启 UPilot 服务", GUILayout.Height(24)))
                            RequestHardRestart();
                    }

                    EditorGUILayout.Space(4);
                    if (GUILayout.Button("重新运行首次设置", GUILayout.Height(24)))
                        UPilotSetupState.ResetSetupState();

                    EditorGUILayout.Space(4);

                    bool serviceRunning = status.IsStarted || mcpStatus.IsRunning;
                    using (new EditorGUI.DisabledScope(diagRunning || serviceRunning))
                    {
                        if (GUILayout.Button("重置当前工程偏好", GUILayout.Height(24)))
                        {
                            bool confirmed = EditorUtility.DisplayDialog(
                                "确认重置当前工程偏好？",
                                "将清除 UPilot 为当前工程保存的 MCP、界面和初始化状态。\n\n" +
                                "不会修改 .upilot/config.json，也不会删除 Agent 配置文件。",
                                "重置并重新初始化",
                                "取消");
                            if (confirmed)
                            {
                                RunStatusAction("重置当前工程偏好失败", () =>
                                {
                                    int deletedCount = UPilotPreferences.ResetCurrentProject();
                                    ShowToast($"已重置当前工程偏好（清除 {deletedCount} 项）", MessageType.Warning, 4d);
                                });
                            }
                        }
                    }
                    if (serviceRunning)
                        EditorGUILayout.LabelField("请先停止 UPilot，再重置当前工程偏好。", EditorStyles.miniLabel);

                }
            }
        }

        private void DrawLogFileSection()
        {
            using (new EditorGUILayout.VerticalScope(_styleBox))
            {
                EditorGUILayout.LabelField("日志文件", EditorStyles.boldLabel);
                DrawProjectLogLevel(_projectSettingsDraft.Values);
                EditorGUILayout.LabelField("Flow 的 flow.log 只写入所选级别及以上的日志。新运行采用保存后的级别，进行中的运行沿用原级别。\nUnity 普通日志在保存后立即生效，Server 普通日志在下次启动时生效。", EditorStyles.wordWrappedMiniLabel);
                DrawSettingsSaveFooter();

                using (new EditorGUILayout.HorizontalScope())
                {
                    if (GUILayout.Button("UPilot 日志", GUILayout.Height(22)))
                    {
                        RunStatusAction("打开 UPilot 日志文件失败", () =>
                        {
                            Logger.RevealLogFile();
                            if (File.Exists(Logger.LogFilePath)) ShowToast("已定位到 " + Logger.LogFilePath);
                        });
                    }
                    if (GUILayout.Button("Server 日志", GUILayout.Height(22)))
                        RunStatusAction("打开 Server 日志失败", () => RevealExistingLog(UPilotMcpServerManager.ServerLogPath));
                    if (GUILayout.Button("Unity 日志", GUILayout.Height(22)))
                        RunStatusAction("打开 Unity 日志失败", () => RevealExistingLog(Path.Combine(
                            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Unity", "Editor", "Editor.log")));
                }
                if (GUILayout.Button("编辑输出文件设置"))
                {
                    SelectSettingsTab(SettingsTab);
                    _showProjectSettings = true;
                    _validationControl = "输出保留天数";
                    _mainScroll = Vector2.zero;
                }
            }
        }

        private static void RevealExistingLog(string path)
        {
            if (!File.Exists(path)) throw new FileNotFoundException("日志文件尚未生成。", path);
            EditorUtility.RevealInFinder(path);
        }

        private void DrawLogToolbar(List<BridgeLogEntry> logs, UPilotBridge bridge)
        {
            var toolbarMaxW = Mathf.Max(50f, position.width - 16f);
            float row1Min = 52 + 88 + 70 + 60 + 24;
            float row2Min = 40 * 3 + 44 * 2 + 52 + 36 + 24;
            float toolbarDesired = Mathf.Max(row1Min, row2Min);
            UPilotWindowDiagnostics.RecordSection("logToolbar", toolbarDesired, toolbarMaxW);

            using (new EditorGUILayout.VerticalScope(GUILayout.MaxWidth(toolbarMaxW)))
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    EditorGUILayout.LabelField("通信日志", EditorStyles.boldLabel, GUILayout.Width(52));
                    GUILayout.FlexibleSpace();

                    if (GUILayout.Button("打开日志文件", EditorStyles.miniButton, GUILayout.Width(88)))
                    {
                        RunStatusAction("打开 UPilot 日志文件失败", () =>
                        {
                            Logger.RevealLogFile();
                            if (File.Exists(Logger.LogFilePath)) ShowToast("已定位到 " + Logger.LogFilePath);
                        });
                    }

                    if (GUILayout.Button(bridge.DebugWireLogsEnabled ? "调试通信✓" : "调试通信", EditorStyles.miniButton, GUILayout.Width(70)))
                    {
                        SelectSettingsTab(SettingsTab);
                        _showProjectSettings = true;
                        _validationControl = "输出保留天数";
                        _mainScroll = Vector2.zero;
                    }

                    _autoScroll = GUILayout.Toggle(_autoScroll, "自动滚动", EditorStyles.miniButton, GUILayout.Width(60));
                }

                EditorGUILayout.Space(2);
                using (new EditorGUILayout.HorizontalScope())
                {
                    _showInfo    = GUILayout.Toggle(_showInfo,    "Info",    EditorStyles.miniButtonLeft, GUILayout.Width(40));
                    _showWarn    = GUILayout.Toggle(_showWarn,    "Warn",    EditorStyles.miniButtonMid,  GUILayout.Width(40));
                    _showError   = GUILayout.Toggle(_showError,   "Error",   EditorStyles.miniButtonMid,  GUILayout.Width(44));
                    _showCompile = GUILayout.Toggle(_showCompile, "编译",    EditorStyles.miniButtonMid,  GUILayout.Width(44));
                    _showNetwork = GUILayout.Toggle(_showNetwork, "网络",    EditorStyles.miniButtonRight, GUILayout.Width(44));

                    GUILayout.FlexibleSpace();

                    if (GUILayout.Button("复制全部", EditorStyles.miniButton, GUILayout.Width(52)))
                    {
                        RunStatusAction("复制过滤日志失败", () =>
                        {
                            CopyFilteredLogs(logs);
                            ShowToast("已复制过滤后的日志");
                        });
                    }

                    if (GUILayout.Button("清除", EditorStyles.miniButton, GUILayout.Width(36)))
                    {
                        RunStatusAction("清除通信日志失败", () =>
                        {
                            bridge.ClearLogs();
                            ShowToast("日志已清除");
                        });
                    }
                }
            }
        }

        private bool ShouldShowLogEntry(BridgeLogEntry entry)
        {
            if (entry.Level == "info"  && !_showInfo)  return false;
            if (entry.Level == "warn"  && !_showWarn)  return false;
            if (entry.Level == "error" && !_showError) return false;

            var msg = entry.Message ?? string.Empty;
            if (!_showCompile && msg.IndexOf("编译", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            if (!_showNetwork)
            {
                var isNetwork = msg.IndexOf("WS", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                msg.IndexOf("session.", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                msg.IndexOf("connect", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                msg.IndexOf("heartbeat", StringComparison.OrdinalIgnoreCase) >= 0;
                if (isNetwork) return false;
            }

            return true;
        }

        // ── Helpers ───────────────────────────────────────────────────────────

        private static (string text, bool ok) GetHeartbeatText(BridgeStatus status)
        {
            if (!status.IsStarted)
                return ("未启动", false);
            if (!status.IsWsOpen)
                return ("未连接", false);
            if (status.LastHeartbeatSentAt <= 0)
                return ("等待首个心跳", true);

            var elapsedMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - status.LastHeartbeatSentAt;
            string text;
            if (elapsedMs < 1000)
                text = "< 1 s 前";
            else
                text = $"{elapsedMs / 1000.0:F1} s 前";
            bool ok = elapsedMs <= UPilotBridge.Instance.HeartbeatTimeoutMs;
            return (text, ok);
        }

        private void DrawRow(string label, string value, bool ok)
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.LabelField(label, GUILayout.Width(96), GUILayout.ExpandHeight(false));
                var prev = GUI.color;
                GUI.color = ok ? Color.white : new Color(1f, 0.6f, 0.4f);
                float maxW = Mathf.Max(60f, position.width - 96f - 40f);
                // var style = new GUIStyle(EditorStyles.label) { wordWrap = true };
                var style =EditorStyles.label;
                EditorGUILayout.LabelField(value ?? "", style, GUILayout.MaxWidth(maxW));
                GUI.color = prev;
            }
        }

        /// <summary>Trim、统一 Windows 下路径分隔符，便于单行/多行 Label 展示。</summary>
        private static string NormalizeMcpWorkspacePathForUi(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return "";
            var s = raw.Trim();
            if (Application.platform == RuntimePlatform.WindowsEditor)
                s = s.Replace('/', '\\');
            return s;
        }

        /// <summary>MCP 工作区路径：单行 Horizontal，右侧 Label 换行；不再套 VerticalScope，避免额外行距。</summary>
        private static void DrawMcpWorkspaceRow(string label, string value, bool ok)
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.LabelField(label, GUILayout.Width(96));
                var prev = GUI.color;
                GUI.color = ok ? Color.white : new Color(1f, 0.6f, 0.4f);
                var style = new GUIStyle(EditorStyles.label)
                {
                    wordWrap = true,
                    margin  = new RectOffset(0, 0, 0, 0),
                };
                EditorGUILayout.LabelField(value ?? "", style, GUILayout.ExpandWidth(true));
                GUI.color = prev;
            }
        }

        private void CopyFilteredLogs(List<BridgeLogEntry> logs)
        {
            var sb = new StringBuilder();
            var first = true;
            foreach (var e in logs)
            {
                if (!ShouldShowLogEntry(e)) continue;
                if (!first) sb.AppendLine();
                first = false;
                sb.AppendLine(BuildLogEntryDisplayText(e));
            }
            GUIUtility.systemCopyBuffer = sb.ToString();
        }

        private void DrawDiagLines(string diagResult, long diagResultAtMs)
        {
            var lines = diagResult.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
            var ts = UPilotRestartDiagnosticView.Time(diagResultAtMs > 0
                ? diagResultAtMs : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            foreach (var raw in lines)
            {
                var line = raw ?? string.Empty;
                if (string.IsNullOrWhiteSpace(line)) continue;

                var baseStyle = line.StartsWith("✗") || line.StartsWith("异常") || line.StartsWith("检查失败")
                    ? _styleError
                    : line.StartsWith("✓")
                        ? _styleInfo
                        : _styleWarn;
                var style = new GUIStyle(baseStyle) { wordWrap = true };

                EditorGUILayout.LabelField($"[{ts}] {line}", style);
            }
        }

        private void RunDiag(Func<Task<string>> taskFactory)
        {
            _diagRunning = true;
            _diagResult  = "";
            _diagResultAtMs = 0;
            Task.Run(async () =>
            {
                try
                {
                    _diagResult = await taskFactory();
                    _diagResultAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                }
                catch (Exception ex)
                {
                    Logger.ReportFailure("SETTINGS", "[UPilot] 后台诊断任务失败：" + ex.Message, ex);
                    _diagResult = $"异常: {ex.Message}";
                    _diagResultAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                }
                finally { _diagRunning = false; }
            });
        }

        private static async Task<string> BuildFullDiagnosticResult(
            BridgeStatus status,
            McpServerStatus mcpStatus,
            string wsHost,
            int wsPort)
        {
            var sb = new StringBuilder();
            var mcpHealthy = mcpStatus.IsRunning && mcpStatus.HttpPortListening && mcpStatus.WsPortListening;

            sb.AppendLine("运行摘要");
            sb.AppendLine(mcpHealthy && status.IsWsOpen && status.IsAuthenticated
                ? "✓ UPilot 已就绪"
                : "✗ UPilot 尚未就绪");
            sb.AppendLine($"  MCP 服务: {(mcpHealthy ? "正常" : mcpStatus.IsRunning ? "异常" : "已停止")}");
            sb.AppendLine($"  Unity 连接: {(status.IsAuthenticated ? "已认证" : status.IsWsOpen ? "待认证" : "未连接")}");
            sb.AppendLine($"  Agent 连接数: {mcpStatus.HttpClientCount}");
            sb.AppendLine();

            sb.AppendLine("连接测试");
            sb.AppendLine(BuildServerTestResult(status, wsHost, wsPort));
            sb.AppendLine();

            sb.AppendLine("进程检查");
            sb.AppendLine(await CheckPythonMcpProcess());
            return sb.ToString().TrimEnd();
        }

        private static string BuildServerTestResult(BridgeStatus status, string wsHost, int wsPort)
        {
            if (!status.IsStarted) return "✗ Unity 桥接器未启动";
            if (!status.IsWsOpen)
            {
                var mgr = UPilotMcpServerManager.Instance;
                var sb = new StringBuilder();
                sb.AppendLine($"✗ WS 未连接  Unity 桥接器尝试: ws://{wsHost}:{wsPort}");
                sb.AppendLine($"  MCP 服务 HTTP 端口: {mgr.HttpPort}  WS 端口: {mgr.WsPort}");
                try
                {
                    using var client = new System.Net.Sockets.TcpClient();
                    client.Connect("127.0.0.1", mgr.WsPort);
                    sb.AppendLine($"  MCP WS 端口 {mgr.WsPort} 可连通 → 服务正在监听，但 Unity 桥接器未完成连接");
                }
                catch (Exception ex)
                {
                    LogStatusProbeErrorOnce(ref _tcpProbeErrorLogged, "诊断 TCP 端口探测失败", ex);
                    sb.AppendLine($"  MCP WS 端口 {mgr.WsPort} 无法连通 → 服务未监听该端口，请检查 MCP 服务是否已启动");
                }
                return sb.ToString().TrimEnd();
            }
            if (!status.IsAuthenticated) return "✗ 尚未认证";

            var hbText = "未发送";
            if (status.LastHeartbeatSentAt > 0)
            {
                var elapsedMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - status.LastHeartbeatSentAt;
                hbText = elapsedMs < 1000 ? "<1s" : $"{elapsedMs / 1000.0:F1}s";
            }

            return "✓ 服务器测试通过\n" +
                   $"  WS      : ws://{wsHost}:{wsPort}\n" +
                   $"  认证状态: 已认证\n" +
                   $"  Session : {status.SessionId}\n" +
                   $"  心跳延迟: {hbText}\n" +
                   $"  编译中  : {(status.IsCompiling ? "是" : "否")}\n" +
                   $"  编译错误: {status.LastErrorCount}";
        }

        private static Task<string> CheckPythonMcpProcess()
        {
            try
            {
                var p1 = System.Diagnostics.Process.GetProcessesByName("python");
                var p2 = System.Diagnostics.Process.GetProcessesByName("python3");
                var all = new List<System.Diagnostics.Process>(p1.Length + p2.Length);
                all.AddRange(p1);
                all.AddRange(p2);

                if (all.Count == 0)
                    return Task.FromResult("✗ 未检测到 python / python3 进程\n  请先启动 MCP 服务");

                var portsByPid = SafeGetListeningPortsByPid(out var portsFetched);

                int upilotLikeCount = 0;
                var summary = new StringBuilder();
                var detail = new StringBuilder();

                summary.AppendLine($"检测到 {all.Count} 个 Python 进程（简要）:");
                detail.AppendLine("[UPilot] Python 进程诊断（详细）");

                foreach (var p in all)
                {
                    string exePath = SafeGetExePath(p);
                    string cmdLine = SafeGetCommandLine(p.Id);
                    int parentPid = SafeGetParentProcessId(p.Id);
                    string parentName = SafeGetProcessNameById(parentPid);

                    bool isUPilotLike = IsUPilotMcpLike(cmdLine);

                    string listenPortText = "unkown";
                    if (portsFetched && portsByPid.TryGetValue(p.Id, out var listenPorts) && listenPorts.Count > 0)
                        listenPortText = string.Join(",", listenPorts);

                    if (isUPilotLike) upilotLikeCount++;

                    var tag = isUPilotLike ? "✓" : "?";
                    summary.AppendLine($"[{tag}] PID={p.Id}  PPID={parentPid}({parentName})  PORT={listenPortText}");

                    detail.AppendLine($"[{tag}] PID={p.Id}  PPID={parentPid}({parentName})");
                    detail.AppendLine($"    PORT: {listenPortText}");
                    detail.AppendLine($"    Executable: {exePath}");
                    detail.AppendLine($"    CMD: {cmdLine}");
                }

                if (!portsFetched)
                    summary.AppendLine("! 监听端口读取失败，已显示为 unkown");

                if (upilotLikeCount == 0)
                {
                    summary.AppendLine("✗ 未发现明显的 UPilot MCP 进程特征");
                    summary.AppendLine("  请确认命令行包含 run_upilot_mcp.py、upilot-mcp 或 upilot_mcp");
                }
                else
                {
                    summary.AppendLine($"✓ 疑似 UPilot MCP 进程数量: {upilotLikeCount}");
                }

                ReportPythonProcessDetails(summary, detail.ToString().TrimEnd());
                return Task.FromResult(summary.ToString().TrimEnd());
            }
            catch (Exception ex)
            {
                Logger.ReportFailure("SETTINGS", "[UPilot] Python MCP 进程检查失败：" + ex.Message, ex);
                return Task.FromResult($"检查失败: {ex.Message}");
            }
        }

        internal static void ReportPythonProcessDetails(StringBuilder summary, string detail)
        {
            summary.AppendLine("(所选日志级别允许 Warning 时输出详细命令行)");
            Logger.LogWarning("SETTINGS", detail);
        }

        private static bool IsUPilotMcpLike(string cmdLine)
        {
            return ContainsIgnoreCase(cmdLine, "run_upilot_mcp.py") ||
                   ContainsIgnoreCase(cmdLine, "upilot-mcp") ||
                   ContainsIgnoreCase(cmdLine, "upilot_mcp");
        }

        private static string SafeGetExePath(System.Diagnostics.Process process)
        {
            try
            {
                return process.MainModule?.FileName ?? "(未知)";
            }
            catch (Exception ex)
            {
                LogStatusProbeErrorOnce(ref _processExePathErrorLogged, "读取进程路径失败", ex);
                return "(无权限或不可读取)";
            }
        }

        private static int SafeGetParentProcessId(int pid)
        {
#if UNITY_EDITOR_WIN
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "wmic",
                    Arguments = $"process where ProcessId={pid} get ParentProcessId /value",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };

                using var proc = System.Diagnostics.Process.Start(psi);
                if (proc == null) return -1;
                string output = proc.StandardOutput.ReadToEnd();
                proc.WaitForExit(1000);

                var marker = "ParentProcessId=";
                var idx = output.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                if (idx < 0) return -1;
                var value = output.Substring(idx + marker.Length).Trim();
                return int.TryParse(value, out var ppid) ? ppid : -1;
            }
            catch (Exception ex)
            {
                LogStatusProbeErrorOnce(ref _parentProcessErrorLogged, "读取进程父 PID 失败", ex);
                return -1;
            }
#else
            return -1;
#endif
        }

        private static string SafeGetProcessNameById(int pid)
        {
            if (pid <= 0) return "unknown";
            try
            {
                var proc = System.Diagnostics.Process.GetProcessById(pid);
                return proc.ProcessName;
            }
            catch (Exception ex)
            {
                LogStatusProbeErrorOnce(ref _processNameErrorLogged, "读取进程名称失败", ex);
                return "unknown";
            }
        }

        private static string SafeGetCommandLine(int pid)
        {
#if UNITY_EDITOR_WIN
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "wmic",
                    Arguments = $"process where ProcessId={pid} get CommandLine /value",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };

                using var proc = System.Diagnostics.Process.Start(psi);
                if (proc == null) return "(读取命令行失败)";
                string output = proc.StandardOutput.ReadToEnd();
                proc.WaitForExit(1000);

                if (string.IsNullOrWhiteSpace(output)) return "(空)";
                var marker = "CommandLine=";
                var idx = output.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                if (idx < 0) return output.Trim();

                var cmd = output.Substring(idx + marker.Length).Trim();
                return string.IsNullOrWhiteSpace(cmd) ? "(空)" : cmd;
            }
            catch (Exception ex)
            {
                LogStatusProbeErrorOnce(ref _commandLineErrorLogged, "读取进程命令行失败", ex);
                return "(读取命令行失败)";
            }
#else
            return "(当前平台未实现命令行读取)";
#endif
        }

        private static Dictionary<int, List<int>> SafeGetListeningPortsByPid(out bool success)
        {
            var result = new Dictionary<int, List<int>>();
            success = false;

#if UNITY_EDITOR_WIN
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "netstat",
                    Arguments = "-ano -p tcp",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };

                using var proc = System.Diagnostics.Process.Start(psi);
                if (proc == null) return result;

                string output = proc.StandardOutput.ReadToEnd();
                proc.WaitForExit(2000);

                if (string.IsNullOrWhiteSpace(output))
                    return result;

                var lines = output.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
                foreach (var raw in lines)
                {
                    var line = (raw ?? string.Empty).Trim();
                    if (!line.StartsWith("TCP", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var parts = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 5)
                        continue;

                    var localAddress = parts[1];
                    var state = parts[3];
                    if (!state.Equals("LISTENING", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (!int.TryParse(parts[4], out var pid) || pid <= 0)
                        continue;

                    int port = SafeParsePortFromEndpoint(localAddress);
                    if (port <= 0)
                        continue;

                    if (!result.TryGetValue(pid, out var list))
                    {
                        list = new List<int>();
                        result[pid] = list;
                    }

                    if (!list.Contains(port))
                        list.Add(port);
                }

                success = true;
            }
            catch (Exception ex)
            {
                LogStatusProbeErrorOnce(ref _listeningPortsErrorLogged, "读取监听端口失败", ex);
                success = false;
            }
#endif

            return result;
        }

        private static int SafeParsePortFromEndpoint(string endpoint)
        {
            if (string.IsNullOrWhiteSpace(endpoint))
                return -1;

            int idx = endpoint.LastIndexOf(':');
            if (idx < 0 || idx >= endpoint.Length - 1)
                return -1;

            var portText = endpoint.Substring(idx + 1).Trim();
            return int.TryParse(portText, out var port) ? port : -1;
        }

        private static bool ContainsIgnoreCase(string text, string token)
        {
            return !string.IsNullOrEmpty(text) &&
                   text.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}
