// SPDX-License-Identifier: MIT
using System;

namespace CodingRiver.UPilot
{
    /// <summary>Shared scheduling preferences. Finite operations freeze admitted values.</summary>
    internal static class UPilotTimingSettings
    {
        internal static event Action<string> Changed;
        internal static int HeartbeatIntervalSeconds { get => UPilotUserPreferences.Current.HeartbeatIntervalSeconds; set => UPilotUserPreferences.Save(UPilotGeneralSettingsFields.HeartbeatIntervalSeconds, value); }
        internal static int HealthCheckIntervalSeconds { get => UPilotUserPreferences.Current.HealthCheckIntervalSeconds; set => UPilotUserPreferences.Save(UPilotGeneralSettingsFields.HealthCheckIntervalSeconds, value); }
        internal static int ServiceOperationTimeoutSeconds { get => UPilotUserPreferences.Current.ServiceOperationTimeoutSeconds; set => UPilotUserPreferences.Save(UPilotGeneralSettingsFields.ServiceOperationTimeoutSeconds, value); }
        internal static int PythonLaunchProbeTimeoutSeconds { get => UPilotUserPreferences.Current.PythonLaunchProbeTimeoutSeconds; set => UPilotUserPreferences.Save(UPilotGeneralSettingsFields.PythonLaunchProbeTimeoutSeconds, value); }
        internal static int WatchdogIntervalSeconds { get => UPilotUserPreferences.Current.WatchdogIntervalSeconds; set => UPilotUserPreferences.Save(UPilotGeneralSettingsFields.WatchdogIntervalSeconds, value); }
        internal static int UpmRequestObservationTimeoutSeconds { get => UPilotUserPreferences.Current.UpmRequestObservationTimeoutSeconds; set => UPilotUserPreferences.Save(UPilotGeneralSettingsFields.UpmRequestObservationTimeoutSeconds, value); }
        internal static int UpmCompletionCheckIntervalMs { get => UPilotUserPreferences.Current.UpmCompletionCheckIntervalMs; set => UPilotUserPreferences.Save(UPilotGeneralSettingsFields.UpmCompletionCheckIntervalMs, value); }
        internal static int PackageUpdateRecoveryTimeoutSeconds { get => UPilotUserPreferences.Current.PackageUpdateRecoveryTimeoutSeconds; set => UPilotUserPreferences.Save(UPilotGeneralSettingsFields.PackageUpdateRecoveryTimeoutSeconds, value); }
        internal static int ProfilerCaptureDefaultDurationSeconds { get => UPilotUserPreferences.Current.ProfilerCaptureDefaultDurationSeconds; set => UPilotUserPreferences.Save(UPilotGeneralSettingsFields.ProfilerCaptureDefaultDurationSeconds, value); }
        internal static int WindowObservationTimeoutMs { get => UPilotUserPreferences.Current.WindowObservationTimeoutMs; set => UPilotUserPreferences.Save(UPilotGeneralSettingsFields.WindowObservationTimeoutMs, value); }
        internal static int ModalCheckIntervalMs { get => UPilotUserPreferences.Current.ModalCheckIntervalMs; set => UPilotUserPreferences.Save(UPilotGeneralSettingsFields.ModalCheckIntervalMs, value); }
        internal static int BridgeReconnectDelaySeconds { get => UPilotUserPreferences.Current.BridgeReconnectDelaySeconds; set => UPilotUserPreferences.Save(UPilotGeneralSettingsFields.BridgeReconnectDelaySeconds, value); }
        internal static int MainWindowRefreshMs { get => UPilotUserPreferences.Current.MainWindowRefreshMs; set => UPilotUserPreferences.Save(UPilotGeneralSettingsFields.MainWindowRefreshMs, value); }
        internal static int DebugWindowRefreshMs { get => UPilotUserPreferences.Current.DebugWindowRefreshMs; set => UPilotUserPreferences.Save(UPilotGeneralSettingsFields.DebugWindowRefreshMs, value); }
        internal static int UpdateCenterPostOperationDelaySeconds { get => UPilotUserPreferences.Current.UpdateCenterPostOperationDelaySeconds; set => UPilotUserPreferences.Save(UPilotGeneralSettingsFields.UpdateCenterPostOperationDelaySeconds, value); }
        internal static int StepWindowRefreshMs { get => UPilotUserPreferences.Current.StepWindowRefreshMs; set => UPilotUserPreferences.Save(UPilotGeneralSettingsFields.StepWindowRefreshMs, value); }
        internal static void NotifySharedPreferenceChanged(string name)
        {
            var handlers = Changed;
            if (handlers == null) return;
            foreach (Action<string> handler in handlers.GetInvocationList())
                try { handler(name); }
                catch (Exception ex) { Logger.LogException(ex); }
        }
        internal static void PreferencesReset() => Changed?.Invoke("");
    }

}
