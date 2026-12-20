// UPilot Editor - user-wide preferences and project port references.
// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using UnityEngine;

namespace CodingRiver.UPilot
{
    [Serializable]
    internal sealed class UPilotUserSettingsData
    {
        internal const int DefaultPythonLaunchProbeTimeoutSeconds = 15;
        internal const int MaxPythonLaunchProbeTimeoutSeconds = 600;

        internal string githubApiToken = "";
        internal bool githubApiTokenReadFailed;
        public long maxSegmentSizeBytes = UPilotDownloadHelper.DefaultMaxSegmentSizeBytes;
        public int maxConcurrentSegmentRequests = UPilotDownloadHelper.DefaultMaxConcurrentSegmentRequests;
        public int mainWindowRefreshMs = 400;
        public int debugWindowRefreshMs = 300;
        public int stepWindowRefreshMs = 1000;
        public bool logToUnityConsole = true;
        public int profilerCaptureDefaultDurationSeconds = 30;
        public string unsavedScenePolicy = "block";
        public bool aiQueueCleanupAllowed = true;
        public UPilotAutomationAuthorizationConfig agentAuthorization = UPilotAutomationAuthorizationConfig.CreateDefault();
        public int heartbeatIntervalSeconds = 3;
        public int healthCheckIntervalSeconds = 20;
        public int watchdogIntervalSeconds = 2;
        public int bridgeReconnectDelaySeconds = 1;
        public int serviceOperationTimeoutSeconds = 120;
        public int pythonLaunchProbeTimeoutSeconds = DefaultPythonLaunchProbeTimeoutSeconds;
        public int upmRequestObservationTimeoutSeconds = 600;
        public int upmCompletionCheckIntervalMs = 100;
        public int packageUpdateRecoveryTimeoutSeconds = 600;
        public int updateCenterPostOperationDelaySeconds = 10;
        public bool consoleCopyEnabled = false;
        public bool hierarchyToolsEnabled = true;
        public bool rendererSortingEnabled = false;
        public bool assetProbeEnabled = false;
        public bool memoryExplorerEnabled = false;
        public bool uguiLayoutEnabled = false;
        public bool renderingDiagnosticsEnabled = false;
        public bool autoUpdateEnabled = false;
        public int autoUpdateCheckIntervalMinutes = 60;
        public int windowObservationTimeoutMs = 5000;
        public int modalCheckIntervalMs = 100;
    }

    [Flags]
    internal enum UPilotGeneralSettingsFields : long
    {
        None = 0,
        SegmentSize = 1,
        ConcurrentDownloads = 2,
        GithubToken = 4,
        MainWindowRefreshMs = 8,
        DebugWindowRefreshMs = 16,
        StepWindowRefreshMs = 32,
        LogToUnityConsole = 64,
        ProfilerCaptureDefaultDurationSeconds = 128,
        UnsavedScenePolicy = 256,
        HeartbeatIntervalSeconds = 512,
        HealthCheckIntervalSeconds = 1024,
        WatchdogIntervalSeconds = 2048,
        BridgeReconnectDelaySeconds = 4096,
        ServiceOperationTimeoutSeconds = 8192,
        UpmRequestObservationTimeoutSeconds = 16384,
        UpmCompletionCheckIntervalMs = 32768,
        PackageUpdateRecoveryTimeoutSeconds = 65536,
        UpdateCenterPostOperationDelaySeconds = 131072,
        WindowObservationTimeoutMs = 262144,
        ModalCheckIntervalMs = 524288,
        QueueCleanupAuthorization = 1048576,
        AgentAuthorization = 2097152,
        AutoUpdateEnabled = 4194304,
        AutoUpdateCheckIntervalMinutes = 8388608,
        ConsoleCopyEnabled = 1 << 24,
        HierarchyToolsEnabled = 1 << 25,
        RendererSortingEnabled = 1 << 26,
        AssetProbeEnabled = 1 << 27,
        MemoryExplorerEnabled = 1 << 28,
        UGUILayoutEnabled = 1 << 29,
        RenderingDiagnosticsEnabled = 1 << 30,
        PythonLaunchProbeTimeoutSeconds = 1L << 31,
        EditorPlugins = ConsoleCopyEnabled | HierarchyToolsEnabled | RendererSortingEnabled | AssetProbeEnabled | MemoryExplorerEnabled | UGUILayoutEnabled | RenderingDiagnosticsEnabled,
        WindowAutomationParameters = WindowObservationTimeoutMs | ModalCheckIntervalMs,
        ExpertParameters = HeartbeatIntervalSeconds | HealthCheckIntervalSeconds | WatchdogIntervalSeconds | BridgeReconnectDelaySeconds | ServiceOperationTimeoutSeconds | PythonLaunchProbeTimeoutSeconds | UpmRequestObservationTimeoutSeconds | UpmCompletionCheckIntervalMs | PackageUpdateRecoveryTimeoutSeconds | UpdateCenterPostOperationDelaySeconds | WindowObservationTimeoutMs | ModalCheckIntervalMs,
        SharedPreferences = MainWindowRefreshMs | DebugWindowRefreshMs | StepWindowRefreshMs | LogToUnityConsole | ProfilerCaptureDefaultDurationSeconds | UnsavedScenePolicy | ExpertParameters | QueueCleanupAuthorization | AgentAuthorization | AutoUpdateEnabled | AutoUpdateCheckIntervalMinutes | EditorPlugins,
        All = SegmentSize | ConcurrentDownloads | GithubToken | SharedPreferences,
    }

    // Window-local drafts and baselines; failed saves never advance these baselines.
    internal sealed class UPilotGeneralSettingsDraft
    {
        internal readonly UPilotUserSettingsData SavedDownloads = new UPilotUserSettingsData();
        internal string SegmentSizeKiB = (UPilotDownloadHelper.DefaultMaxSegmentSizeBytes / 1024).ToString(CultureInfo.InvariantCulture);
        internal string ConcurrentDownloads = UPilotDownloadHelper.DefaultMaxConcurrentSegmentRequests.ToString(CultureInfo.InvariantCulture);
        internal string GithubToken = "";
        internal string SavedGithubToken = "";
        internal string MainWindowRefreshMs = "400";
        internal string DebugWindowRefreshMs = "300";
        internal string StepWindowRefreshMs = "1000";
        internal bool LogToUnityConsole = true;
        internal string ProfilerCaptureDefaultDurationSeconds = "30";
        internal string UnsavedScenePolicy = "block";
        internal bool AiQueueCleanupAllowed = true;
        internal UPilotAutomationAuthorizationConfig AgentAuthorization = UPilotAutomationAuthorizationConfig.CreateDefault();
        internal string HeartbeatIntervalSeconds = "3";
        internal string HealthCheckIntervalSeconds = "20";
        internal string WatchdogIntervalSeconds = "2";
        internal string BridgeReconnectDelaySeconds = "1";
        internal string ServiceOperationTimeoutSeconds = "120";
        internal string PythonLaunchProbeTimeoutSeconds = UPilotUserSettingsData.DefaultPythonLaunchProbeTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
        internal string UpmRequestObservationTimeoutSeconds = "600";
        internal string UpmCompletionCheckIntervalMs = "100";
        internal string PackageUpdateRecoveryTimeoutSeconds = "600";
        internal string UpdateCenterPostOperationDelaySeconds = "10";
        internal bool ConsoleCopyEnabled = false;
        internal bool HierarchyToolsEnabled = true;
        internal bool RendererSortingEnabled = false;
        internal bool AssetProbeEnabled = false;
        internal bool MemoryExplorerEnabled = false;
        internal bool UGUILayoutEnabled = false;
        internal bool RenderingDiagnosticsEnabled = false;
        internal bool AutoUpdateEnabled = false;
        internal string AutoUpdateCheckIntervalMinutes = "60";
        internal string WindowObservationTimeoutMs = "5000";
        internal string ModalCheckIntervalMs = "100";
        internal UPilotGeneralSettingsFields UnconfirmedFields { get; private set; }
        internal UPilotGeneralSettingsFields ApplyPendingFields { get; set; }

        internal void Reload(string path, out string downloadError, out string tokenError)
        {
            var loaded = UPilotUserSettings.Load(path, out downloadError);
            if (string.IsNullOrEmpty(downloadError)) RefreshDownloads(loaded);
            if (UPilotUserSettings.TryReadGithubApiToken(path, out var token, out tokenError)) RefreshToken(token);
        }

        internal void RefreshDownloads(UPilotUserSettingsData loaded)
        {
            if (CanRefresh(UPilotGeneralSettingsFields.SegmentSize) && long.TryParse(SegmentSizeKiB, NumberStyles.Integer, CultureInfo.InvariantCulture, out var size) &&
                size == SavedDownloads.maxSegmentSizeBytes / 1024)
            {
                SavedDownloads.maxSegmentSizeBytes = loaded.maxSegmentSizeBytes;
                SegmentSizeKiB = (loaded.maxSegmentSizeBytes / 1024).ToString(CultureInfo.InvariantCulture);
            }
            if (CanRefresh(UPilotGeneralSettingsFields.ConcurrentDownloads) && int.TryParse(ConcurrentDownloads, NumberStyles.Integer, CultureInfo.InvariantCulture, out var concurrent) &&
                concurrent == SavedDownloads.maxConcurrentSegmentRequests)
            {
                SavedDownloads.maxConcurrentSegmentRequests = loaded.maxConcurrentSegmentRequests;
                ConcurrentDownloads = loaded.maxConcurrentSegmentRequests.ToString(CultureInfo.InvariantCulture);
            }
            RefreshNumber(ref MainWindowRefreshMs, ref SavedDownloads.mainWindowRefreshMs, loaded.mainWindowRefreshMs, UPilotGeneralSettingsFields.MainWindowRefreshMs);
            RefreshNumber(ref DebugWindowRefreshMs, ref SavedDownloads.debugWindowRefreshMs, loaded.debugWindowRefreshMs, UPilotGeneralSettingsFields.DebugWindowRefreshMs);
            RefreshNumber(ref StepWindowRefreshMs, ref SavedDownloads.stepWindowRefreshMs, loaded.stepWindowRefreshMs, UPilotGeneralSettingsFields.StepWindowRefreshMs);
            RefreshNumber(ref ProfilerCaptureDefaultDurationSeconds, ref SavedDownloads.profilerCaptureDefaultDurationSeconds, loaded.profilerCaptureDefaultDurationSeconds, UPilotGeneralSettingsFields.ProfilerCaptureDefaultDurationSeconds);
            RefreshNumber(ref HeartbeatIntervalSeconds, ref SavedDownloads.heartbeatIntervalSeconds, loaded.heartbeatIntervalSeconds, UPilotGeneralSettingsFields.HeartbeatIntervalSeconds);
            RefreshNumber(ref HealthCheckIntervalSeconds, ref SavedDownloads.healthCheckIntervalSeconds, loaded.healthCheckIntervalSeconds, UPilotGeneralSettingsFields.HealthCheckIntervalSeconds);
            RefreshNumber(ref WatchdogIntervalSeconds, ref SavedDownloads.watchdogIntervalSeconds, loaded.watchdogIntervalSeconds, UPilotGeneralSettingsFields.WatchdogIntervalSeconds);
            RefreshNumber(ref BridgeReconnectDelaySeconds, ref SavedDownloads.bridgeReconnectDelaySeconds, loaded.bridgeReconnectDelaySeconds, UPilotGeneralSettingsFields.BridgeReconnectDelaySeconds);
            RefreshNumber(ref ServiceOperationTimeoutSeconds, ref SavedDownloads.serviceOperationTimeoutSeconds, loaded.serviceOperationTimeoutSeconds, UPilotGeneralSettingsFields.ServiceOperationTimeoutSeconds);
            RefreshNumber(ref PythonLaunchProbeTimeoutSeconds, ref SavedDownloads.pythonLaunchProbeTimeoutSeconds, loaded.pythonLaunchProbeTimeoutSeconds, UPilotGeneralSettingsFields.PythonLaunchProbeTimeoutSeconds);
            RefreshNumber(ref UpmRequestObservationTimeoutSeconds, ref SavedDownloads.upmRequestObservationTimeoutSeconds, loaded.upmRequestObservationTimeoutSeconds, UPilotGeneralSettingsFields.UpmRequestObservationTimeoutSeconds);
            RefreshNumber(ref UpmCompletionCheckIntervalMs, ref SavedDownloads.upmCompletionCheckIntervalMs, loaded.upmCompletionCheckIntervalMs, UPilotGeneralSettingsFields.UpmCompletionCheckIntervalMs);
            RefreshNumber(ref PackageUpdateRecoveryTimeoutSeconds, ref SavedDownloads.packageUpdateRecoveryTimeoutSeconds, loaded.packageUpdateRecoveryTimeoutSeconds, UPilotGeneralSettingsFields.PackageUpdateRecoveryTimeoutSeconds);
            RefreshNumber(ref UpdateCenterPostOperationDelaySeconds, ref SavedDownloads.updateCenterPostOperationDelaySeconds, loaded.updateCenterPostOperationDelaySeconds, UPilotGeneralSettingsFields.UpdateCenterPostOperationDelaySeconds);
            RefreshNumber(ref AutoUpdateCheckIntervalMinutes, ref SavedDownloads.autoUpdateCheckIntervalMinutes, loaded.autoUpdateCheckIntervalMinutes, UPilotGeneralSettingsFields.AutoUpdateCheckIntervalMinutes);
            if (CanRefresh(UPilotGeneralSettingsFields.AutoUpdateEnabled) && AutoUpdateEnabled == SavedDownloads.autoUpdateEnabled)
                AutoUpdateEnabled = SavedDownloads.autoUpdateEnabled = loaded.autoUpdateEnabled;
            if (CanRefresh(UPilotGeneralSettingsFields.ConsoleCopyEnabled) && ConsoleCopyEnabled == SavedDownloads.consoleCopyEnabled)
                ConsoleCopyEnabled = SavedDownloads.consoleCopyEnabled = loaded.consoleCopyEnabled;
            if (CanRefresh(UPilotGeneralSettingsFields.HierarchyToolsEnabled) && HierarchyToolsEnabled == SavedDownloads.hierarchyToolsEnabled)
                HierarchyToolsEnabled = SavedDownloads.hierarchyToolsEnabled = loaded.hierarchyToolsEnabled;
            if (CanRefresh(UPilotGeneralSettingsFields.RendererSortingEnabled) && RendererSortingEnabled == SavedDownloads.rendererSortingEnabled)
                RendererSortingEnabled = SavedDownloads.rendererSortingEnabled = loaded.rendererSortingEnabled;
            if (CanRefresh(UPilotGeneralSettingsFields.AssetProbeEnabled) && AssetProbeEnabled == SavedDownloads.assetProbeEnabled)
                AssetProbeEnabled = SavedDownloads.assetProbeEnabled = loaded.assetProbeEnabled;
            if (CanRefresh(UPilotGeneralSettingsFields.MemoryExplorerEnabled) && MemoryExplorerEnabled == SavedDownloads.memoryExplorerEnabled)
                MemoryExplorerEnabled = SavedDownloads.memoryExplorerEnabled = loaded.memoryExplorerEnabled;
            if (CanRefresh(UPilotGeneralSettingsFields.UGUILayoutEnabled) && UGUILayoutEnabled == SavedDownloads.uguiLayoutEnabled)
                UGUILayoutEnabled = SavedDownloads.uguiLayoutEnabled = loaded.uguiLayoutEnabled;
            if (CanRefresh(UPilotGeneralSettingsFields.RenderingDiagnosticsEnabled) && RenderingDiagnosticsEnabled == SavedDownloads.renderingDiagnosticsEnabled)
                RenderingDiagnosticsEnabled = SavedDownloads.renderingDiagnosticsEnabled = loaded.renderingDiagnosticsEnabled;
            // Saving either window field submits the pair; keep their original baselines together.
            if (IsUnchangedNumber(WindowObservationTimeoutMs, SavedDownloads.windowObservationTimeoutMs, UPilotGeneralSettingsFields.WindowObservationTimeoutMs) &&
                IsUnchangedNumber(ModalCheckIntervalMs, SavedDownloads.modalCheckIntervalMs, UPilotGeneralSettingsFields.ModalCheckIntervalMs))
            {
                RefreshNumber(ref WindowObservationTimeoutMs, ref SavedDownloads.windowObservationTimeoutMs, loaded.windowObservationTimeoutMs, UPilotGeneralSettingsFields.WindowObservationTimeoutMs);
                RefreshNumber(ref ModalCheckIntervalMs, ref SavedDownloads.modalCheckIntervalMs, loaded.modalCheckIntervalMs, UPilotGeneralSettingsFields.ModalCheckIntervalMs);
            }
            if (CanRefresh(UPilotGeneralSettingsFields.LogToUnityConsole) && LogToUnityConsole == SavedDownloads.logToUnityConsole)
                LogToUnityConsole = SavedDownloads.logToUnityConsole = loaded.logToUnityConsole;
            if (CanRefresh(UPilotGeneralSettingsFields.UnsavedScenePolicy) &&
                UPilotUserSettings.TryNormalizeUnsavedScenePolicy(UnsavedScenePolicy, out var policy) && policy == SavedDownloads.unsavedScenePolicy)
                UnsavedScenePolicy = SavedDownloads.unsavedScenePolicy = loaded.unsavedScenePolicy;
            if (CanRefresh(UPilotGeneralSettingsFields.QueueCleanupAuthorization) && AiQueueCleanupAllowed == SavedDownloads.aiQueueCleanupAllowed)
                AiQueueCleanupAllowed = SavedDownloads.aiQueueCleanupAllowed = loaded.aiQueueCleanupAllowed;
            if (CanRefresh(UPilotGeneralSettingsFields.AgentAuthorization) && UPilotAutomationAuthorizationConfig.ValuesEqual(AgentAuthorization, SavedDownloads.agentAuthorization))
            {
                AgentAuthorization = loaded.agentAuthorization.Clone();
                SavedDownloads.agentAuthorization = loaded.agentAuthorization.Clone();
            }
        }

        private bool CanRefresh(UPilotGeneralSettingsFields field) => ((UnconfirmedFields | ApplyPendingFields) & field) == 0;
        private bool IsUnchangedNumber(string draft, int baseline, UPilotGeneralSettingsFields field) =>
            CanRefresh(field) && int.TryParse(draft, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value == baseline;

        private void RefreshNumber(ref string draft, ref int baseline, int loaded, UPilotGeneralSettingsFields field)
        {
            if (!CanRefresh(field) || !int.TryParse(draft, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) || value != baseline) return;
            baseline = loaded;
            draft = loaded.ToString(CultureInfo.InvariantCulture);
        }

        internal void RefreshToken(string loaded)
        {
            if (!CanRefresh(UPilotGeneralSettingsFields.GithubToken) || !string.Equals((GithubToken ?? "").Trim(), SavedGithubToken, StringComparison.Ordinal)) return;
            GithubToken = SavedGithubToken = loaded;
        }

        internal UPilotGeneralSettingsFields GetChanges(out UPilotUserSettingsData candidate, out string token)
        {
            if (!long.TryParse(SegmentSizeKiB, NumberStyles.Integer, CultureInfo.InvariantCulture, out var size) ||
                !int.TryParse(ConcurrentDownloads, NumberStyles.Integer, CultureInfo.InvariantCulture, out var concurrent))
                throw new ArgumentException("分片大小上限和最大并发下载数必须是范围内的正整数。");
            candidate = new UPilotUserSettingsData
            {
                maxSegmentSizeBytes = checked(size * 1024),
                maxConcurrentSegmentRequests = concurrent,
                mainWindowRefreshMs = ParseNumber(MainWindowRefreshMs, "主窗口刷新间隔"),
                debugWindowRefreshMs = ParseNumber(DebugWindowRefreshMs, "高级设置窗口刷新间隔"),
                stepWindowRefreshMs = ParseNumber(StepWindowRefreshMs, "Step 窗口刷新间隔"),
                logToUnityConsole = LogToUnityConsole,
                profilerCaptureDefaultDurationSeconds = ParseNumber(ProfilerCaptureDefaultDurationSeconds, "Profiler 默认采集时长"),
                unsavedScenePolicy = UPilotUserSettings.NormalizeUnsavedScenePolicyStrict(UnsavedScenePolicy),
                aiQueueCleanupAllowed = AiQueueCleanupAllowed,
                agentAuthorization = AgentAuthorization?.Clone(),
                heartbeatIntervalSeconds = ParseNumber(HeartbeatIntervalSeconds, "heartbeatIntervalSeconds"),
                healthCheckIntervalSeconds = ParseNumber(HealthCheckIntervalSeconds, "healthCheckIntervalSeconds"),
                watchdogIntervalSeconds = ParseNumber(WatchdogIntervalSeconds, "watchdogIntervalSeconds"),
                bridgeReconnectDelaySeconds = ParseNumber(BridgeReconnectDelaySeconds, "bridgeReconnectDelaySeconds"),
                serviceOperationTimeoutSeconds = ParseNumber(ServiceOperationTimeoutSeconds, "serviceOperationTimeoutSeconds"),
                pythonLaunchProbeTimeoutSeconds = ParseNumber(PythonLaunchProbeTimeoutSeconds, "pythonLaunchProbeTimeoutSeconds"),
                upmRequestObservationTimeoutSeconds = ParseNumber(UpmRequestObservationTimeoutSeconds, "upmRequestObservationTimeoutSeconds"),
                upmCompletionCheckIntervalMs = ParseNumber(UpmCompletionCheckIntervalMs, "upmCompletionCheckIntervalMs"),
                packageUpdateRecoveryTimeoutSeconds = ParseNumber(PackageUpdateRecoveryTimeoutSeconds, "packageUpdateRecoveryTimeoutSeconds"),
                updateCenterPostOperationDelaySeconds = ParseNumber(UpdateCenterPostOperationDelaySeconds, "updateCenterPostOperationDelaySeconds"),
                consoleCopyEnabled = ConsoleCopyEnabled,
                hierarchyToolsEnabled = HierarchyToolsEnabled,
                rendererSortingEnabled = RendererSortingEnabled,
                assetProbeEnabled = AssetProbeEnabled,
                memoryExplorerEnabled = MemoryExplorerEnabled,
                uguiLayoutEnabled = UGUILayoutEnabled,
                renderingDiagnosticsEnabled = RenderingDiagnosticsEnabled,
                autoUpdateEnabled = AutoUpdateEnabled,
                autoUpdateCheckIntervalMinutes = ParseNumber(AutoUpdateCheckIntervalMinutes, "自动检查更新间隔"),
                windowObservationTimeoutMs = ParseNumber(WindowObservationTimeoutMs, "windowObservationTimeoutMs"),
                modalCheckIntervalMs = ParseNumber(ModalCheckIntervalMs, "modalCheckIntervalMs"),
            };
            token = (GithubToken ?? "").Trim();
            var fields = UPilotGeneralSettingsFields.None;
            if (candidate.maxSegmentSizeBytes != SavedDownloads.maxSegmentSizeBytes) fields |= UPilotGeneralSettingsFields.SegmentSize;
            if (candidate.maxConcurrentSegmentRequests != SavedDownloads.maxConcurrentSegmentRequests) fields |= UPilotGeneralSettingsFields.ConcurrentDownloads;
            if (!string.Equals(token, SavedGithubToken, StringComparison.Ordinal)) fields |= UPilotGeneralSettingsFields.GithubToken;
            if (candidate.mainWindowRefreshMs != SavedDownloads.mainWindowRefreshMs) fields |= UPilotGeneralSettingsFields.MainWindowRefreshMs;
            if (candidate.debugWindowRefreshMs != SavedDownloads.debugWindowRefreshMs) fields |= UPilotGeneralSettingsFields.DebugWindowRefreshMs;
            if (candidate.stepWindowRefreshMs != SavedDownloads.stepWindowRefreshMs) fields |= UPilotGeneralSettingsFields.StepWindowRefreshMs;
            if (candidate.logToUnityConsole != SavedDownloads.logToUnityConsole) fields |= UPilotGeneralSettingsFields.LogToUnityConsole;
            if (candidate.profilerCaptureDefaultDurationSeconds != SavedDownloads.profilerCaptureDefaultDurationSeconds) fields |= UPilotGeneralSettingsFields.ProfilerCaptureDefaultDurationSeconds;
            if (candidate.unsavedScenePolicy != SavedDownloads.unsavedScenePolicy) fields |= UPilotGeneralSettingsFields.UnsavedScenePolicy;
            if (candidate.aiQueueCleanupAllowed != SavedDownloads.aiQueueCleanupAllowed) fields |= UPilotGeneralSettingsFields.QueueCleanupAuthorization;
            if (!UPilotAutomationAuthorizationConfig.ValuesEqual(candidate.agentAuthorization, SavedDownloads.agentAuthorization)) fields |= UPilotGeneralSettingsFields.AgentAuthorization;
            if (candidate.heartbeatIntervalSeconds != SavedDownloads.heartbeatIntervalSeconds) fields |= UPilotGeneralSettingsFields.HeartbeatIntervalSeconds;
            if (candidate.healthCheckIntervalSeconds != SavedDownloads.healthCheckIntervalSeconds) fields |= UPilotGeneralSettingsFields.HealthCheckIntervalSeconds;
            if (candidate.watchdogIntervalSeconds != SavedDownloads.watchdogIntervalSeconds) fields |= UPilotGeneralSettingsFields.WatchdogIntervalSeconds;
            if (candidate.bridgeReconnectDelaySeconds != SavedDownloads.bridgeReconnectDelaySeconds) fields |= UPilotGeneralSettingsFields.BridgeReconnectDelaySeconds;
            if (candidate.serviceOperationTimeoutSeconds != SavedDownloads.serviceOperationTimeoutSeconds) fields |= UPilotGeneralSettingsFields.ServiceOperationTimeoutSeconds;
            if (candidate.pythonLaunchProbeTimeoutSeconds != SavedDownloads.pythonLaunchProbeTimeoutSeconds) fields |= UPilotGeneralSettingsFields.PythonLaunchProbeTimeoutSeconds;
            if (candidate.upmRequestObservationTimeoutSeconds != SavedDownloads.upmRequestObservationTimeoutSeconds) fields |= UPilotGeneralSettingsFields.UpmRequestObservationTimeoutSeconds;
            if (candidate.upmCompletionCheckIntervalMs != SavedDownloads.upmCompletionCheckIntervalMs) fields |= UPilotGeneralSettingsFields.UpmCompletionCheckIntervalMs;
            if (candidate.packageUpdateRecoveryTimeoutSeconds != SavedDownloads.packageUpdateRecoveryTimeoutSeconds) fields |= UPilotGeneralSettingsFields.PackageUpdateRecoveryTimeoutSeconds;
            if (candidate.updateCenterPostOperationDelaySeconds != SavedDownloads.updateCenterPostOperationDelaySeconds) fields |= UPilotGeneralSettingsFields.UpdateCenterPostOperationDelaySeconds;
            if (candidate.consoleCopyEnabled != SavedDownloads.consoleCopyEnabled) fields |= UPilotGeneralSettingsFields.ConsoleCopyEnabled;
            if (candidate.hierarchyToolsEnabled != SavedDownloads.hierarchyToolsEnabled) fields |= UPilotGeneralSettingsFields.HierarchyToolsEnabled;
            if (candidate.rendererSortingEnabled != SavedDownloads.rendererSortingEnabled) fields |= UPilotGeneralSettingsFields.RendererSortingEnabled;
            if (candidate.assetProbeEnabled != SavedDownloads.assetProbeEnabled) fields |= UPilotGeneralSettingsFields.AssetProbeEnabled;
            if (candidate.memoryExplorerEnabled != SavedDownloads.memoryExplorerEnabled) fields |= UPilotGeneralSettingsFields.MemoryExplorerEnabled;
            if (candidate.uguiLayoutEnabled != SavedDownloads.uguiLayoutEnabled) fields |= UPilotGeneralSettingsFields.UGUILayoutEnabled;
            if (candidate.renderingDiagnosticsEnabled != SavedDownloads.renderingDiagnosticsEnabled) fields |= UPilotGeneralSettingsFields.RenderingDiagnosticsEnabled;
            if (candidate.autoUpdateEnabled != SavedDownloads.autoUpdateEnabled) fields |= UPilotGeneralSettingsFields.AutoUpdateEnabled;
            if (candidate.autoUpdateCheckIntervalMinutes != SavedDownloads.autoUpdateCheckIntervalMinutes) fields |= UPilotGeneralSettingsFields.AutoUpdateCheckIntervalMinutes;
            if (candidate.windowObservationTimeoutMs != SavedDownloads.windowObservationTimeoutMs) fields |= UPilotGeneralSettingsFields.WindowObservationTimeoutMs;
            if (candidate.modalCheckIntervalMs != SavedDownloads.modalCheckIntervalMs) fields |= UPilotGeneralSettingsFields.ModalCheckIntervalMs;
            UPilotUserSettings.ValidateGeneralSettings(candidate, token, UPilotGeneralSettingsFields.All);
            return UPilotUserSettings.ExpandPairedFields(fields | UnconfirmedFields);
        }

        private static int ParseNumber(string text, string label) => int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value : throw new ArgumentException(label + "必须是范围内的整数。");

        internal bool TrySave(string path, out UPilotGeneralSettingsFields saved, out string error, Action beforeReadBack = null)
        {
            saved = UPilotGeneralSettingsFields.None;
            var fields = GetChanges(out var candidate, out var token);
            if (!UPilotUserSettings.TrySaveGeneralSettings(path, candidate, token, fields, out error, beforeReadBack))
            {
                UnconfirmedFields |= fields;
                return false;
            }
            if ((fields & UPilotGeneralSettingsFields.SegmentSize) != 0)
            {
                SavedDownloads.maxSegmentSizeBytes = candidate.maxSegmentSizeBytes;
                SegmentSizeKiB = (candidate.maxSegmentSizeBytes / 1024).ToString(CultureInfo.InvariantCulture);
            }
            if ((fields & UPilotGeneralSettingsFields.ConcurrentDownloads) != 0)
            {
                SavedDownloads.maxConcurrentSegmentRequests = candidate.maxConcurrentSegmentRequests;
                ConcurrentDownloads = candidate.maxConcurrentSegmentRequests.ToString(CultureInfo.InvariantCulture);
            }
            if ((fields & UPilotGeneralSettingsFields.GithubToken) != 0) GithubToken = SavedGithubToken = token;
            CommitNumber(ref MainWindowRefreshMs, ref SavedDownloads.mainWindowRefreshMs, candidate.mainWindowRefreshMs, fields, UPilotGeneralSettingsFields.MainWindowRefreshMs);
            CommitNumber(ref DebugWindowRefreshMs, ref SavedDownloads.debugWindowRefreshMs, candidate.debugWindowRefreshMs, fields, UPilotGeneralSettingsFields.DebugWindowRefreshMs);
            CommitNumber(ref StepWindowRefreshMs, ref SavedDownloads.stepWindowRefreshMs, candidate.stepWindowRefreshMs, fields, UPilotGeneralSettingsFields.StepWindowRefreshMs);
            CommitNumber(ref ProfilerCaptureDefaultDurationSeconds, ref SavedDownloads.profilerCaptureDefaultDurationSeconds, candidate.profilerCaptureDefaultDurationSeconds, fields, UPilotGeneralSettingsFields.ProfilerCaptureDefaultDurationSeconds);
            CommitNumber(ref HeartbeatIntervalSeconds, ref SavedDownloads.heartbeatIntervalSeconds, candidate.heartbeatIntervalSeconds, fields, UPilotGeneralSettingsFields.HeartbeatIntervalSeconds);
            CommitNumber(ref HealthCheckIntervalSeconds, ref SavedDownloads.healthCheckIntervalSeconds, candidate.healthCheckIntervalSeconds, fields, UPilotGeneralSettingsFields.HealthCheckIntervalSeconds);
            CommitNumber(ref WatchdogIntervalSeconds, ref SavedDownloads.watchdogIntervalSeconds, candidate.watchdogIntervalSeconds, fields, UPilotGeneralSettingsFields.WatchdogIntervalSeconds);
            CommitNumber(ref BridgeReconnectDelaySeconds, ref SavedDownloads.bridgeReconnectDelaySeconds, candidate.bridgeReconnectDelaySeconds, fields, UPilotGeneralSettingsFields.BridgeReconnectDelaySeconds);
            CommitNumber(ref ServiceOperationTimeoutSeconds, ref SavedDownloads.serviceOperationTimeoutSeconds, candidate.serviceOperationTimeoutSeconds, fields, UPilotGeneralSettingsFields.ServiceOperationTimeoutSeconds);
            CommitNumber(ref PythonLaunchProbeTimeoutSeconds, ref SavedDownloads.pythonLaunchProbeTimeoutSeconds, candidate.pythonLaunchProbeTimeoutSeconds, fields, UPilotGeneralSettingsFields.PythonLaunchProbeTimeoutSeconds);
            CommitNumber(ref UpmRequestObservationTimeoutSeconds, ref SavedDownloads.upmRequestObservationTimeoutSeconds, candidate.upmRequestObservationTimeoutSeconds, fields, UPilotGeneralSettingsFields.UpmRequestObservationTimeoutSeconds);
            CommitNumber(ref UpmCompletionCheckIntervalMs, ref SavedDownloads.upmCompletionCheckIntervalMs, candidate.upmCompletionCheckIntervalMs, fields, UPilotGeneralSettingsFields.UpmCompletionCheckIntervalMs);
            CommitNumber(ref PackageUpdateRecoveryTimeoutSeconds, ref SavedDownloads.packageUpdateRecoveryTimeoutSeconds, candidate.packageUpdateRecoveryTimeoutSeconds, fields, UPilotGeneralSettingsFields.PackageUpdateRecoveryTimeoutSeconds);
            CommitNumber(ref UpdateCenterPostOperationDelaySeconds, ref SavedDownloads.updateCenterPostOperationDelaySeconds, candidate.updateCenterPostOperationDelaySeconds, fields, UPilotGeneralSettingsFields.UpdateCenterPostOperationDelaySeconds);
            CommitNumber(ref AutoUpdateCheckIntervalMinutes, ref SavedDownloads.autoUpdateCheckIntervalMinutes, candidate.autoUpdateCheckIntervalMinutes, fields, UPilotGeneralSettingsFields.AutoUpdateCheckIntervalMinutes);
            if ((fields & UPilotGeneralSettingsFields.ConsoleCopyEnabled) != 0) SavedDownloads.consoleCopyEnabled = candidate.consoleCopyEnabled;
            if ((fields & UPilotGeneralSettingsFields.HierarchyToolsEnabled) != 0) SavedDownloads.hierarchyToolsEnabled = candidate.hierarchyToolsEnabled;
            if ((fields & UPilotGeneralSettingsFields.RendererSortingEnabled) != 0) SavedDownloads.rendererSortingEnabled = candidate.rendererSortingEnabled;
            if ((fields & UPilotGeneralSettingsFields.AssetProbeEnabled) != 0) SavedDownloads.assetProbeEnabled = candidate.assetProbeEnabled;
            if ((fields & UPilotGeneralSettingsFields.MemoryExplorerEnabled) != 0) SavedDownloads.memoryExplorerEnabled = candidate.memoryExplorerEnabled;
            if ((fields & UPilotGeneralSettingsFields.UGUILayoutEnabled) != 0) SavedDownloads.uguiLayoutEnabled = candidate.uguiLayoutEnabled;
            if ((fields & UPilotGeneralSettingsFields.RenderingDiagnosticsEnabled) != 0) SavedDownloads.renderingDiagnosticsEnabled = candidate.renderingDiagnosticsEnabled;
            if ((fields & UPilotGeneralSettingsFields.AutoUpdateEnabled) != 0) SavedDownloads.autoUpdateEnabled = AutoUpdateEnabled;
            CommitNumber(ref WindowObservationTimeoutMs, ref SavedDownloads.windowObservationTimeoutMs, candidate.windowObservationTimeoutMs, fields, UPilotGeneralSettingsFields.WindowObservationTimeoutMs);
            CommitNumber(ref ModalCheckIntervalMs, ref SavedDownloads.modalCheckIntervalMs, candidate.modalCheckIntervalMs, fields, UPilotGeneralSettingsFields.ModalCheckIntervalMs);
            if ((fields & UPilotGeneralSettingsFields.LogToUnityConsole) != 0) SavedDownloads.logToUnityConsole = LogToUnityConsole;
            if ((fields & UPilotGeneralSettingsFields.UnsavedScenePolicy) != 0)
                UnsavedScenePolicy = SavedDownloads.unsavedScenePolicy = candidate.unsavedScenePolicy;
            if ((fields & UPilotGeneralSettingsFields.QueueCleanupAuthorization) != 0) SavedDownloads.aiQueueCleanupAllowed = AiQueueCleanupAllowed;
            if ((fields & UPilotGeneralSettingsFields.AgentAuthorization) != 0)
            {
                AgentAuthorization = candidate.agentAuthorization.Clone();
                SavedDownloads.agentAuthorization = candidate.agentAuthorization.Clone();
            }
            UnconfirmedFields &= ~fields;
            saved = fields;
            return true;
        }

        private static void CommitNumber(ref string draft, ref int baseline, int value, UPilotGeneralSettingsFields selected, UPilotGeneralSettingsFields field)
        {
            if ((selected & field) == 0) return;
            baseline = value;
            draft = value.ToString(CultureInfo.InvariantCulture);
        }
    }

    internal static class UPilotUserSettings
    {
        private static readonly object WriteLock = new object();
        internal static string ConfigPath
        {
            get
            {
                if (UPilotUserPreferences.PathOverride != null) return UPilotUserPreferences.PathOverride;
                var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                return string.IsNullOrWhiteSpace(profile) ? "" : Path.Combine(profile, ".upilot", "settings.json");
            }
        }

        internal static UPilotDefaultPython ReadDefaultPython(string path = null)
        {
            try { return ReadDefaultPython(ReadDocument(path ?? ConfigPath)); }
            catch (Exception error)
            {
                Logger.ReportFailure("SETUP", "无法读取本机默认 Python", error);
                return null;
            }
        }

        private static UPilotDefaultPython ReadDefaultPython(XElement root)
        {
            var field = FindProperty(root, "defaultPython");
            if ((string)field?.Attribute("type") != "object") return null;
            string Read(string name)
            {
                var element = FindProperty(field, name);
                return (string)element?.Attribute("type") == "string" ? element.Value : "";
            }
            return new UPilotDefaultPython {
                basePythonPath = Read("basePythonPath"), version = Read("version"), runtimePath = Read("runtimePath"),
                lockSha256 = Read("lockSha256"), platform = Read("platform"), architecture = Read("architecture")
            };
        }

        internal static void SaveDefaultPython(string path, UPilotDefaultPython candidate, bool replace, UPilotDefaultPython rejected = null)
        {
            if (candidate?.IsAvailable != true) return;
            var json = JsonUtility.ToJson(candidate);
            Update(path, root =>
            {
                var current = ReadDefaultPython(root);
                if (!replace && current?.IsAvailable == true)
                {
                    var defaultRejected = rejected != null && JsonUtility.ToJson(current) == JsonUtility.ToJson(rejected);
                    var sameBase = UPilotIdentityPaths.SamePath(current.basePythonPath, candidate.basePythonPath);
                    if (!defaultRejected && (!sameBase || File.Exists(current.runtimePath))) return false;
                }
                if (current != null && JsonUtility.ToJson(current) == json) return false;
                SetProperty(root, "defaultPython", ParseDocument(json));
                return true;
            }, () =>
            {
                if (JsonUtility.ToJson(ReadDefaultPython(ReadDocument(path, requireExisting: true))) != json)
                    throw new IOException("本机默认 Python 回读不匹配。");
            });
        }

        internal static UPilotUserSettingsData Load(out string error) => Load(ConfigPath, out error);

        internal static UPilotUserSettingsData Load(string path, out string error)
        {
            var settings = new UPilotUserSettingsData();
            XElement root;
            error = "";
            try { root = ReadDocument(path); }
            catch (Exception ex)
            {
                ReportReadFallback("load", path, "githubApiToken,maxSegmentSizeBytes,maxConcurrentSegmentRequests,mainWindowRefreshMs,debugWindowRefreshMs,stepWindowRefreshMs,logToUnityConsole,profilerCaptureDefaultDurationSeconds,unsavedScenePolicy,heartbeatIntervalSeconds,healthCheckIntervalSeconds,watchdogIntervalSeconds,bridgeReconnectDelaySeconds,serviceOperationTimeoutSeconds,pythonLaunchProbeTimeoutSeconds,upmRequestObservationTimeoutSeconds,upmCompletionCheckIntervalMs,packageUpdateRecoveryTimeoutSeconds,updateCenterPostOperationDelaySeconds,windowObservationTimeoutMs,modalCheckIntervalMs,autoUpdateEnabled,autoUpdateCheckIntervalMinutes,aiQueueCleanupAllowed,agentAuthorization,consoleCopyEnabled,hierarchyToolsEnabled,rendererSortingEnabled,assetProbeEnabled,memoryExplorerEnabled,uguiLayoutEnabled,renderingDiagnosticsEnabled",
                    "GitHub Token 空字符串（匿名请求）、512 KiB、最大并发数 8、刷新 400/300/1000 ms、Console 同步开启、Profiler 30 秒、未保存场景 block; heartbeatIntervalSeconds=3, healthCheckIntervalSeconds=20, watchdogIntervalSeconds=2, bridgeReconnectDelaySeconds=1, serviceOperationTimeoutSeconds=120, pythonLaunchProbeTimeoutSeconds=15, upmRequestObservationTimeoutSeconds=600, upmCompletionCheckIntervalMs=100, packageUpdateRecoveryTimeoutSeconds=600, updateCenterPostOperationDelaySeconds=10, windowObservationTimeoutMs=5000, modalCheckIntervalMs=100, autoUpdateEnabled=false, autoUpdateCheckIntervalMinutes=60, aiQueueCleanupAllowed=true, agentAuthorization=默认启用当前既定 13 项权限, consoleCopyEnabled=false, hierarchyToolsEnabled=true, rendererSortingEnabled=false, assetProbeEnabled=false, memoryExplorerEnabled=false, uguiLayoutEnabled=false, renderingDiagnosticsEnabled=false", ex, out error);
                settings.githubApiTokenReadFailed = true;
                return settings;
            }

            // A valid document can contain one bad field. Assign only validated values
            // so callers can always create usable options without discarding good fields.
            try
            {
                var field = FindProperty(root, "maxSegmentSizeBytes");
                if (field != null)
                {
                    var candidate = new UPilotUserSettingsData { maxSegmentSizeBytes = ReadInteger(field, "maxSegmentSizeBytes") };
                    Validate(candidate, UPilotGeneralSettingsFields.SegmentSize);
                    settings.maxSegmentSizeBytes = candidate.maxSegmentSizeBytes;
                }
            }
            catch (Exception ex)
            {
                ReportReadFallback("load", path, "maxSegmentSizeBytes", "512 KiB", ex, out error);
            }
            try
            {
                var field = FindProperty(root, "maxConcurrentSegmentRequests");
                if (field != null)
                {
                    var candidate = new UPilotUserSettingsData
                    {
                        maxConcurrentSegmentRequests = checked((int)ReadInteger(field, "maxConcurrentSegmentRequests")),
                    };
                    Validate(candidate, UPilotGeneralSettingsFields.ConcurrentDownloads);
                    settings.maxConcurrentSegmentRequests = candidate.maxConcurrentSegmentRequests;
                }
            }
            catch (Exception ex)
            {
                ReportReadFallback("load", path, "maxConcurrentSegmentRequests", "8", ex, out var fieldError);
                error = string.IsNullOrEmpty(error) ? fieldError : error + "\n" + fieldError;
            }
            settings.mainWindowRefreshMs = ReadOptionalInt(root, path, "mainWindowRefreshMs", 400, 100, 5000, out var preferenceError);
            error = CombineErrors(error, preferenceError);
            settings.debugWindowRefreshMs = ReadOptionalInt(root, path, "debugWindowRefreshMs", 300, 100, 5000, out preferenceError);
            error = CombineErrors(error, preferenceError);
            settings.stepWindowRefreshMs = ReadOptionalInt(root, path, "stepWindowRefreshMs", 1000, 100, 5000, out preferenceError);
            error = CombineErrors(error, preferenceError);
            settings.profilerCaptureDefaultDurationSeconds = ReadOptionalInt(root, path, "profilerCaptureDefaultDurationSeconds", 30, 1, 3600, out preferenceError);
            error = CombineErrors(error, preferenceError);
            try
            {
                var field = FindProperty(root, "logToUnityConsole");
                if (field != null) settings.logToUnityConsole = ReadBoolean(field, "logToUnityConsole");
            }
            catch (Exception ex)
            {
                ReportReadFallback("load", path, "logToUnityConsole", "true", ex, out preferenceError);
                error = CombineErrors(error, preferenceError);
            }
            try
            {
                var field = FindProperty(root, "unsavedScenePolicy");
                if (field != null) settings.unsavedScenePolicy = NormalizeUnsavedScenePolicyStrict(ReadString(field, "unsavedScenePolicy"));
            }
            catch (Exception ex)
            {
                ReportReadFallback("load", path, "unsavedScenePolicy", "block", ex, out preferenceError);
                error = CombineErrors(error, preferenceError);
            }
            settings.heartbeatIntervalSeconds = ReadOptionalInt(root, path, "heartbeatIntervalSeconds", 3, 1, 600, out preferenceError);
            error = CombineErrors(error, preferenceError);
            settings.healthCheckIntervalSeconds = ReadOptionalInt(root, path, "healthCheckIntervalSeconds", 20, 1, 600, out preferenceError);
            error = CombineErrors(error, preferenceError);
            settings.watchdogIntervalSeconds = ReadOptionalInt(root, path, "watchdogIntervalSeconds", 2, 1, 60, out preferenceError);
            error = CombineErrors(error, preferenceError);
            settings.bridgeReconnectDelaySeconds = ReadOptionalInt(root, path, "bridgeReconnectDelaySeconds", 1, 1, 60, out preferenceError);
            error = CombineErrors(error, preferenceError);
            settings.serviceOperationTimeoutSeconds = ReadOptionalInt(root, path, "serviceOperationTimeoutSeconds", 120, 30, 600, out preferenceError);
            settings.pythonLaunchProbeTimeoutSeconds = ReadOptionalInt(root, path, "pythonLaunchProbeTimeoutSeconds", UPilotUserSettingsData.DefaultPythonLaunchProbeTimeoutSeconds, 1, UPilotUserSettingsData.MaxPythonLaunchProbeTimeoutSeconds, out preferenceError);
            error = CombineErrors(error, preferenceError);
            settings.upmRequestObservationTimeoutSeconds = ReadOptionalInt(root, path, "upmRequestObservationTimeoutSeconds", 600, 30, 3600, out preferenceError);
            error = CombineErrors(error, preferenceError);
            settings.upmCompletionCheckIntervalMs = ReadOptionalInt(root, path, "upmCompletionCheckIntervalMs", 100, 50, 1000, out preferenceError);
            error = CombineErrors(error, preferenceError);
            settings.packageUpdateRecoveryTimeoutSeconds = ReadOptionalInt(root, path, "packageUpdateRecoveryTimeoutSeconds", 600, 30, 3600, out preferenceError);
            error = CombineErrors(error, preferenceError);
            settings.updateCenterPostOperationDelaySeconds = ReadOptionalInt(root, path, "updateCenterPostOperationDelaySeconds", 10, 1, 60, out preferenceError);
            error = CombineErrors(error, preferenceError);
            settings.autoUpdateCheckIntervalMinutes = ReadOptionalInt(root, path, "autoUpdateCheckIntervalMinutes", 60, 1, int.MaxValue, out preferenceError);
            error = CombineErrors(error, preferenceError);
            try
            {
                var field = FindProperty(root, "autoUpdateEnabled");
                if (field != null) settings.autoUpdateEnabled = ReadBoolean(field, "autoUpdateEnabled");
            }
            catch (Exception ex)
            {
                ReportReadFallback("load", path, "autoUpdateEnabled", "false", ex, out preferenceError);
                error = CombineErrors(error, preferenceError);
            }
            settings.consoleCopyEnabled = ReadOptionalBoolean(root, path, "consoleCopyEnabled", false, out preferenceError);
            error = CombineErrors(error, preferenceError);
            settings.hierarchyToolsEnabled = ReadOptionalBoolean(root, path, "hierarchyToolsEnabled", true, out preferenceError);
            error = CombineErrors(error, preferenceError);
            settings.rendererSortingEnabled = ReadOptionalBoolean(root, path, "rendererSortingEnabled", false, out preferenceError);
            error = CombineErrors(error, preferenceError);
            settings.assetProbeEnabled = ReadOptionalBoolean(root, path, "assetProbeEnabled", false, out preferenceError);
            error = CombineErrors(error, preferenceError);
            settings.memoryExplorerEnabled = ReadOptionalBoolean(root, path, "memoryExplorerEnabled", false, out preferenceError);
            error = CombineErrors(error, preferenceError);
            settings.uguiLayoutEnabled = ReadOptionalBoolean(root, path, "uguiLayoutEnabled", false, out preferenceError);
            error = CombineErrors(error, preferenceError);
            settings.renderingDiagnosticsEnabled = ReadOptionalBoolean(root, path, "renderingDiagnosticsEnabled", false, out preferenceError);
            error = CombineErrors(error, preferenceError);
            settings.windowObservationTimeoutMs = ReadOptionalInt(root, path, "windowObservationTimeoutMs", 5000, 500, 30000, out preferenceError);
            error = CombineErrors(error, preferenceError);
            settings.modalCheckIntervalMs = ReadOptionalInt(root, path, "modalCheckIntervalMs", 100, 50, 1000, out preferenceError);
            error = CombineErrors(error, preferenceError);
            try
            {
                if (settings.modalCheckIntervalMs > settings.windowObservationTimeoutMs / 2)
                    throw new InvalidDataException("modalCheckIntervalMs must not exceed windowObservationTimeoutMs / 2.");
            }
            catch (Exception ex)
            {
                settings.modalCheckIntervalMs = 100;
                ReportReadFallback("load", path, "modalCheckIntervalMs", "100", ex, out preferenceError);
                error = CombineErrors(error, preferenceError);
            }
            try
            {
                var field = FindProperty(root, "aiQueueCleanupAllowed");
                if (field != null) settings.aiQueueCleanupAllowed = ReadBoolean(field, "aiQueueCleanupAllowed");
            }
            catch (Exception ex)
            {
                ReportReadFallback("load", path, "aiQueueCleanupAllowed", "true", ex, out preferenceError);
                error = CombineErrors(error, preferenceError);
            }
            try
            {
                var field = FindProperty(root, "agentAuthorization");
                if (field != null) settings.agentAuthorization = ReadAgentAuthorization(field, false);
            }
            catch (Exception ex)
            {
                ReportReadFallback("load", path, "agentAuthorization", "默认启用当前既定 13 项权限", ex, out preferenceError);
                error = CombineErrors(error, preferenceError);
            }
            try { settings.githubApiToken = ReadGithubApiToken(root); }
            catch (Exception ex)
            {
                settings.githubApiTokenReadFailed = true;
                ReportReadFallback("load", path, "githubApiToken", "空字符串（匿名请求）", ex, out preferenceError);
                error = CombineErrors(error, preferenceError);
            }
            if (string.IsNullOrEmpty(error)) ReadFallbackRecovered("load", path);
            return settings;
        }

        private static string CombineErrors(string first, string second) => string.IsNullOrEmpty(second) ? first : string.IsNullOrEmpty(first) ? second : first + "\n" + second;

        private static int ReadOptionalInt(XElement root, string path, string name, int fallback, int min, int max, out string error)
        {
            error = "";
            try
            {
                var field = FindProperty(root, name);
                if (field == null) return fallback;
                var value = checked((int)ReadInteger(field, name));
                if (value < min || value > max) throw new InvalidDataException(name + " 超出允许范围。");
                return value;
            }
            catch (Exception ex)
            {
                ReportReadFallback("load", path, name, fallback.ToString(CultureInfo.InvariantCulture), ex, out error);
                return fallback;
            }
        }

        private static bool ReadOptionalBoolean(XElement root, string path, string name, bool fallback, out string error)
        {
            error = "";
            try
            {
                var field = FindProperty(root, name);
                return field == null ? fallback : ReadBoolean(field, name);
            }
            catch (Exception ex)
            {
                ReportReadFallback("load", path, name, fallback ? "true" : "false", ex, out error);
                return fallback;
            }
        }

        internal static bool ReadBoolean(XElement field, string name)
        {
            if ((string)field.Attribute("type") != "boolean" || !bool.TryParse(field.Value, out var value))
                throw new InvalidDataException(name + " 必须是布尔值。");
            return value;
        }

        private static string ReadString(XElement field, string name)
        {
            if ((string)field.Attribute("type") != "string") throw new InvalidDataException(name + " 必须是字符串。");
            return field.Value;
        }

        private static UPilotAutomationAuthorizationConfig ReadAgentAuthorization(XElement field, bool requireAll)
        {
            if ((string)field.Attribute("type") != "object") throw new InvalidDataException("agentAuthorization 必须是对象。");
            var result = UPilotAutomationAuthorizationConfig.CreateDefault();
            XElement Member(string name) => requireAll ? RequireProperty(field, name) : FindProperty(field, name);
            var scopes = Member("automationAuthorizationScopes");
            if (scopes != null)
            {
                if ((string)scopes.Attribute("type") != "array") throw new InvalidDataException("automationAuthorizationScopes 必须是数组。");
                result.automationAuthorizationScopes = scopes.Elements().Select(x => ReadString(x, "automationAuthorizationScopes")).ToArray();
            }
            var hash = Member("automationAuthorizationCatalogHash");
            if (hash != null) result.automationAuthorizationCatalogHash = ReadString(hash, "automationAuthorizationCatalogHash");
            var version = Member("automationAuthorizationScopeVersion");
            if (version != null) result.automationAuthorizationScopeVersion = checked((int)ReadInteger(version, "automationAuthorizationScopeVersion"));
            var approved = Member("automationAuthorizationApprovedAtUtc");
            if (approved != null) result.automationAuthorizationApprovedAtUtc = ReadString(approved, "automationAuthorizationApprovedAtUtc");
            ValidateAgentAuthorization(result);
            return result;
        }

        private static void ValidateAgentAuthorization(UPilotAutomationAuthorizationConfig authorization)
        {
            if (authorization == null || authorization.automationAuthorizationScopes == null ||
                authorization.automationAuthorizationCatalogHash == null || authorization.automationAuthorizationApprovedAtUtc == null ||
                authorization.automationAuthorizationScopeVersion < 0 || authorization.automationAuthorizationScopes.Any(string.IsNullOrWhiteSpace) ||
                authorization.automationAuthorizationScopes.Distinct(StringComparer.Ordinal).Count() != authorization.automationAuthorizationScopes.Length)
                throw new ArgumentException("agentAuthorization 授权配置无效。");
        }

        private static void WriteAgentAuthorization(XElement root, UPilotAutomationAuthorizationConfig authorization)
        {
            var existing = FindProperty(root, "agentAuthorization");
            var field = existing != null && (string)existing.Attribute("type") == "object"
                ? new XElement(existing) : new XElement("item", new XAttribute("type", "object"));
            SetProperty(field, "automationAuthorizationScopes", new XElement("item", new XAttribute("type", "array"),
                authorization.automationAuthorizationScopes.Select(x => new XElement("item", new XAttribute("type", "string"), x))));
            SetProperty(field, "automationAuthorizationCatalogHash", new XElement("item", new XAttribute("type", "string"), authorization.automationAuthorizationCatalogHash));
            SetProperty(field, "automationAuthorizationScopeVersion", Number(authorization.automationAuthorizationScopeVersion));
            SetProperty(field, "automationAuthorizationApprovedAtUtc", new XElement("item", new XAttribute("type", "string"), authorization.automationAuthorizationApprovedAtUtc));
            SetProperty(root, "agentAuthorization", field);
        }

        internal static bool TryNormalizeUnsavedScenePolicy(string value, out string policy)
        {
            var candidate = value?.Trim();
            policy = string.Equals(candidate, "block", StringComparison.OrdinalIgnoreCase) ? "block"
                : string.Equals(candidate, "autoSave", StringComparison.OrdinalIgnoreCase) ? "autoSave"
                : string.Equals(candidate, "ignore", StringComparison.OrdinalIgnoreCase) ? "ignore" : null;
            return policy != null;
        }

        internal static string NormalizeUnsavedScenePolicyStrict(string value) =>
            TryNormalizeUnsavedScenePolicy(value, out var policy) ? policy
                : throw new ArgumentException("unsavedScenePolicy 必须是 block、autoSave 或 ignore。");

        internal static bool TrySave(UPilotUserSettingsData settings, out string error) =>
            TrySave(ConfigPath, settings, out error);

        internal static bool TrySave(string path, UPilotUserSettingsData settings, out string error)
        {
            error = "";
            try
            {
                Validate(settings);
                Update(path, root =>
                {
                    SetProperty(root, "maxSegmentSizeBytes", Number(settings.maxSegmentSizeBytes));
                    SetProperty(root, "maxConcurrentSegmentRequests", Number(settings.maxConcurrentSegmentRequests));
                    return true;
                });
                return true;
            }
            catch (Exception ex)
            {
                ReportFailure("save", path, ex, out error);
                return false;
            }
        }

        internal static bool TryReadGithubApiToken(out string token, out string error) =>
            TryReadGithubApiToken(ConfigPath, out token, out error);

        // The settings page commits downloads and credentials in one atomic replacement.
        internal static bool TrySaveGeneralSettings(UPilotUserSettingsData settings, string draft,
            UPilotGeneralSettingsFields fields, out string error) =>
            TrySaveGeneralSettings(ConfigPath, settings, draft, fields, out error);

        internal static bool TrySaveGeneralSettings(string path, UPilotUserSettingsData settings, string draft,
            UPilotGeneralSettingsFields fields, out string error, Action beforeReadBack = null)
        {
            error = "";
            if (fields == UPilotGeneralSettingsFields.None) return true;
            fields = ExpandPairedFields(fields);
            try
            {
                if ((fields & ~UPilotGeneralSettingsFields.All) != 0) throw new ArgumentOutOfRangeException(nameof(fields));
                var candidate = (draft ?? "").Trim();
                ValidateGeneralSettings(settings, candidate, fields);
                Update(path, root =>
                {
                    if ((fields & UPilotGeneralSettingsFields.SegmentSize) != 0)
                    {
                        FindProperty(root, "maxSegmentSizeBytes");
                        SetProperty(root, "maxSegmentSizeBytes", Number(settings.maxSegmentSizeBytes));
                    }
                    if ((fields & UPilotGeneralSettingsFields.ConcurrentDownloads) != 0)
                    {
                        FindProperty(root, "maxConcurrentSegmentRequests");
                        SetProperty(root, "maxConcurrentSegmentRequests", Number(settings.maxConcurrentSegmentRequests));
                    }
                    if ((fields & UPilotGeneralSettingsFields.GithubToken) != 0)
                    {
                        FindProperty(root, "githubApiToken");
                        SetProperty(root, "githubApiToken", new XElement("item", new XAttribute("type", "string"), candidate));
                    }
                    WriteSelected(root, "mainWindowRefreshMs", settings.mainWindowRefreshMs, fields, UPilotGeneralSettingsFields.MainWindowRefreshMs);
                    WriteSelected(root, "debugWindowRefreshMs", settings.debugWindowRefreshMs, fields, UPilotGeneralSettingsFields.DebugWindowRefreshMs);
                    WriteSelected(root, "stepWindowRefreshMs", settings.stepWindowRefreshMs, fields, UPilotGeneralSettingsFields.StepWindowRefreshMs);
                    WriteSelected(root, "profilerCaptureDefaultDurationSeconds", settings.profilerCaptureDefaultDurationSeconds, fields, UPilotGeneralSettingsFields.ProfilerCaptureDefaultDurationSeconds);
                    WriteSelected(root, "heartbeatIntervalSeconds", settings.heartbeatIntervalSeconds, fields, UPilotGeneralSettingsFields.HeartbeatIntervalSeconds);
                    WriteSelected(root, "healthCheckIntervalSeconds", settings.healthCheckIntervalSeconds, fields, UPilotGeneralSettingsFields.HealthCheckIntervalSeconds);
                    WriteSelected(root, "watchdogIntervalSeconds", settings.watchdogIntervalSeconds, fields, UPilotGeneralSettingsFields.WatchdogIntervalSeconds);
                    WriteSelected(root, "bridgeReconnectDelaySeconds", settings.bridgeReconnectDelaySeconds, fields, UPilotGeneralSettingsFields.BridgeReconnectDelaySeconds);
                    WriteSelected(root, "serviceOperationTimeoutSeconds", settings.serviceOperationTimeoutSeconds, fields, UPilotGeneralSettingsFields.ServiceOperationTimeoutSeconds);
                    WriteSelected(root, "pythonLaunchProbeTimeoutSeconds", settings.pythonLaunchProbeTimeoutSeconds, fields, UPilotGeneralSettingsFields.PythonLaunchProbeTimeoutSeconds);
                    WriteSelected(root, "upmRequestObservationTimeoutSeconds", settings.upmRequestObservationTimeoutSeconds, fields, UPilotGeneralSettingsFields.UpmRequestObservationTimeoutSeconds);
                    WriteSelected(root, "upmCompletionCheckIntervalMs", settings.upmCompletionCheckIntervalMs, fields, UPilotGeneralSettingsFields.UpmCompletionCheckIntervalMs);
                    WriteSelected(root, "packageUpdateRecoveryTimeoutSeconds", settings.packageUpdateRecoveryTimeoutSeconds, fields, UPilotGeneralSettingsFields.PackageUpdateRecoveryTimeoutSeconds);
                    WriteSelected(root, "updateCenterPostOperationDelaySeconds", settings.updateCenterPostOperationDelaySeconds, fields, UPilotGeneralSettingsFields.UpdateCenterPostOperationDelaySeconds);
                    WriteSelected(root, "autoUpdateCheckIntervalMinutes", settings.autoUpdateCheckIntervalMinutes, fields, UPilotGeneralSettingsFields.AutoUpdateCheckIntervalMinutes);
                    if ((fields & UPilotGeneralSettingsFields.AutoUpdateEnabled) != 0)
                    {
                        FindProperty(root, "autoUpdateEnabled");
                        SetProperty(root, "autoUpdateEnabled", new XElement("item", new XAttribute("type", "boolean"), settings.autoUpdateEnabled ? "true" : "false"));
                    }
                    WriteSelectedBoolean(root, "consoleCopyEnabled", settings.consoleCopyEnabled, fields, UPilotGeneralSettingsFields.ConsoleCopyEnabled);
                    WriteSelectedBoolean(root, "hierarchyToolsEnabled", settings.hierarchyToolsEnabled, fields, UPilotGeneralSettingsFields.HierarchyToolsEnabled);
                    WriteSelectedBoolean(root, "rendererSortingEnabled", settings.rendererSortingEnabled, fields, UPilotGeneralSettingsFields.RendererSortingEnabled);
                    WriteSelectedBoolean(root, "assetProbeEnabled", settings.assetProbeEnabled, fields, UPilotGeneralSettingsFields.AssetProbeEnabled);
                    WriteSelectedBoolean(root, "memoryExplorerEnabled", settings.memoryExplorerEnabled, fields, UPilotGeneralSettingsFields.MemoryExplorerEnabled);
                    WriteSelectedBoolean(root, "uguiLayoutEnabled", settings.uguiLayoutEnabled, fields, UPilotGeneralSettingsFields.UGUILayoutEnabled);
                    WriteSelectedBoolean(root, "renderingDiagnosticsEnabled", settings.renderingDiagnosticsEnabled, fields, UPilotGeneralSettingsFields.RenderingDiagnosticsEnabled);
                    WriteSelected(root, "windowObservationTimeoutMs", settings.windowObservationTimeoutMs, fields, UPilotGeneralSettingsFields.WindowObservationTimeoutMs);
                    WriteSelected(root, "modalCheckIntervalMs", settings.modalCheckIntervalMs, fields, UPilotGeneralSettingsFields.ModalCheckIntervalMs);
                    if ((fields & UPilotGeneralSettingsFields.LogToUnityConsole) != 0)
                    {
                        FindProperty(root, "logToUnityConsole");
                        SetProperty(root, "logToUnityConsole", new XElement("item", new XAttribute("type", "boolean"), settings.logToUnityConsole ? "true" : "false"));
                    }
                    if ((fields & UPilotGeneralSettingsFields.UnsavedScenePolicy) != 0)
                    {
                        FindProperty(root, "unsavedScenePolicy");
                        SetProperty(root, "unsavedScenePolicy", new XElement("item", new XAttribute("type", "string"), NormalizeUnsavedScenePolicyStrict(settings.unsavedScenePolicy)));
                    }
                    if ((fields & UPilotGeneralSettingsFields.QueueCleanupAuthorization) != 0)
                    {
                        FindProperty(root, "aiQueueCleanupAllowed");
                        SetProperty(root, "aiQueueCleanupAllowed", new XElement("item", new XAttribute("type", "boolean"), settings.aiQueueCleanupAllowed ? "true" : "false"));
                    }
                    if ((fields & UPilotGeneralSettingsFields.AgentAuthorization) != 0) WriteAgentAuthorization(root, settings.agentAuthorization);
                    return true;
                }, () =>
                {
                    // Per-call seam lets isolated tests simulate an external write before verification.
                    beforeReadBack?.Invoke();
                    VerifyGeneralSettings(path, settings, candidate, fields);
                });
                UPilotUserPreferences.ApplyVerified(path, settings, fields);
                return true;
            }
            catch (Exception ex)
            {
                ReportFailure("save-general-settings", path, ex, out error);
                return false;
            }
        }

        private static void WriteSelectedBoolean(XElement root, string name, bool value, UPilotGeneralSettingsFields selected, UPilotGeneralSettingsFields field)
        {
            if ((selected & field) == 0) return;
            FindProperty(root, name);
            SetProperty(root, name, new XElement("item", new XAttribute("type", "boolean"), value ? "true" : "false"));
        }

        private static void WriteSelected(XElement root, string name, int value, UPilotGeneralSettingsFields selected, UPilotGeneralSettingsFields field)
        {
            if ((selected & field) == 0) return;
            FindProperty(root, name);
            SetProperty(root, name, Number(value));
        }

        internal static bool TryReadGithubApiToken(string path, out string token, out string error)
        {
            token = "";
            error = "";
            try
            {
                token = ReadGithubApiTokenStrict(path);
                ReadFallbackRecovered("read-github-token", path);
                return true;
            }
            catch (Exception ex)
            {
                ReportReadFallback("read-github-token", path, "githubApiToken", "空字符串（匿名请求）", ex, out error);
                return false;
            }
        }

        internal static bool TrySaveGithubApiToken(string draft, out bool changed, out string error) =>
            TrySaveGithubApiToken(ConfigPath, draft, out changed, out error);

        internal static bool TrySaveGithubApiToken(string path, string draft, out bool changed, out string error)
        {
            changed = false;
            error = "";
            try
            {
                var candidate = (draft ?? "").Trim();
                ValidateGithubApiToken(candidate);
                var written = false;
                Update(path, root =>
                {
                    // An explicit save may repair this field's type/value, while a malformed
                    // document or duplicate field remains an error and is never rewritten.
                    var current = FindProperty(root, "githubApiToken");
                    if (current == null && candidate.Length == 0) return false;
                    if (current != null && (string)current.Attribute("type") == "string" &&
                        string.Equals(current.Value, candidate, StringComparison.Ordinal)) return false;
                    SetProperty(root, "githubApiToken", new XElement("item", new XAttribute("type", "string"), candidate));
                    written = true;
                    return true;
                });
                // An attempted write is not an effective change until the atomic replacement succeeds.
                changed = written;
                return true;
            }
            catch (Exception ex)
            {
                ReportFailure("save-github-token", path, ex, out error);
                return false;
            }
        }

        // Registry failures are deliberately thrown to its caller, which reports the operation
        // and settings path without changing the authoritative project-configuration result.
        internal static Dictionary<string, int[]> ReadProjectPorts(string path)
        {
            try { return ReadProjectPorts(ReadDocument(path)); }
            catch (Exception ex)
            {
                throw new InvalidDataException($"读取端口登记失败：path={path}；请检查配置格式和文件访问权限。", SanitizeException(ex));
            }
        }

        internal static void SetProjectPorts(string path, string project, int ws, int http)
        {
            try
            {
                project = NormalizeProjectPath(project);
                UPilotPortRegistry.ValidatePorts(ws, http);
                Update(path, root =>
                {
                    var ports = ReadProjectPorts(root);
                    var existingTable = FindProperty(root, "projectPorts");
                    if (ports.TryGetValue(project, out var current) && current[0] == ws && current[1] == http &&
                        existingTable.Elements().All(field => PropertyName(field) == NormalizeProjectPath(PropertyName(field))))
                        return false;
                    ports[project] = new[] { ws, http };
                    var table = new XElement("projectPorts", new XAttribute("type", "object"));
                    foreach (var entry in ports)
                    {
                        var pair = new XElement("item", new XAttribute("type", "array"),
                            Number(entry.Value[0]), Number(entry.Value[1]));
                        SetProperty(table, entry.Key, pair);
                    }
                    SetProperty(root, "projectPorts", table);
                    return true;
                });
            }
            catch (Exception ex)
            {
                throw new IOException($"更新端口登记失败：path={path}；请检查配置格式和文件访问权限。", SanitizeException(ex));
            }
        }

        internal static void ClearProjectPorts(string path)
        {
            try
            {
                Update(path, root =>
                {
                    // Explicit clear also repairs an invalid registry section in an otherwise valid document.
                    SetProperty(root, "projectPorts", new XElement("projectPorts", new XAttribute("type", "object")));
                    return true;
                });
            }
            catch (Exception ex)
            {
                throw new IOException($"清除端口登记失败：path={path}；请检查配置格式和文件访问权限。", SanitizeException(ex));
            }
        }

        internal static string NormalizeProjectPath(string project)
        {
            if (string.IsNullOrWhiteSpace(project) || !Path.IsPathRooted(project) ||
                (Path.DirectorySeparatorChar == '\\' && Path.GetPathRoot(project).Length < 3))
                throw new IOException("工程路径必须是绝对路径。");
            var full = Path.GetFullPath(project);
            var root = Path.GetPathRoot(full);
            while (full.Length > root.Length && (full[full.Length - 1] == Path.DirectorySeparatorChar ||
                   full[full.Length - 1] == Path.AltDirectorySeparatorChar))
                full = full.Substring(0, full.Length - 1);
            return full.Replace(Path.DirectorySeparatorChar, '/');
        }

        private static void Update(string path, Func<XElement, bool> change, Action verify = null)
        {
            lock (WriteLock)
            {
                // Unity processes can share this document. Scope the write and readback to one owner.
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                using var ownership = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                // Never use Load's fallback defaults here: an unreadable document must survive.
                var root = ReadDocument(path);
                if (!change(root)) return;
                UPilotPortRegistry.AtomicWrite(path, SerializeDocument(root));
                verify?.Invoke();
            }
        }

        internal static string SerializeDocument(XElement root)
        {
            using var stream = new MemoryStream();
            using (var writer = JsonReaderWriterFactory.CreateJsonWriter(stream, new UTF8Encoding(false), false, true, "  "))
            {
                root.WriteTo(writer);
                writer.Flush();
            }
            return Encoding.UTF8.GetString(stream.ToArray()).Replace("\\/", "/");
        }

        internal static void VerifyGeneralSettings(string path, UPilotUserSettingsData settings, string token,
            UPilotGeneralSettingsFields fields)
        {
            fields = ExpandPairedFields(fields);
            var root = ReadDocument(path, requireExisting: true);
            if ((fields & UPilotGeneralSettingsFields.SegmentSize) != 0 &&
                ReadInteger(RequireProperty(root, "maxSegmentSizeBytes"), "maxSegmentSizeBytes") != settings.maxSegmentSizeBytes)
                throw new InvalidDataException("分片大小保存后校验不一致。");
            if ((fields & UPilotGeneralSettingsFields.ConcurrentDownloads) != 0 &&
                ReadInteger(RequireProperty(root, "maxConcurrentSegmentRequests"), "maxConcurrentSegmentRequests") != settings.maxConcurrentSegmentRequests)
                throw new InvalidDataException("并发数保存后校验不一致。");
            if ((fields & UPilotGeneralSettingsFields.GithubToken) != 0)
            {
                var field = RequireProperty(root, "githubApiToken");
                if ((string)field.Attribute("type") != "string" || !string.Equals(field.Value, token, StringComparison.Ordinal))
                    throw new InvalidDataException("GitHub API Token 保存后校验不一致。");
            }
            VerifyNumber(root, "mainWindowRefreshMs", settings.mainWindowRefreshMs, fields, UPilotGeneralSettingsFields.MainWindowRefreshMs);
            VerifyNumber(root, "debugWindowRefreshMs", settings.debugWindowRefreshMs, fields, UPilotGeneralSettingsFields.DebugWindowRefreshMs);
            VerifyNumber(root, "stepWindowRefreshMs", settings.stepWindowRefreshMs, fields, UPilotGeneralSettingsFields.StepWindowRefreshMs);
            VerifyNumber(root, "profilerCaptureDefaultDurationSeconds", settings.profilerCaptureDefaultDurationSeconds, fields, UPilotGeneralSettingsFields.ProfilerCaptureDefaultDurationSeconds);
            VerifyNumber(root, "heartbeatIntervalSeconds", settings.heartbeatIntervalSeconds, fields, UPilotGeneralSettingsFields.HeartbeatIntervalSeconds);
            VerifyNumber(root, "healthCheckIntervalSeconds", settings.healthCheckIntervalSeconds, fields, UPilotGeneralSettingsFields.HealthCheckIntervalSeconds);
            VerifyNumber(root, "watchdogIntervalSeconds", settings.watchdogIntervalSeconds, fields, UPilotGeneralSettingsFields.WatchdogIntervalSeconds);
            VerifyNumber(root, "bridgeReconnectDelaySeconds", settings.bridgeReconnectDelaySeconds, fields, UPilotGeneralSettingsFields.BridgeReconnectDelaySeconds);
            VerifyNumber(root, "serviceOperationTimeoutSeconds", settings.serviceOperationTimeoutSeconds, fields, UPilotGeneralSettingsFields.ServiceOperationTimeoutSeconds);
            VerifyNumber(root, "pythonLaunchProbeTimeoutSeconds", settings.pythonLaunchProbeTimeoutSeconds, fields, UPilotGeneralSettingsFields.PythonLaunchProbeTimeoutSeconds);
            VerifyNumber(root, "upmRequestObservationTimeoutSeconds", settings.upmRequestObservationTimeoutSeconds, fields, UPilotGeneralSettingsFields.UpmRequestObservationTimeoutSeconds);
            VerifyNumber(root, "upmCompletionCheckIntervalMs", settings.upmCompletionCheckIntervalMs, fields, UPilotGeneralSettingsFields.UpmCompletionCheckIntervalMs);
            VerifyNumber(root, "packageUpdateRecoveryTimeoutSeconds", settings.packageUpdateRecoveryTimeoutSeconds, fields, UPilotGeneralSettingsFields.PackageUpdateRecoveryTimeoutSeconds);
            VerifyNumber(root, "updateCenterPostOperationDelaySeconds", settings.updateCenterPostOperationDelaySeconds, fields, UPilotGeneralSettingsFields.UpdateCenterPostOperationDelaySeconds);
            VerifyNumber(root, "autoUpdateCheckIntervalMinutes", settings.autoUpdateCheckIntervalMinutes, fields, UPilotGeneralSettingsFields.AutoUpdateCheckIntervalMinutes);
            if ((fields & UPilotGeneralSettingsFields.AutoUpdateEnabled) != 0 && ReadBoolean(RequireProperty(root, "autoUpdateEnabled"), "autoUpdateEnabled") != settings.autoUpdateEnabled)
                throw new InvalidDataException("自动更新开关保存后校验不一致。");
            VerifyBoolean(root, "consoleCopyEnabled", settings.consoleCopyEnabled, fields, UPilotGeneralSettingsFields.ConsoleCopyEnabled);
            VerifyBoolean(root, "hierarchyToolsEnabled", settings.hierarchyToolsEnabled, fields, UPilotGeneralSettingsFields.HierarchyToolsEnabled);
            VerifyBoolean(root, "rendererSortingEnabled", settings.rendererSortingEnabled, fields, UPilotGeneralSettingsFields.RendererSortingEnabled);
            VerifyBoolean(root, "assetProbeEnabled", settings.assetProbeEnabled, fields, UPilotGeneralSettingsFields.AssetProbeEnabled);
            VerifyBoolean(root, "memoryExplorerEnabled", settings.memoryExplorerEnabled, fields, UPilotGeneralSettingsFields.MemoryExplorerEnabled);
            VerifyBoolean(root, "uguiLayoutEnabled", settings.uguiLayoutEnabled, fields, UPilotGeneralSettingsFields.UGUILayoutEnabled);
            VerifyBoolean(root, "renderingDiagnosticsEnabled", settings.renderingDiagnosticsEnabled, fields, UPilotGeneralSettingsFields.RenderingDiagnosticsEnabled);
            VerifyNumber(root, "windowObservationTimeoutMs", settings.windowObservationTimeoutMs, fields, UPilotGeneralSettingsFields.WindowObservationTimeoutMs);
            VerifyNumber(root, "modalCheckIntervalMs", settings.modalCheckIntervalMs, fields, UPilotGeneralSettingsFields.ModalCheckIntervalMs);
            if ((fields & UPilotGeneralSettingsFields.LogToUnityConsole) != 0 && ReadBoolean(RequireProperty(root, "logToUnityConsole"), "logToUnityConsole") != settings.logToUnityConsole)
                throw new InvalidDataException("普通日志 Console 同步保存后校验不一致。");
            if ((fields & UPilotGeneralSettingsFields.UnsavedScenePolicy) != 0 &&
                ReadString(RequireProperty(root, "unsavedScenePolicy"), "unsavedScenePolicy") != NormalizeUnsavedScenePolicyStrict(settings.unsavedScenePolicy))
                throw new InvalidDataException("未保存场景策略保存后校验不一致。");
            if ((fields & UPilotGeneralSettingsFields.QueueCleanupAuthorization) != 0 &&
                ReadBoolean(RequireProperty(root, "aiQueueCleanupAllowed"), "aiQueueCleanupAllowed") != settings.aiQueueCleanupAllowed)
                throw new InvalidDataException("队列清理授权保存后校验不一致。");
            if ((fields & UPilotGeneralSettingsFields.AgentAuthorization) != 0 &&
                !UPilotAutomationAuthorizationConfig.ValuesEqual(ReadAgentAuthorization(RequireProperty(root, "agentAuthorization"), true), settings.agentAuthorization))
                throw new InvalidDataException("Agent 授权保存后校验不一致。");
        }

        private static void VerifyBoolean(XElement root, string name, bool value, UPilotGeneralSettingsFields selected, UPilotGeneralSettingsFields field)
        {
            if ((selected & field) != 0 && ReadBoolean(RequireProperty(root, name), name) != value)
                throw new InvalidDataException(name + " 保存验证不一致。");
        }

        private static void VerifyNumber(XElement root, string name, int value, UPilotGeneralSettingsFields selected, UPilotGeneralSettingsFields field)
        {
            if ((selected & field) != 0 && ReadInteger(RequireProperty(root, name), name) != value)
                throw new InvalidDataException(name + " 保存后校验不一致。");
        }

        internal static XElement RequireProperty(XElement root, string name) =>
            FindProperty(root, name) ?? throw new InvalidDataException(name + " 保存后缺失。");

        internal static UPilotDownloadOptions CreateDownloadOptions(UPilotUserSettingsData settings)
        {
            Validate(settings);
            return new UPilotDownloadOptions
            {
                MaxSegmentSizeBytes = settings.maxSegmentSizeBytes,
                MaxConcurrentSegmentRequests = settings.maxConcurrentSegmentRequests,
            };
        }

        internal static XElement ReadDocument(string path, bool requireExisting = false)
        {
            RequirePath(path);
            string json;
            try
            {
                // Atomic replacement must remain possible while another editor reads the old file.
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                using var textReader = new StreamReader(stream);
                json = textReader.ReadToEnd();
            }
            catch (FileNotFoundException) when (!requireExisting) { return new XElement("root", new XAttribute("type", "object")); }
            catch (DirectoryNotFoundException) when (!requireExisting)
            {
                // A regular file blocking a required parent directory is a read failure,
                // not a missing configuration that can silently select anonymous mode.
                var parent = Path.GetDirectoryName(Path.GetFullPath(path));
                while (!string.IsNullOrEmpty(parent))
                {
                    if (File.Exists(parent)) throw;
                    parent = Path.GetDirectoryName(parent);
                }
                return new XElement("root", new XAttribute("type", "object"));
            }
            return ParseDocument(json);
        }

        internal static XElement ParseDocument(string json)
        {
            RequireSingleObject(json);
            using var reader = JsonReaderWriterFactory.CreateJsonReader(Encoding.UTF8.GetBytes(json), XmlDictionaryReaderQuotas.Max);
            var root = XElement.Load(reader);
            while (reader.Read())
                if (reader.NodeType != XmlNodeType.Whitespace && reader.NodeType != XmlNodeType.SignificantWhitespace)
                    throw new InvalidDataException("通用设置只能包含一个 JSON 对象。");
            if ((string)root.Attribute("type") != "object")
                throw new InvalidDataException("通用设置必须是 JSON 对象。");
            foreach (var element in root.DescendantsAndSelf())
            {
                // The framework reader materializes null as text; its writer needs an empty element.
                if ((string)element.Attribute("type") == "null") element.RemoveNodes();
                if ((string)element.Attribute("type") == "number" &&
                    (element.Value == "NaN" || element.Value.Contains("Infinity")))
                    throw new InvalidDataException("通用设置包含非法 JSON 数值。");
            }
            return root;
        }

        // Runtime callers choose their own fallback; save/readback paths remain strict.
        internal static string ReadGithubApiTokenStrict(string path) => ReadGithubApiToken(ReadDocument(path));

        private static string ReadGithubApiToken(XElement root)
        {
            var field = FindProperty(root, "githubApiToken");
            if (field == null) return "";
            if ((string)field.Attribute("type") != "string")
                throw new InvalidDataException("githubApiToken 必须是 JSON 字符串。");
            var token = field.Value;
            ValidateGithubApiToken(token);
            return token;
        }

        private static void ValidateGithubApiToken(string token)
        {
            foreach (var value in token)
                if (value <= ' ' || value > '~')
                    throw new InvalidDataException("GitHub API Token 只能包含不含空白和控制字符的 ASCII 字符。");
        }

        private static Dictionary<string, int[]> ReadProjectPorts(XElement root)
        {
            var entries = new Dictionary<string, int[]>(Path.DirectorySeparatorChar == '\\'
                ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            var table = FindProperty(root, "projectPorts");
            if (table == null) return entries;
            if ((string)table.Attribute("type") != "object")
                throw new InvalidDataException("端口登记格式损坏：projectPorts 必须是 JSON 对象。");
            foreach (var field in table.Elements())
            {
                var project = NormalizeProjectPath(PropertyName(field));
                var pair = field.Elements().ToArray();
                if ((string)field.Attribute("type") != "array" || pair.Length != 2)
                    throw new InvalidDataException($"端口登记格式损坏：{project} 必须是 [WS端口, HTTP端口]。");
                var ws = checked((int)ReadInteger(pair[0], project + " WS"));
                var http = checked((int)ReadInteger(pair[1], project + " HTTP"));
                UPilotPortRegistry.ValidatePorts(ws, http);
                if (entries.ContainsKey(project))
                    throw new InvalidDataException($"端口登记存在重复项目路径：{project}");
                entries.Add(project, new[] { ws, http });
            }
            return entries;
        }

        internal static long ReadInteger(XElement field, string name)
        {
            if ((string)field.Attribute("type") != "number" ||
                !long.TryParse(field.Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value))
                throw new InvalidDataException(name + " 必须是整数。");
            return value;
        }

        internal static string PropertyName(XElement field) => (string)field.Attribute("item") ?? field.Name.LocalName;

        internal static XElement FindProperty(XElement root, string name)
        {
            var fields = root.Elements().Where(field => PropertyName(field) == name).ToArray();
            if (fields.Length > 1) throw new InvalidDataException(name + " 重复。");
            return fields.SingleOrDefault();
        }

        internal static XElement Number(long value) => new XElement("item", new XAttribute("type", "number"),
            value.ToString(CultureInfo.InvariantCulture));

        internal static void SetProperty(XElement root, string name, XElement value)
        {
            foreach (var field in root.Elements().Where(field => PropertyName(field) == name).ToArray()) field.Remove();
            // This mapping preserves arbitrary JSON property names, including absolute project paths.
            root.Add(new XElement(XName.Get("item", "item"), new XAttribute("item", name),
                new XAttribute("type", (string)value.Attribute("type")), value.Nodes()));
        }

        private static void RequireSingleObject(string json)
        {
            // The framework reader accepts malformed numbers, trailing commas and extra roots.
            // Validate grammar before mapping to XML so no update can rewrite a damaged document.
            new JsonSyntax(json).RequireObject();
        }

        private sealed class JsonSyntax
        {
            private readonly string _json;
            private int _index;
            private char Current => _index < _json.Length ? _json[_index] : '\0';

            internal JsonSyntax(string json) => _json = json;

            internal void RequireObject()
            {
                SkipWhitespace();
                if (Current != '{') Fail();
                ReadValue(0);
                SkipWhitespace();
                if (_index != _json.Length) Fail();
            }

            private void ReadValue(int depth)
            {
                if (depth > 128) throw new InvalidDataException("通用设置 JSON 嵌套超过 128 层。");
                SkipWhitespace();
                if (Take('{'))
                {
                    SkipWhitespace();
                    if (Take('}')) return;
                    do
                    {
                        SkipWhitespace();
                        ReadString();
                        SkipWhitespace();
                        Need(':');
                        ReadValue(depth + 1);
                        SkipWhitespace();
                        if (Take('}')) return;
                        Need(',');
                    } while (true);
                }
                if (Take('['))
                {
                    SkipWhitespace();
                    if (Take(']')) return;
                    do
                    {
                        ReadValue(depth + 1);
                        SkipWhitespace();
                        if (Take(']')) return;
                        Need(',');
                    } while (true);
                }
                if (Current == '"') { ReadString(); return; }
                if (Current == 't') { ReadLiteral("true"); return; }
                if (Current == 'f') { ReadLiteral("false"); return; }
                if (Current == 'n') { ReadLiteral("null"); return; }
                Take('-');
                if (!Take('0')) ReadDigits();
                if (Take('.')) ReadDigits();
                if (Take('e') || Take('E'))
                {
                    if (!Take('+')) Take('-');
                    ReadDigits();
                }
            }

            private void ReadString()
            {
                Need('"');
                while (_index < _json.Length)
                {
                    var value = _json[_index++];
                    if (value == '"') return;
                    if (value < ' ') Fail();
                    if (value != '\\') continue;
                    if (_index == _json.Length) Fail();
                    var escape = _json[_index++];
                    if (escape == 'u')
                    {
                        for (var digit = 0; digit < 4; digit++)
                        {
                            var hex = Current;
                            if (!(IsDigit(hex) || (hex >= 'a' && hex <= 'f') || (hex >= 'A' && hex <= 'F'))) Fail();
                            _index++;
                        }
                    }
                    else if ("\"\\/bfnrt".IndexOf(escape) < 0) Fail();
                }
                Fail();
            }

            private void ReadDigits()
            {
                if (!IsDigit(Current)) Fail();
                do { _index++; } while (IsDigit(Current));
            }

            private void ReadLiteral(string literal)
            {
                if (_json.Length - _index < literal.Length ||
                    string.CompareOrdinal(_json, _index, literal, 0, literal.Length) != 0) Fail();
                _index += literal.Length;
            }

            private void SkipWhitespace()
            {
                while (Current == ' ' || Current == '\t' || Current == '\r' || Current == '\n') _index++;
            }

            private bool Take(char token)
            {
                if (Current != token) return false;
                _index++;
                return true;
            }

            private void Need(char token)
            {
                if (!Take(token)) Fail();
            }

            private static bool IsDigit(char value) => value >= '0' && value <= '9';

            private void Fail() => throw new InvalidDataException($"通用设置 JSON 语法错误，位置 {_index}。");
        }

        private static void RequirePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new InvalidOperationException("无法确定当前系统用户目录，不能读写通用设置。");
        }

        internal static UPilotGeneralSettingsFields ExpandPairedFields(UPilotGeneralSettingsFields fields) =>
            (fields & UPilotGeneralSettingsFields.WindowAutomationParameters) == 0
                ? fields : fields | UPilotGeneralSettingsFields.WindowAutomationParameters;

        internal static void ValidateGeneralSettings(UPilotUserSettingsData settings, string token, UPilotGeneralSettingsFields fields)
        {
            fields = ExpandPairedFields(fields);
            if ((fields & ~UPilotGeneralSettingsFields.All) != 0) throw new ArgumentOutOfRangeException(nameof(fields));
            Validate(settings, fields);
            if ((fields & UPilotGeneralSettingsFields.GithubToken) != 0) ValidateGithubApiToken((token ?? "").Trim());
            ValidateRange(settings.mainWindowRefreshMs, 100, 5000, fields, UPilotGeneralSettingsFields.MainWindowRefreshMs);
            ValidateRange(settings.debugWindowRefreshMs, 100, 5000, fields, UPilotGeneralSettingsFields.DebugWindowRefreshMs);
            ValidateRange(settings.stepWindowRefreshMs, 100, 5000, fields, UPilotGeneralSettingsFields.StepWindowRefreshMs);
            ValidateRange(settings.profilerCaptureDefaultDurationSeconds, 1, 3600, fields, UPilotGeneralSettingsFields.ProfilerCaptureDefaultDurationSeconds);
            ValidateRange(settings.heartbeatIntervalSeconds, 1, 600, fields, UPilotGeneralSettingsFields.HeartbeatIntervalSeconds);
            ValidateRange(settings.healthCheckIntervalSeconds, 1, 600, fields, UPilotGeneralSettingsFields.HealthCheckIntervalSeconds);
            ValidateRange(settings.watchdogIntervalSeconds, 1, 60, fields, UPilotGeneralSettingsFields.WatchdogIntervalSeconds);
            ValidateRange(settings.bridgeReconnectDelaySeconds, 1, 60, fields, UPilotGeneralSettingsFields.BridgeReconnectDelaySeconds);
            ValidateRange(settings.serviceOperationTimeoutSeconds, 30, 600, fields, UPilotGeneralSettingsFields.ServiceOperationTimeoutSeconds);
            ValidateRange(settings.pythonLaunchProbeTimeoutSeconds, 1, UPilotUserSettingsData.MaxPythonLaunchProbeTimeoutSeconds, fields, UPilotGeneralSettingsFields.PythonLaunchProbeTimeoutSeconds);
            ValidateRange(settings.upmRequestObservationTimeoutSeconds, 30, 3600, fields, UPilotGeneralSettingsFields.UpmRequestObservationTimeoutSeconds);
            ValidateRange(settings.upmCompletionCheckIntervalMs, 50, 1000, fields, UPilotGeneralSettingsFields.UpmCompletionCheckIntervalMs);
            ValidateRange(settings.packageUpdateRecoveryTimeoutSeconds, 30, 3600, fields, UPilotGeneralSettingsFields.PackageUpdateRecoveryTimeoutSeconds);
            ValidateRange(settings.updateCenterPostOperationDelaySeconds, 1, 60, fields, UPilotGeneralSettingsFields.UpdateCenterPostOperationDelaySeconds);
            ValidateRange(settings.autoUpdateCheckIntervalMinutes, 1, int.MaxValue, fields, UPilotGeneralSettingsFields.AutoUpdateCheckIntervalMinutes);
            ValidateRange(settings.windowObservationTimeoutMs, 500, 30000, fields, UPilotGeneralSettingsFields.WindowObservationTimeoutMs);
            ValidateRange(settings.modalCheckIntervalMs, 50, 1000, fields, UPilotGeneralSettingsFields.ModalCheckIntervalMs);
            if ((fields & UPilotGeneralSettingsFields.WindowAutomationParameters) != 0 &&
                settings.modalCheckIntervalMs > settings.windowObservationTimeoutMs / 2)
                throw new ArgumentException("modalCheckIntervalMs must not exceed windowObservationTimeoutMs / 2.");
            if ((fields & UPilotGeneralSettingsFields.UnsavedScenePolicy) != 0) NormalizeUnsavedScenePolicyStrict(settings.unsavedScenePolicy);
            if ((fields & UPilotGeneralSettingsFields.AgentAuthorization) != 0) ValidateAgentAuthorization(settings.agentAuthorization);
        }

        private static void ValidateRange(int value, int min, int max, UPilotGeneralSettingsFields selected, UPilotGeneralSettingsFields field)
        {
            if ((selected & field) != 0 && (value < min || value > max))
                throw new ArgumentOutOfRangeException(field.ToString(), $"范围必须是 {min}–{max}。");
        }

        private static void Validate(UPilotUserSettingsData settings,
            UPilotGeneralSettingsFields fields = UPilotGeneralSettingsFields.SegmentSize | UPilotGeneralSettingsFields.ConcurrentDownloads)
        {
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            if ((fields & UPilotGeneralSettingsFields.SegmentSize) != 0 &&
                (settings.maxSegmentSizeBytes <= 0 || settings.maxSegmentSizeBytes % 1024 != 0))
                throw new ArgumentOutOfRangeException(nameof(settings.maxSegmentSizeBytes), "分片大小必须是正整数 KiB。");
            if ((fields & UPilotGeneralSettingsFields.ConcurrentDownloads) != 0 && settings.maxConcurrentSegmentRequests <= 0)
                throw new ArgumentOutOfRangeException(nameof(settings.maxConcurrentSegmentRequests), "最大同时下载片数必须是正整数。");
        }

        internal static void ReportReadFallback(string operation, string path, string field, string fallback,
            Exception exception, out string error)
        {
            error = $"{path}: 读取字段 {field} 失败，运行时使用 {fallback}；原配置文件未修改（{exception.GetType().FullName}）。";
            Logger.ReportFailure("Settings", $"[UPilotUserSettings] operation={operation}; path={path}; error=" +
                $"field={field}; fallback={fallback}; 原配置文件未修改。", SanitizeException(exception),
                scope: "settings-read|" + operation + "|" + path,
                fingerprint: field + "|" + exception.GetType().FullName + "|" + exception.InnerException?.GetType().FullName);
        }

        internal static void ReadFallbackRecovered(string operation, string path) =>
            Logger.CloseDiagnostics("settings-read|" + operation + "|" + path);

        private static void ReportFailure(string operation, string path, Exception exception, out string error)
        {
            error = $"{path}: 操作失败，请检查文件访问权限、JSON 格式和字段值（{exception.GetType().FullName}）。";
            Logger.ReportFailure("SETTINGS", $"[UPilotUserSettings] operation={operation}; path={path}; error=", SanitizeException(exception));
        }

        // Framework JSON and IO exceptions may quote configuration text. Keep the original
        // exception types and stacks, but never retain messages, Data or the raw inner chain.
        private static Exception SanitizeException(Exception exception) =>
            exception is SettingsDiagnosticException ? exception : new SettingsDiagnosticException(exception);

        private sealed class SettingsDiagnosticException : Exception
        {
            private readonly string _originalStack;
            public override string StackTrace => _originalStack;

            // Format our safe fields explicitly: Mono's Exception.ToString can read
            // the base stack field instead of the overridden StackTrace property.
            public override string ToString()
            {
                var text = GetType().FullName + ": " + Message;
                if (InnerException != null)
                    text += Environment.NewLine + " ---> " + InnerException.ToString()
                        + Environment.NewLine + "   --- End of inner exception stack trace ---";
                if (!string.IsNullOrEmpty(_originalStack)) text += Environment.NewLine + _originalStack;
                return text;
            }

            internal SettingsDiagnosticException(Exception exception)
                : base("原始异常类型=" + exception.GetType().FullName + "；配置内容和异常消息已隐藏。",
                    exception.InnerException == null ? null : SanitizeException(exception.InnerException))
            {
                _originalStack = exception.StackTrace;
            }
        }
    }
}
