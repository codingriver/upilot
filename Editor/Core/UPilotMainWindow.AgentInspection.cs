// SPDX-License-Identifier: MIT
using System;
using System.Threading.Tasks;

namespace CodingRiver.UPilot
{
    public sealed partial class UPilotMainWindow
    {
        private Task<bool> _agentConfigurationRefresh;
        private Task<UPilotAgentSetup.ConfigurationInspectionSnapshot> _agentConfigurationWork;
        private int _agentConfigurationGeneration;
        private bool _agentConfigurationActive;
        private bool _agentConfigurationLoaded;
        private string _agentConfigurationFailure = "";
        internal int AgentConfigurationInspectionCount { get; private set; }
        internal Func<UPilotAgentSetup.ConfigurationInspectionInput,
            Task<UPilotAgentSetup.ConfigurationInspectionResult>> AgentConfigurationInspector;
        private bool AgentConfigurationInspectionRunning =>
            _agentConfigurationRefresh != null && !_agentConfigurationRefresh.IsCompleted;
        private bool AgentConfigurationPending => _agentConfigsDirty || AgentConfigurationInspectionRunning ||
            !_agentConfigurationLoaded && string.IsNullOrEmpty(_agentConfigurationFailure);
        internal bool AgentConfigurationResultsAvailable => !AgentConfigurationPending &&
            _agentConfigurationLoaded && string.IsNullOrEmpty(_agentConfigurationFailure);
        internal string AgentConfigurationStatusText => AgentConfigurationPending ? "检查中" :
            string.IsNullOrEmpty(_agentConfigurationFailure) ? "" : "配置失败";

        private void EnableAgentConfigurationInspection()
        {
            _agentConfigurationGeneration++;
            _agentConfigurationActive = true;
            _agentConfigurationRefresh = null;
            _agentConfigurationWork = null;
            _agentConfigurationLoaded = false;
            _agentConfigurationFailure = "";
            _agentConfigsDirty = false;
        }

        private void DisableAgentConfigurationInspection()
        {
            _agentConfigurationActive = false;
            _agentConfigurationGeneration++;
            _agentConfigurationWork = null;
            _agentConfigsDirty = false;
            // Unbind only. The shared read-only task finishes naturally and can be reused.
        }

        private Task<bool> RefreshAgentConfigsAsync()
        {
            if (!_agentConfigurationActive || this == null) return Task.FromResult(false);
            try
            {
                var input = UPilotAgentSetup.CaptureConfigurationInspectionInput();
                _agentConfigsDirty = false;
                _agentConfigurationFailure = "";
                var work = UPilotAgentSetup.SharedConfigurationInspections.Request(input, AgentConfigurationInspector);
                if (ReferenceEquals(work, _agentConfigurationWork) && AgentConfigurationInspectionRunning)
                    return _agentConfigurationRefresh;
                _agentConfigurationWork = work;
                AgentConfigurationInspectionCount++;
                _agentConfigurationRefresh = ReceiveAgentConfigurationAsync(
                    new WeakReference<UPilotMainWindow>(this), _agentConfigurationGeneration, work);
                Repaint();
                return _agentConfigurationRefresh;
            }
            catch (Exception ex)
            {
                ReportMainWindowException("捕获 Agent 配置检查输入失败", ex);
                SetAgentConfigurationFailure(ex);
                return Task.FromResult(false);
            }
        }

        private static async Task<bool> ReceiveAgentConfigurationAsync(WeakReference<UPilotMainWindow> recipient,
            int generation, Task<UPilotAgentSetup.ConfigurationInspectionSnapshot> work)
        {
            UPilotAgentSetup.ConfigurationInspectionSnapshot snapshot;
            try { snapshot = await work; }
            catch (Exception ex)
            {
                // The task owner logs the original failure even when there is no window.
                if (TryGetAgentInspectionRecipient(recipient, generation, work, out var failedWindow))
                    failedWindow.SetAgentConfigurationFailure(ex);
                return false;
            }
            if (!TryGetAgentInspectionRecipient(recipient, generation, work, out var window)) return false;
            try
            {
                if (!snapshot.Input.Matches(UPilotAgentSetup.CaptureConfigurationInspectionInput()) || window._agentConfigsDirty)
                {
                    window._agentConfigsDirty = true;
                    return false;
                }
                // Publish the complete snapshot together on the main thread.
                window._agentConfigs = snapshot.Result.Mcp;
                window._ruleConfigs = snapshot.Result.Rules;
                window._skillConfigs = snapshot.Result.Skills;
                window._agentConfigurationLoaded = true;
                window._agentConfigurationFailure = "";
                window.RefreshSnapshot();
                if (!window._agentAdviceNoticeShown && window.HasAgentIntegrationIssues())
                {
                    window._agentAdviceNoticeShown = true;
                    window.ShowNotice("检测到 Agent/MCP/Skill 配置不一致，可在 Agent 配置区域更新。", UnityEditor.MessageType.Warning);
                }
                window.Repaint();
                return true;
            }
            catch (Exception ex)
            {
                ReportMainWindowException("应用 Agent 配置检查结果失败", ex);
                window.SetAgentConfigurationFailure(ex);
                return false;
            }
        }

        private static bool TryGetAgentInspectionRecipient(WeakReference<UPilotMainWindow> recipient, int generation,
            Task<UPilotAgentSetup.ConfigurationInspectionSnapshot> work, out UPilotMainWindow window)
            => recipient.TryGetTarget(out window) && window != null && window._agentConfigurationActive &&
               generation == window._agentConfigurationGeneration && ReferenceEquals(work, window._agentConfigurationWork);

        private void SetAgentConfigurationFailure(Exception ex)
        {
            _agentConfigurationWork = null;
            _agentConfigurationRefresh = null;
            _agentConfigsDirty = false;
            _agentConfigurationLoaded = false;
            _agentConfigurationFailure = ex is OperationCanceledException ? "检查已取消" : ex.Message;
            Repaint();
        }

        internal string GetAgentConfigurationDisplayText(AgentMcpConfigStatus mcp, AgentRuleConfigStatus rules,
            AgentSkillConfigStatus skills) => AgentConfigurationResultsAvailable
            ? GetAgentOverallStateText(mcp, rules, skills) : AgentConfigurationStatusText;
    }
}
