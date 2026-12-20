// -----------------------------------------------------------------------
// UPilot Editor - first setup runtime selection.
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    public sealed partial class UPilotMainWindow
    {
        private bool _setupExistingPythonPathEdited;
        private bool _setupPythonMakeDefault;
        private CancellationTokenSource _setupPythonDiscovery;
        private PythonInterpreterCandidate[] _setupPythonCandidates;
        private string _setupPythonDiscoveryError = "";
        private string _setupExistingPythonPath = "";

        internal static string GetRuntimeSelectionModeLabel(UPilotServerRuntimeMode mode) =>
            mode == UPilotServerRuntimeMode.StandaloneExe ? "独立服务" : "本机 Python";

        internal static bool DefaultSetupUsesPython(bool source, bool macOS, UPilotServerRuntimeMode mode) => true;

        private static string GetPythonEnvironmentSourceLabel(PythonEnvironmentSource source) => source switch
        {
            PythonEnvironmentSource.Configured => "来源：上次配置",
            PythonEnvironmentSource.UserDefault => "来源：本机默认 Python",
            PythonEnvironmentSource.ManagedCache => "来源：UPilot 用户缓存",
            PythonEnvironmentSource.Path => "来源：系统 PATH",
            PythonEnvironmentSource.StandardLocation => "来源：常用安装目录",
            PythonEnvironmentSource.Uv => "来源：uv 已安装列表",
            _ => ""
        };

        private void ClearSetupRuntimeContinuation()
        {
            var discovery = _setupPythonDiscovery;
            _setupPythonDiscovery = null;
            discovery?.Cancel();
        }

        private void ResetSetupRuntimeState()
        {
            ClearSetupRuntimeContinuation();
            _setupExistingPythonPath = "";
            _setupExistingPythonPathEdited = _setupPythonMakeDefault = false;
            _setupPythonCandidates = null;
            _setupPythonDiscoveryError = "";
        }

        private void RestoreSetupPythonEnvironment(string path)
        {
            _setupManualRuntime = File.Exists(path);
            if (_setupManualRuntime) SetExistingSetupPythonPath(path);
        }

        private void DrawSetupRuntimeOptions()
        {
            using var box = new EditorGUILayout.VerticalScope(EditorStyles.helpBox);
            EditorGUILayout.LabelField("Server 运行环境", EditorStyles.boldLabel);
            _setupManualRuntime = GUILayout.Toolbar(_setupManualRuntime ? 1 : 0, new[] { "自动配置", "已有环境" }) == 1;
            if (!_setupManualRuntime)
            {
                EditorGUILayout.LabelField("优先复用本机环境，按需准备 Python 和服务依赖。", EditorStyles.wordWrappedMiniLabel);
                return;
            }
            if (Event.current.type == EventType.Layout) _ = DiscoverSetupPythonInterpretersAsync();
            DrawExistingPythonSetup();
        }

        private async Task DiscoverSetupPythonInterpretersAsync()
        {
            if (_setupPythonCandidates != null || _setupPythonDiscovery != null ||
                !string.IsNullOrEmpty(_setupPythonDiscoveryError) || _setupCompletionRunning) return;

            var discovery = new CancellationTokenSource();
            _setupPythonDiscovery = discovery;
            try
            {
                var candidates = await PythonEnvironmentService.DiscoverPathInterpretersAsync(discovery.Token);
                if (this != null && ReferenceEquals(_setupPythonDiscovery, discovery))
                    ApplySetupPythonCandidates(candidates);
            }
            catch (OperationCanceledException) when (discovery.IsCancellationRequested) { }
            catch (Exception ex)
            {
                Logger.ReportFailure("SETUP", "[UPilot] PATH Python discovery failed.", ex);
                if (this != null && ReferenceEquals(_setupPythonDiscovery, discovery))
                    _setupPythonDiscoveryError = "无法检查 PATH 中的 Python。可重新检测或手动选择解释器。\n" + ex.Message;
            }
            finally
            {
                if (this != null && ReferenceEquals(_setupPythonDiscovery, discovery))
                {
                    _setupPythonDiscovery = null;
                    Repaint();
                }
                discovery.Dispose();
            }
        }

        private void ApplySetupPythonCandidates(PythonInterpreterCandidate[] candidates)
        {
            _setupPythonCandidates = candidates;
            if (candidates.Length == 1 && !_setupExistingPythonPathEdited && string.IsNullOrEmpty(_setupExistingPythonPath))
                _setupExistingPythonPath = candidates[0].Path;
        }

        private void SetExistingSetupPythonPath(string path)
        {
            _setupExistingPythonPath = path;
            _setupExistingPythonPathEdited = true;
        }

        private void DrawExistingPythonSetup()
        {
            var candidates = _setupPythonCandidates ?? Array.Empty<PythonInterpreterCandidate>();
            var selectedIndex = Array.FindIndex(candidates, candidate =>
                UPilotIdentityPaths.SamePath(candidate.Path, _setupExistingPythonPath));
            using (new EditorGUI.DisabledScope(_setupCompletionRunning))
            {
                if (candidates.Length > 0)
                {
                    var options = new[] { new GUIContent("请选择列表中的解释器") }
                        .Concat(candidates.Select(candidate => new GUIContent(
                            $"Python {candidate.Version} · {candidate.Architecture}  {candidate.Path}", candidate.Path)))
                        .Append(new GUIContent("选择其他解释器…")).ToArray();
                    var selection = EditorGUILayout.Popup(new GUIContent("PATH 中的 Python"), selectedIndex + 1, options);
                    if (selection == options.Length - 1)
                        BrowseSetupPythonInterpreter();
                    else if (selection != selectedIndex + 1)
                        SetExistingSetupPythonPath(selection == 0 ? "" : candidates[selection - 1].Path);
                }
                else if (_setupPythonDiscovery != null)
                    EditorGUILayout.LabelField("正在查找 PATH 中兼容的 Python…", EditorStyles.miniLabel);
                else if (_setupPythonCandidates != null)
                    EditorGUILayout.HelpBox("PATH 中没有兼容的 Python。可选择其他解释器，或切换到「自动配置」。", MessageType.Info);

                if (!string.IsNullOrEmpty(_setupPythonDiscoveryError))
                    EditorGUILayout.HelpBox(_setupPythonDiscoveryError, MessageType.Warning);
                var path = EditorGUILayout.TextField(new GUIContent("解释器路径", _setupExistingPythonPath), _setupExistingPythonPath);
                if (path != _setupExistingPythonPath)
                    SetExistingSetupPythonPath(path);
                _setupPythonMakeDefault = EditorGUILayout.ToggleLeft(
                    new GUIContent("设为本机默认 Python", "其他 UPilot 项目在安装或修复时可复用此基础 Python。"),
                    _setupPythonMakeDefault);

                using (new EditorGUILayout.HorizontalScope())
                {
                    if (GUILayout.Button("浏览…")) BrowseSetupPythonInterpreter();
                    using (new EditorGUI.DisabledScope(_setupPythonDiscovery != null))
                    {
                        if (GUILayout.Button("重新检测 PATH"))
                        {
                            _setupPythonCandidates = null;
                            _setupPythonDiscoveryError = "";
                            _ = DiscoverSetupPythonInterpretersAsync();
                        }
                    }
                }
            }
        }

        private void BrowseSetupPythonInterpreter()
        {
            var path = EditorUtility.OpenFilePanel("选择已有 Python 解释器", "",
                Application.platform == RuntimePlatform.WindowsEditor ? "exe" : "");
            if (!string.IsNullOrWhiteSpace(path))
                SetExistingSetupPythonPath(path);
        }

    }
}
