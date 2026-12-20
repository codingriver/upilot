// -----------------------------------------------------------------------
// UPilot Editor - registered EditorPrefs keys and reset operations.
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using UnityEditor;

namespace CodingRiver.UPilot
{
    public static class UPilotPreferences
    {
        private const string McpManagerPrefix = "upilot.McpMgr.";
        private const string SetupCompletedPrefix = "upilot.SetupCompleted.";

        private static string _testProjectSuffix;
        internal static string ProjectSuffix => _testProjectSuffix ?? UPilotBridge.WsEndpointEditorPrefsKeySuffix;
        internal static IDisposable UseTestProjectSuffix(string suffix)
        {
            if (string.IsNullOrWhiteSpace(suffix)) throw new ArgumentException("A unique test suffix is required.", nameof(suffix));
            return new TestProjectSuffixScope(suffix);
        }
        private sealed class TestProjectSuffixScope : IDisposable
        {
            private readonly string _previous = _testProjectSuffix;
            private bool _disposed;
            internal TestProjectSuffixScope(string suffix)
            {
                _testProjectSuffix = suffix;
                UPilotPythonRuntimeSettings.ReloadBinding();
            }
            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                _testProjectSuffix = _previous;
                UPilotPythonRuntimeSettings.ReloadBinding();
                UPilotTimingSettings.PreferencesReset();
            }
        }

        public static string McpPythonEntryKey => $"{McpManagerPrefix}PythonEntry.{ProjectSuffix}";
        // Legacy keys remain discoverable for the explicit preferences reset.
        public static string McpLogLevelKey => $"{McpManagerPrefix}LogLevel.{ProjectSuffix}";
        public static string McpAutoStartKey => $"{McpManagerPrefix}AutoStart.{ProjectSuffix}";
        public static string SetupCompletedKey => SetupCompletedPrefix + ProjectSuffix;
        public static string BridgeEnabledKey => ProjectKey("CodingRiver.UPilot.BridgeEnabled");
        public static string DebugWireLogsKey => ProjectKey("upilot.DebugWireLogs");
        public static string EntityIdLogsKey => ProjectKey("upilot.EntityIdLogs");
        public static string VerboseLogsKey => ProjectKey("upilot.VerboseLogs"); // Legacy reset only.
        internal static string FlowRunnerTypePrefixKey => ProjectKey("upilot.FlowRunner.TypePrefix");

        internal static string ProjectKey(string key)
        {
            return $"{key}.{ProjectSuffix}";
        }

        public static IReadOnlyList<string> CurrentProjectKeys
        {
            get
            {
                var keys = new List<string>
                {
                    McpPythonEntryKey,
                    McpLogLevelKey,
                    McpAutoStartKey,
                    SetupCompletedKey,
                    BridgeEnabledKey,
                    DebugWireLogsKey,
                    EntityIdLogsKey,
                    VerboseLogsKey,
                    FlowRunnerTypePrefixKey,
                    UPilotPythonRuntimeSettings.BindingKey,
                    UPilotRuntimeToolHistory.PythonKey,
                    UPilotRuntimeToolHistory.UvKey,
                };
                keys.AddRange(UPilotAgentSetup.GetAgentRulesPreferenceKeysForCurrentProject());
                keys.AddRange(UPilotUpdateService.GetPreferenceKeysForCurrentProject());
                keys.AddRange(UPilotPackageUpdateLifecycle.GetPreferenceKeysForCurrentProject());
                return keys;
            }
        }

        public static int ResetCurrentProject()
        {
            var manager = UPilotMcpServerManager.Instance;
            int deletedCount = DeleteKeys(CurrentProjectKeys);
            manager.ResetPreferencesToDefaultsInMemory();
            UPilotBridge.Instance.ResetHeartbeatIntervalToDefault();
            UPilotTimingSettings.PreferencesReset();
            UPilotRuntimeToolHistory.Invalidate();
            UPilotPythonRuntimeSettings.ClearBindingCache();
            UPilotSetupState.ResetCompletionMarker();
            return deletedCount;
        }

        internal static int DeleteKeys(IEnumerable<string> keys)
        {
            if (keys == null) throw new ArgumentNullException(nameof(keys));

            int deletedCount = 0;
            foreach (string key in keys)
            {
                if (string.IsNullOrEmpty(key) || !EditorPrefs.HasKey(key))
                    continue;

                EditorPrefs.DeleteKey(key);
                deletedCount++;
            }
            return deletedCount;
        }
    }
}
