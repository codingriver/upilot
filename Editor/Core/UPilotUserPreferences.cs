// SPDX-License-Identifier: MIT
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    // One user-settings snapshot. Persistence and strict credential verification retain their own IO boundaries.
    internal static class UPilotUserPreferences
    {
        internal sealed class Snapshot
        {
            internal readonly int MainWindowRefreshMs, DebugWindowRefreshMs, StepWindowRefreshMs, ProfilerCaptureDefaultDurationSeconds;
            internal readonly bool LogToUnityConsole;
            internal readonly long MaxSegmentSizeBytes;
            internal readonly int MaxConcurrentSegmentRequests;
            internal readonly string UnsavedScenePolicy;
            internal readonly bool AiQueueCleanupAllowed;
            private readonly UPilotAutomationAuthorizationConfig _agentAuthorization;
            internal UPilotAutomationAuthorizationConfig AgentAuthorization => _agentAuthorization.Clone();
            internal readonly int HeartbeatIntervalSeconds;
            internal readonly int HealthCheckIntervalSeconds;
            internal readonly int WatchdogIntervalSeconds;
            internal readonly int BridgeReconnectDelaySeconds;
            internal readonly int ServiceOperationTimeoutSeconds;
            internal readonly int PythonLaunchProbeTimeoutSeconds;
            internal readonly int UpmRequestObservationTimeoutSeconds;
            internal readonly int UpmCompletionCheckIntervalMs;
            internal readonly int PackageUpdateRecoveryTimeoutSeconds;
            internal readonly int UpdateCenterPostOperationDelaySeconds;
            internal readonly bool ConsoleCopyEnabled;
            internal readonly bool HierarchyToolsEnabled;
            internal readonly bool RendererSortingEnabled;
            internal readonly bool AssetProbeEnabled;
            internal readonly bool MemoryExplorerEnabled;
            internal readonly bool UGUILayoutEnabled;
            internal readonly bool RenderingDiagnosticsEnabled;
            internal readonly bool AutoUpdateEnabled;
            internal readonly int AutoUpdateCheckIntervalMinutes;
            internal readonly int WindowObservationTimeoutMs;
            internal readonly int ModalCheckIntervalMs;
            internal Snapshot(UPilotUserSettingsData values)
            {
                MaxSegmentSizeBytes = values.maxSegmentSizeBytes;
                MaxConcurrentSegmentRequests = values.maxConcurrentSegmentRequests;
                MainWindowRefreshMs = values.mainWindowRefreshMs;
                DebugWindowRefreshMs = values.debugWindowRefreshMs;
                StepWindowRefreshMs = values.stepWindowRefreshMs;
                ProfilerCaptureDefaultDurationSeconds = values.profilerCaptureDefaultDurationSeconds;
                LogToUnityConsole = values.logToUnityConsole;
                UnsavedScenePolicy = UPilotUserSettings.NormalizeUnsavedScenePolicyStrict(values.unsavedScenePolicy);
                AiQueueCleanupAllowed = values.aiQueueCleanupAllowed;
                _agentAuthorization = values.agentAuthorization.Clone();
                HeartbeatIntervalSeconds = values.heartbeatIntervalSeconds;
                HealthCheckIntervalSeconds = values.healthCheckIntervalSeconds;
                WatchdogIntervalSeconds = values.watchdogIntervalSeconds;
                BridgeReconnectDelaySeconds = values.bridgeReconnectDelaySeconds;
                ServiceOperationTimeoutSeconds = values.serviceOperationTimeoutSeconds;
                PythonLaunchProbeTimeoutSeconds = values.pythonLaunchProbeTimeoutSeconds;
                UpmRequestObservationTimeoutSeconds = values.upmRequestObservationTimeoutSeconds;
                UpmCompletionCheckIntervalMs = values.upmCompletionCheckIntervalMs;
                PackageUpdateRecoveryTimeoutSeconds = values.packageUpdateRecoveryTimeoutSeconds;
                UpdateCenterPostOperationDelaySeconds = values.updateCenterPostOperationDelaySeconds;
                ConsoleCopyEnabled = values.consoleCopyEnabled;
                HierarchyToolsEnabled = values.hierarchyToolsEnabled;
                RendererSortingEnabled = values.rendererSortingEnabled;
                AssetProbeEnabled = values.assetProbeEnabled;
                MemoryExplorerEnabled = values.memoryExplorerEnabled;
                UGUILayoutEnabled = values.uguiLayoutEnabled;
                RenderingDiagnosticsEnabled = values.renderingDiagnosticsEnabled;
                AutoUpdateEnabled = values.autoUpdateEnabled;
                AutoUpdateCheckIntervalMinutes = values.autoUpdateCheckIntervalMinutes;
                WindowObservationTimeoutMs = values.windowObservationTimeoutMs;
                ModalCheckIntervalMs = values.modalCheckIntervalMs;
            }
            internal UPilotUserSettingsData ToData() => new UPilotUserSettingsData {
                maxSegmentSizeBytes = MaxSegmentSizeBytes, maxConcurrentSegmentRequests = MaxConcurrentSegmentRequests,
                mainWindowRefreshMs = MainWindowRefreshMs, debugWindowRefreshMs = DebugWindowRefreshMs,
                stepWindowRefreshMs = StepWindowRefreshMs, logToUnityConsole = LogToUnityConsole,
                profilerCaptureDefaultDurationSeconds = ProfilerCaptureDefaultDurationSeconds,
                unsavedScenePolicy = UnsavedScenePolicy,
                aiQueueCleanupAllowed = AiQueueCleanupAllowed,
                agentAuthorization = _agentAuthorization.Clone(),
                heartbeatIntervalSeconds = HeartbeatIntervalSeconds,
                healthCheckIntervalSeconds = HealthCheckIntervalSeconds,
                watchdogIntervalSeconds = WatchdogIntervalSeconds,
                bridgeReconnectDelaySeconds = BridgeReconnectDelaySeconds,
                serviceOperationTimeoutSeconds = ServiceOperationTimeoutSeconds,
                pythonLaunchProbeTimeoutSeconds = PythonLaunchProbeTimeoutSeconds,
                upmRequestObservationTimeoutSeconds = UpmRequestObservationTimeoutSeconds,
                upmCompletionCheckIntervalMs = UpmCompletionCheckIntervalMs,
                packageUpdateRecoveryTimeoutSeconds = PackageUpdateRecoveryTimeoutSeconds,
                updateCenterPostOperationDelaySeconds = UpdateCenterPostOperationDelaySeconds,
                consoleCopyEnabled = ConsoleCopyEnabled,
                hierarchyToolsEnabled = HierarchyToolsEnabled,
                rendererSortingEnabled = RendererSortingEnabled,
                assetProbeEnabled = AssetProbeEnabled,
                memoryExplorerEnabled = MemoryExplorerEnabled,
                uguiLayoutEnabled = UGUILayoutEnabled,
                renderingDiagnosticsEnabled = RenderingDiagnosticsEnabled,
                autoUpdateEnabled = AutoUpdateEnabled,
                autoUpdateCheckIntervalMinutes = AutoUpdateCheckIntervalMinutes,
                windowObservationTimeoutMs = WindowObservationTimeoutMs,
                modalCheckIntervalMs = ModalCheckIntervalMs,
            };
        }

        private static Snapshot _current = new Snapshot(new UPilotUserSettingsData());
        private static long _revision;
        private static long _refreshRequest;
        private static Task _pendingRefresh;
        internal static bool IsLoaded { get; private set; }
        internal static Snapshot Current => Volatile.Read(ref _current);
        internal static event Action<UPilotGeneralSettingsFields> Changed;
        internal static string PathOverride { get; private set; }

        [InitializeOnLoadMethod]
        private static void Initialize()
        {
            if (AssetDatabase.IsAssetImportWorkerProcess()) return;
            EditorApplication.focusChanged -= OnFocusChanged;
            EditorApplication.focusChanged += OnFocusChanged;
            OnFocusChanged(true);
        }

        internal static void Refresh()
        {
            Interlocked.Increment(ref _refreshRequest);
            // The loader always supplies effective defaults on failure; never retain stale values.
            var values = UPilotUserSettings.Load(out _);
            Publish(new Snapshot(values), loaded: true);
            UPilotGitHubConfiguration.ApplyRuntimeToken(values.githubApiToken, values.githubApiTokenReadFailed);
        }

        internal static void InvalidatePendingRefresh() => Interlocked.Increment(ref _revision);

        internal static Task RefreshAsync(Action readCompleted = null)
        {
            var request = Interlocked.Increment(ref _refreshRequest);
            return _pendingRefresh = RefreshCoreAsync(request, readCompleted);
        }

        internal static async Task EnsureLoadedAsync()
        {
            while (!IsLoaded)
            {
                var pending = _pendingRefresh;
                await (pending != null && !pending.IsCompleted ? pending : RefreshAsync()).OnEditorUpdate();
            }
        }

        private static async Task RefreshCoreAsync(long request, Action readCompleted)
        {
            var revision = Volatile.Read(ref _revision);
            var path = UPilotUserSettings.ConfigPath;
            var values = await Task.Run(() => {
                var loaded = UPilotUserSettings.Load(path, out _);
                readCompleted?.Invoke(); // Worker-side diagnostics only.
                return loaded;
            }).OnEditorUpdate();
            // The latest requested read wins, even when an older read completes first.
            // A verified save still invalidates all earlier reads.
            if (request != Volatile.Read(ref _refreshRequest) || revision != Volatile.Read(ref _revision) || path != UPilotUserSettings.ConfigPath) return;
            Publish(new Snapshot(values), loaded: true);
            UPilotGitHubConfiguration.ApplyRuntimeToken(values.githubApiToken, values.githubApiTokenReadFailed);
        }

        private static async void OnFocusChanged(bool focused)
        {
            if (!focused) return;
            try { await RefreshAsync().OnEditorUpdate(); }
            catch (EditorUpdateTask.ReloadException) { }
            catch (Exception error) { Logger.LogException(error); }
        }

        internal static void ApplyVerified(string path, UPilotUserSettingsData values, UPilotGeneralSettingsFields fields)
        {
            if ((fields & (UPilotGeneralSettingsFields.SharedPreferences | UPilotGeneralSettingsFields.SegmentSize | UPilotGeneralSettingsFields.ConcurrentDownloads)) == 0 ||
                !string.Equals(Path.GetFullPath(path), Path.GetFullPath(UPilotUserSettings.ConfigPath),
                    Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return;
            fields = UPilotUserSettings.ExpandPairedFields(fields);
            var merged = Current.ToData();
            if ((fields & UPilotGeneralSettingsFields.SegmentSize) != 0) merged.maxSegmentSizeBytes = values.maxSegmentSizeBytes;
            if ((fields & UPilotGeneralSettingsFields.ConcurrentDownloads) != 0) merged.maxConcurrentSegmentRequests = values.maxConcurrentSegmentRequests;
            if ((fields & UPilotGeneralSettingsFields.MainWindowRefreshMs) != 0) merged.mainWindowRefreshMs = values.mainWindowRefreshMs;
            if ((fields & UPilotGeneralSettingsFields.DebugWindowRefreshMs) != 0) merged.debugWindowRefreshMs = values.debugWindowRefreshMs;
            if ((fields & UPilotGeneralSettingsFields.StepWindowRefreshMs) != 0) merged.stepWindowRefreshMs = values.stepWindowRefreshMs;
            if ((fields & UPilotGeneralSettingsFields.LogToUnityConsole) != 0) merged.logToUnityConsole = values.logToUnityConsole;
            if ((fields & UPilotGeneralSettingsFields.ProfilerCaptureDefaultDurationSeconds) != 0) merged.profilerCaptureDefaultDurationSeconds = values.profilerCaptureDefaultDurationSeconds;
            if ((fields & UPilotGeneralSettingsFields.UnsavedScenePolicy) != 0) merged.unsavedScenePolicy = values.unsavedScenePolicy;
            if ((fields & UPilotGeneralSettingsFields.QueueCleanupAuthorization) != 0) merged.aiQueueCleanupAllowed = values.aiQueueCleanupAllowed;
            if ((fields & UPilotGeneralSettingsFields.AgentAuthorization) != 0) merged.agentAuthorization = values.agentAuthorization.Clone();
            if ((fields & UPilotGeneralSettingsFields.HeartbeatIntervalSeconds) != 0) merged.heartbeatIntervalSeconds = values.heartbeatIntervalSeconds;
            if ((fields & UPilotGeneralSettingsFields.HealthCheckIntervalSeconds) != 0) merged.healthCheckIntervalSeconds = values.healthCheckIntervalSeconds;
            if ((fields & UPilotGeneralSettingsFields.WatchdogIntervalSeconds) != 0) merged.watchdogIntervalSeconds = values.watchdogIntervalSeconds;
            if ((fields & UPilotGeneralSettingsFields.BridgeReconnectDelaySeconds) != 0) merged.bridgeReconnectDelaySeconds = values.bridgeReconnectDelaySeconds;
            if ((fields & UPilotGeneralSettingsFields.ServiceOperationTimeoutSeconds) != 0) merged.serviceOperationTimeoutSeconds = values.serviceOperationTimeoutSeconds;
            if ((fields & UPilotGeneralSettingsFields.PythonLaunchProbeTimeoutSeconds) != 0) merged.pythonLaunchProbeTimeoutSeconds = values.pythonLaunchProbeTimeoutSeconds;
            if ((fields & UPilotGeneralSettingsFields.UpmRequestObservationTimeoutSeconds) != 0) merged.upmRequestObservationTimeoutSeconds = values.upmRequestObservationTimeoutSeconds;
            if ((fields & UPilotGeneralSettingsFields.UpmCompletionCheckIntervalMs) != 0) merged.upmCompletionCheckIntervalMs = values.upmCompletionCheckIntervalMs;
            if ((fields & UPilotGeneralSettingsFields.PackageUpdateRecoveryTimeoutSeconds) != 0) merged.packageUpdateRecoveryTimeoutSeconds = values.packageUpdateRecoveryTimeoutSeconds;
            if ((fields & UPilotGeneralSettingsFields.UpdateCenterPostOperationDelaySeconds) != 0) merged.updateCenterPostOperationDelaySeconds = values.updateCenterPostOperationDelaySeconds;
            if ((fields & UPilotGeneralSettingsFields.ConsoleCopyEnabled) != 0) merged.consoleCopyEnabled = values.consoleCopyEnabled;
            if ((fields & UPilotGeneralSettingsFields.HierarchyToolsEnabled) != 0) merged.hierarchyToolsEnabled = values.hierarchyToolsEnabled;
            if ((fields & UPilotGeneralSettingsFields.RendererSortingEnabled) != 0) merged.rendererSortingEnabled = values.rendererSortingEnabled;
            if ((fields & UPilotGeneralSettingsFields.AssetProbeEnabled) != 0) merged.assetProbeEnabled = values.assetProbeEnabled;
            if ((fields & UPilotGeneralSettingsFields.MemoryExplorerEnabled) != 0) merged.memoryExplorerEnabled = values.memoryExplorerEnabled;
            if ((fields & UPilotGeneralSettingsFields.UGUILayoutEnabled) != 0) merged.uguiLayoutEnabled = values.uguiLayoutEnabled;
            if ((fields & UPilotGeneralSettingsFields.RenderingDiagnosticsEnabled) != 0) merged.renderingDiagnosticsEnabled = values.renderingDiagnosticsEnabled;
            if ((fields & UPilotGeneralSettingsFields.AutoUpdateEnabled) != 0) merged.autoUpdateEnabled = values.autoUpdateEnabled;
            if ((fields & UPilotGeneralSettingsFields.AutoUpdateCheckIntervalMinutes) != 0) merged.autoUpdateCheckIntervalMinutes = values.autoUpdateCheckIntervalMinutes;
            if ((fields & UPilotGeneralSettingsFields.WindowObservationTimeoutMs) != 0) merged.windowObservationTimeoutMs = values.windowObservationTimeoutMs;
            if ((fields & UPilotGeneralSettingsFields.ModalCheckIntervalMs) != 0) merged.modalCheckIntervalMs = values.modalCheckIntervalMs;
            Publish(new Snapshot(merged));
            if (!IsLoaded) OnFocusChanged(true);
        }

        private static void Publish(Snapshot value, bool loaded = false)
        {
            var firstLoad = !IsLoaded;
            IsLoaded |= loaded;
            Interlocked.Increment(ref _revision);
            var previous = Interlocked.Exchange(ref _current, value);
            Logger.LogToUnityConsole = value.LogToUnityConsole;
            var changed = UPilotGeneralSettingsFields.None;
            if (previous.MaxSegmentSizeBytes != value.MaxSegmentSizeBytes) changed |= UPilotGeneralSettingsFields.SegmentSize;
            if (previous.MaxConcurrentSegmentRequests != value.MaxConcurrentSegmentRequests) changed |= UPilotGeneralSettingsFields.ConcurrentDownloads;
            if (previous.MainWindowRefreshMs != value.MainWindowRefreshMs) changed |= UPilotGeneralSettingsFields.MainWindowRefreshMs;
            if (previous.DebugWindowRefreshMs != value.DebugWindowRefreshMs) changed |= UPilotGeneralSettingsFields.DebugWindowRefreshMs;
            if (previous.StepWindowRefreshMs != value.StepWindowRefreshMs) changed |= UPilotGeneralSettingsFields.StepWindowRefreshMs;
            if (previous.LogToUnityConsole != value.LogToUnityConsole) changed |= UPilotGeneralSettingsFields.LogToUnityConsole;
            if (previous.ProfilerCaptureDefaultDurationSeconds != value.ProfilerCaptureDefaultDurationSeconds) changed |= UPilotGeneralSettingsFields.ProfilerCaptureDefaultDurationSeconds;
            if (previous.UnsavedScenePolicy != value.UnsavedScenePolicy) changed |= UPilotGeneralSettingsFields.UnsavedScenePolicy;
            if (previous.AiQueueCleanupAllowed != value.AiQueueCleanupAllowed) changed |= UPilotGeneralSettingsFields.QueueCleanupAuthorization;
            if (previous.HeartbeatIntervalSeconds != value.HeartbeatIntervalSeconds) changed |= UPilotGeneralSettingsFields.HeartbeatIntervalSeconds;
            if (previous.HealthCheckIntervalSeconds != value.HealthCheckIntervalSeconds) changed |= UPilotGeneralSettingsFields.HealthCheckIntervalSeconds;
            if (previous.WatchdogIntervalSeconds != value.WatchdogIntervalSeconds) changed |= UPilotGeneralSettingsFields.WatchdogIntervalSeconds;
            if (previous.BridgeReconnectDelaySeconds != value.BridgeReconnectDelaySeconds) changed |= UPilotGeneralSettingsFields.BridgeReconnectDelaySeconds;
            if (previous.ServiceOperationTimeoutSeconds != value.ServiceOperationTimeoutSeconds) changed |= UPilotGeneralSettingsFields.ServiceOperationTimeoutSeconds;
            if (previous.PythonLaunchProbeTimeoutSeconds != value.PythonLaunchProbeTimeoutSeconds) changed |= UPilotGeneralSettingsFields.PythonLaunchProbeTimeoutSeconds;
            if (previous.UpmRequestObservationTimeoutSeconds != value.UpmRequestObservationTimeoutSeconds) changed |= UPilotGeneralSettingsFields.UpmRequestObservationTimeoutSeconds;
            if (previous.UpmCompletionCheckIntervalMs != value.UpmCompletionCheckIntervalMs) changed |= UPilotGeneralSettingsFields.UpmCompletionCheckIntervalMs;
            if (previous.PackageUpdateRecoveryTimeoutSeconds != value.PackageUpdateRecoveryTimeoutSeconds) changed |= UPilotGeneralSettingsFields.PackageUpdateRecoveryTimeoutSeconds;
            if (previous.UpdateCenterPostOperationDelaySeconds != value.UpdateCenterPostOperationDelaySeconds) changed |= UPilotGeneralSettingsFields.UpdateCenterPostOperationDelaySeconds;
            if (previous.AutoUpdateEnabled != value.AutoUpdateEnabled) changed |= UPilotGeneralSettingsFields.AutoUpdateEnabled;
            if (previous.AutoUpdateCheckIntervalMinutes != value.AutoUpdateCheckIntervalMinutes) changed |= UPilotGeneralSettingsFields.AutoUpdateCheckIntervalMinutes;
            if (previous.WindowObservationTimeoutMs != value.WindowObservationTimeoutMs) changed |= UPilotGeneralSettingsFields.WindowObservationTimeoutMs;
            if (previous.ModalCheckIntervalMs != value.ModalCheckIntervalMs) changed |= UPilotGeneralSettingsFields.ModalCheckIntervalMs;
            if (previous.ConsoleCopyEnabled != value.ConsoleCopyEnabled) changed |= UPilotGeneralSettingsFields.ConsoleCopyEnabled;
            if (previous.HierarchyToolsEnabled != value.HierarchyToolsEnabled) changed |= UPilotGeneralSettingsFields.HierarchyToolsEnabled;
            if (previous.RendererSortingEnabled != value.RendererSortingEnabled) changed |= UPilotGeneralSettingsFields.RendererSortingEnabled;
            if (previous.AssetProbeEnabled != value.AssetProbeEnabled) changed |= UPilotGeneralSettingsFields.AssetProbeEnabled;
            if (previous.MemoryExplorerEnabled != value.MemoryExplorerEnabled) changed |= UPilotGeneralSettingsFields.MemoryExplorerEnabled;
            if (previous.UGUILayoutEnabled != value.UGUILayoutEnabled) changed |= UPilotGeneralSettingsFields.UGUILayoutEnabled;
            if (previous.RenderingDiagnosticsEnabled != value.RenderingDiagnosticsEnabled) changed |= UPilotGeneralSettingsFields.RenderingDiagnosticsEnabled;
            if (!UPilotAutomationAuthorizationConfig.ValuesEqual(previous.AgentAuthorization, value.AgentAuthorization)) changed |= UPilotGeneralSettingsFields.AgentAuthorization;
            if (firstLoad || changed != UPilotGeneralSettingsFields.None)
                Logger.Log("SETTINGS", $"[UPilotSettings] User settings published source={(loaded ? "reload" : "verified-save")} path={UPilotUserSettings.ConfigPath} revision={_revision} initialized={IsLoaded} fields={changed} scenePolicy={value.UnsavedScenePolicy} serviceTimeoutSeconds={value.ServiceOperationTimeoutSeconds}");
            if (previous.MainWindowRefreshMs != value.MainWindowRefreshMs) UPilotTimingSettings.NotifySharedPreferenceChanged(nameof(UPilotTimingSettings.MainWindowRefreshMs));
            if (previous.DebugWindowRefreshMs != value.DebugWindowRefreshMs) UPilotTimingSettings.NotifySharedPreferenceChanged(nameof(UPilotTimingSettings.DebugWindowRefreshMs));
            if (previous.StepWindowRefreshMs != value.StepWindowRefreshMs) UPilotTimingSettings.NotifySharedPreferenceChanged(nameof(UPilotTimingSettings.StepWindowRefreshMs));
            if (previous.ProfilerCaptureDefaultDurationSeconds != value.ProfilerCaptureDefaultDurationSeconds) UPilotTimingSettings.NotifySharedPreferenceChanged(nameof(UPilotTimingSettings.ProfilerCaptureDefaultDurationSeconds));
            if (previous.HeartbeatIntervalSeconds != value.HeartbeatIntervalSeconds) UPilotTimingSettings.NotifySharedPreferenceChanged(nameof(Snapshot.HeartbeatIntervalSeconds));
            if (previous.HealthCheckIntervalSeconds != value.HealthCheckIntervalSeconds) UPilotTimingSettings.NotifySharedPreferenceChanged(nameof(Snapshot.HealthCheckIntervalSeconds));
            if (previous.WatchdogIntervalSeconds != value.WatchdogIntervalSeconds) UPilotTimingSettings.NotifySharedPreferenceChanged(nameof(Snapshot.WatchdogIntervalSeconds));
            if (previous.BridgeReconnectDelaySeconds != value.BridgeReconnectDelaySeconds) UPilotTimingSettings.NotifySharedPreferenceChanged(nameof(Snapshot.BridgeReconnectDelaySeconds));
            if (previous.ServiceOperationTimeoutSeconds != value.ServiceOperationTimeoutSeconds) UPilotTimingSettings.NotifySharedPreferenceChanged(nameof(Snapshot.ServiceOperationTimeoutSeconds));
            if (previous.PythonLaunchProbeTimeoutSeconds != value.PythonLaunchProbeTimeoutSeconds) UPilotTimingSettings.NotifySharedPreferenceChanged(nameof(Snapshot.PythonLaunchProbeTimeoutSeconds));
            if (previous.UpmRequestObservationTimeoutSeconds != value.UpmRequestObservationTimeoutSeconds) UPilotTimingSettings.NotifySharedPreferenceChanged(nameof(Snapshot.UpmRequestObservationTimeoutSeconds));
            if (previous.UpmCompletionCheckIntervalMs != value.UpmCompletionCheckIntervalMs) UPilotTimingSettings.NotifySharedPreferenceChanged(nameof(Snapshot.UpmCompletionCheckIntervalMs));
            if (previous.PackageUpdateRecoveryTimeoutSeconds != value.PackageUpdateRecoveryTimeoutSeconds) UPilotTimingSettings.NotifySharedPreferenceChanged(nameof(Snapshot.PackageUpdateRecoveryTimeoutSeconds));
            if (previous.UpdateCenterPostOperationDelaySeconds != value.UpdateCenterPostOperationDelaySeconds) UPilotTimingSettings.NotifySharedPreferenceChanged(nameof(Snapshot.UpdateCenterPostOperationDelaySeconds));
            if (previous.AutoUpdateEnabled != value.AutoUpdateEnabled) UPilotTimingSettings.NotifySharedPreferenceChanged(nameof(Snapshot.AutoUpdateEnabled));
            if (previous.AutoUpdateCheckIntervalMinutes != value.AutoUpdateCheckIntervalMinutes) UPilotTimingSettings.NotifySharedPreferenceChanged(nameof(Snapshot.AutoUpdateCheckIntervalMinutes));
            if (previous.WindowObservationTimeoutMs != value.WindowObservationTimeoutMs) UPilotTimingSettings.NotifySharedPreferenceChanged(nameof(Snapshot.WindowObservationTimeoutMs));
            if (previous.ModalCheckIntervalMs != value.ModalCheckIntervalMs) UPilotTimingSettings.NotifySharedPreferenceChanged(nameof(Snapshot.ModalCheckIntervalMs));
            if (changed == UPilotGeneralSettingsFields.None) return;
            var handlers = Changed;
            if (handlers == null) return;
            foreach (Action<UPilotGeneralSettingsFields> handler in handlers.GetInvocationList())
                try { handler(changed); }
                catch (Exception ex) { Logger.LogException(ex); }
        }

        internal static void Save(UPilotGeneralSettingsFields field, int value)
        {
            var candidate = Current.ToData();
            if (field == UPilotGeneralSettingsFields.MainWindowRefreshMs) candidate.mainWindowRefreshMs = Math.Max(100, Math.Min(5000, value));
            else if (field == UPilotGeneralSettingsFields.DebugWindowRefreshMs) candidate.debugWindowRefreshMs = Math.Max(100, Math.Min(5000, value));
            else if (field == UPilotGeneralSettingsFields.StepWindowRefreshMs) candidate.stepWindowRefreshMs = Math.Max(100, Math.Min(5000, value));
            else if (field == UPilotGeneralSettingsFields.ProfilerCaptureDefaultDurationSeconds) candidate.profilerCaptureDefaultDurationSeconds = Math.Max(1, Math.Min(3600, value));
            else if (field == UPilotGeneralSettingsFields.HeartbeatIntervalSeconds) candidate.heartbeatIntervalSeconds = Math.Max(1, Math.Min(600, value));
            else if (field == UPilotGeneralSettingsFields.HealthCheckIntervalSeconds) candidate.healthCheckIntervalSeconds = Math.Max(1, Math.Min(600, value));
            else if (field == UPilotGeneralSettingsFields.WatchdogIntervalSeconds) candidate.watchdogIntervalSeconds = Math.Max(1, Math.Min(60, value));
            else if (field == UPilotGeneralSettingsFields.BridgeReconnectDelaySeconds) candidate.bridgeReconnectDelaySeconds = Math.Max(1, Math.Min(60, value));
            else if (field == UPilotGeneralSettingsFields.ServiceOperationTimeoutSeconds) candidate.serviceOperationTimeoutSeconds = Math.Max(30, Math.Min(600, value));
            else if (field == UPilotGeneralSettingsFields.PythonLaunchProbeTimeoutSeconds) candidate.pythonLaunchProbeTimeoutSeconds = Math.Max(1, Math.Min(UPilotUserSettingsData.MaxPythonLaunchProbeTimeoutSeconds, value));
            else if (field == UPilotGeneralSettingsFields.UpmRequestObservationTimeoutSeconds) candidate.upmRequestObservationTimeoutSeconds = Math.Max(30, Math.Min(3600, value));
            else if (field == UPilotGeneralSettingsFields.UpmCompletionCheckIntervalMs) candidate.upmCompletionCheckIntervalMs = Math.Max(50, Math.Min(1000, value));
            else if (field == UPilotGeneralSettingsFields.PackageUpdateRecoveryTimeoutSeconds) candidate.packageUpdateRecoveryTimeoutSeconds = Math.Max(30, Math.Min(3600, value));
            else if (field == UPilotGeneralSettingsFields.UpdateCenterPostOperationDelaySeconds) candidate.updateCenterPostOperationDelaySeconds = Math.Max(1, Math.Min(60, value));
            else if (field == UPilotGeneralSettingsFields.WindowObservationTimeoutMs)
            {
                candidate.windowObservationTimeoutMs = Math.Max(500, Math.Min(30000, value));
                candidate.modalCheckIntervalMs = Math.Min(candidate.modalCheckIntervalMs, candidate.windowObservationTimeoutMs / 2);
            }
            else if (field == UPilotGeneralSettingsFields.ModalCheckIntervalMs)
                candidate.modalCheckIntervalMs = Math.Max(50, Math.Min(Math.Min(1000, candidate.windowObservationTimeoutMs / 2), value));
            else throw new ArgumentOutOfRangeException(nameof(field));
            if (!UPilotUserSettings.TrySaveGeneralSettings(candidate, "", field, out var error)) throw new InvalidOperationException(error);
        }

        internal static IDisposable UseTestSettings(string absoluteTempSettingsPath)
        {
            if (string.IsNullOrWhiteSpace(absoluteTempSettingsPath) || !Path.IsPathRooted(absoluteTempSettingsPath))
                throw new ArgumentException("Tests require an absolute temporary settings path.", nameof(absoluteTempSettingsPath));
            return new TestScope(absoluteTempSettingsPath);
        }

        private sealed class TestScope : IDisposable
        {
            private readonly string _previousPath = PathOverride;
            private readonly Snapshot _previous = Current;
            private readonly bool _previousLoaded = IsLoaded;
            private readonly IDisposable _credentials;
            private readonly bool _previousConsole = Logger.LogToUnityConsole;
            private bool _disposed;
            internal TestScope(string path)
            {
                PathOverride = path;
                _credentials = UPilotGitHubConfiguration.OverrideTokenReaderForTests(() => UPilotUserSettings.ReadGithubApiTokenStrict(path), path);
                Refresh();
            }
            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                PathOverride = _previousPath;
                Publish(_previous);
                IsLoaded = _previousLoaded;
                _credentials.Dispose();
                Logger.LogToUnityConsole = _previousConsole;
            }
        }
    }
}
