// User-wide settings use isolated files; never touch real user preferences.
// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests
{
    internal sealed class UPilotTemporaryUserSettings : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "UPilotSharedSettingsTests", Guid.NewGuid().ToString("N"));
        private readonly IDisposable _scope;
        internal string SettingsPath => Path.Combine(_directory, "settings.json");
        internal UPilotTemporaryUserSettings() { _scope = UPilotUserPreferences.UseTestSettings(SettingsPath); }
        public void Dispose() { _scope.Dispose(); if (Directory.Exists(_directory)) Directory.Delete(_directory, true); }
    }

    public sealed class UPilotUserSettingsTests
    {
        private string _directory;
        private IDisposable _settingsScope;
        private string ConfigPath => Path.Combine(_directory, ".upilot", "settings.json");

        [SetUp]
        public void SetUp()
        {
            _directory = Path.Combine(Path.GetTempPath(), "UPilotUserSettingsTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory);
            _settingsScope = UPilotUserPreferences.UseTestSettings(ConfigPath);
        }

        [TearDown]
        public void TearDown()
        {
            UPilotUserSettings.ReadFallbackRecovered("load", ConfigPath);
            UPilotUserSettings.ReadFallbackRecovered("read-github-token", ConfigPath);
            _settingsScope?.Dispose();
            if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
        }

        [Test]
        public void MissingAgentPermissionsUseFullCatalogWithoutSavingAndRespectRevocation()
        {
            UPilotUserPreferences.Refresh();
            var initial = UPilotUserPreferences.Current;
            AssertDefaultAgentAuthorization(initial.AgentAuthorization);
            Assert.That(initial.AiQueueCleanupAllowed, Is.True);
            Assert.That(File.Exists(ConfigPath), Is.False, "Reading defaults must not persist an approval.");

            WriteConfig("{\"aiQueueCleanupAllowed\":false,\"agentAuthorization\":{\"automationAuthorizationScopes\":[]}}");
            var before = File.ReadAllBytes(ConfigPath);
            UPilotUserPreferences.Refresh();
            Assert.That(UPilotUserPreferences.Current.AgentAuthorization.automationAuthorizationScopes, Is.Empty);
            Assert.That(UPilotUserPreferences.Current.AiQueueCleanupAllowed, Is.False);
            Assert.That(File.ReadAllBytes(ConfigPath), Is.EqualTo(before));
        }

        [Test]
        public void PythonLaunchTimeoutSavesOnlyItsFieldAndRejectsInvalidDrafts()
        {
            WriteConfig("{\"other\":17}");
            var draft = new UPilotGeneralSettingsDraft();
            draft.Reload(ConfigPath, out var loadError, out _);
            Assert.That(loadError, Is.Null.Or.Empty);
            Assert.That(draft.PythonLaunchProbeTimeoutSeconds, Is.EqualTo("15"));
            draft.PythonLaunchProbeTimeoutSeconds = "23";
            Assert.That(draft.TrySave(ConfigPath, out var changed, out var error), Is.True, error);
            Assert.That(changed, Is.EqualTo(UPilotGeneralSettingsFields.PythonLaunchProbeTimeoutSeconds));
            UPilotUserPreferences.Refresh();
            Assert.That(UPilotTimingSettings.PythonLaunchProbeTimeoutSeconds, Is.EqualTo(23));
            var reloaded = new UPilotGeneralSettingsDraft();
            reloaded.Reload(ConfigPath, out _, out _);
            Assert.That(reloaded.PythonLaunchProbeTimeoutSeconds, Is.EqualTo("23"));
            Assert.That(reloaded.GetChanges(out _, out _), Is.EqualTo(UPilotGeneralSettingsFields.None));
            var saved = File.ReadAllText(ConfigPath);
            Assert.That(saved, Does.Contain("\"other\""));
            foreach (var invalid in new[] { "0", "601", "abc" })
            {
                reloaded.PythonLaunchProbeTimeoutSeconds = invalid;
                Assert.That(() => reloaded.GetChanges(out _, out _), Throws.InstanceOf<ArgumentException>());
            }
            Assert.That(File.ReadAllText(ConfigPath), Is.EqualTo(saved));
        }

        [TestCase(15, 30000, 15000)]
        [TestCase(23, 30000, 23000)]
        [TestCase(23, 8000, 8000)]
        public void PythonLaunchProbesShareTheConfiguredAndParentDeadline(int configured, int parentMs, int expectedMs)
        {
            UPilotTimingSettings.PythonLaunchProbeTimeoutSeconds = configured;
            var venv = Directory.CreateDirectory(Path.Combine(_directory, "venv")).FullName;
            var python = Path.Combine(venv, "python.exe");
            var basePython = Path.Combine(_directory, "python.exe");
            File.WriteAllBytes(python, Array.Empty<byte>());
            File.WriteAllBytes(basePython, Array.Empty<byte>());
            var identity = new PythonLaunchIdentity { implementation = "CPython", major = 3, minor = 11,
                processId = 1, executable = python, baseExecutable = basePython, prefix = venv,
                basePrefix = _directory, moduleSearchPaths = new[] { venv } };
            long now = 0;
            var observed = new List<int>();
            PythonLaunchProbe.Configure(new ServerLaunchSpec { projectPath = _directory }, python, true,
                MonotonicProbeBudget.FromDeadline(parentMs, () => now), (info, remaining) => {
                    observed.Add(remaining.RemainingMilliseconds());
                    if (observed.Count == 1) now += 6000;
                    return identity;
                }, checkDependencies: false);
            Assert.That(observed, Is.EqualTo(new[] { expectedMs, expectedMs - 6000 }));
        }

        private static readonly object[][] ExpertParameterCases = {
            new object[] { "heartbeatIntervalSeconds", "HeartbeatIntervalSeconds", 3, 1, 600 },
            new object[] { "healthCheckIntervalSeconds", "HealthCheckIntervalSeconds", 20, 1, 600 },
            new object[] { "watchdogIntervalSeconds", "WatchdogIntervalSeconds", 2, 1, 60 },
            new object[] { "bridgeReconnectDelaySeconds", "BridgeReconnectDelaySeconds", 1, 1, 60 },
            new object[] { "serviceOperationTimeoutSeconds", "ServiceOperationTimeoutSeconds", 120, 30, 600 },
            new object[] { "pythonLaunchProbeTimeoutSeconds", "PythonLaunchProbeTimeoutSeconds", 15, 1, 600 },
            new object[] { "upmRequestObservationTimeoutSeconds", "UpmRequestObservationTimeoutSeconds", 600, 30, 3600 },
            new object[] { "upmCompletionCheckIntervalMs", "UpmCompletionCheckIntervalMs", 100, 50, 1000 },
            new object[] { "packageUpdateRecoveryTimeoutSeconds", "PackageUpdateRecoveryTimeoutSeconds", 600, 30, 3600 },
            new object[] { "updateCenterPostOperationDelaySeconds", "UpdateCenterPostOperationDelaySeconds", 10, 1, 60 },
            new object[] { "windowObservationTimeoutMs", "WindowObservationTimeoutMs", 5000, 500, 30000 },
            new object[] { "modalCheckIntervalMs", "ModalCheckIntervalMs", 100, 50, 1000 },
        };

        private static UPilotGeneralSettingsFields ExpertFlag(string name) =>
            (UPilotGeneralSettingsFields)Enum.Parse(typeof(UPilotGeneralSettingsFields), name);
        private static FieldInfo ExpertDraftField(string name) =>
            typeof(UPilotGeneralSettingsDraft).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
        private static int ExpertSnapshotValue(UPilotUserPreferences.Snapshot snapshot, string name) =>
            (int)typeof(UPilotUserPreferences.Snapshot).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(snapshot);


















































































































































































































        [Test]
        public void AgentAuthorizationNoOpSaveDoesNotReadOrRepairMalformedDocument()
        {
            const string original = "{broken";
            WriteConfig(original);
            Assert.That(new UPilotGeneralSettingsDraft().TrySave(ConfigPath, out var saved, out var error,
                () => Assert.Fail("No-op saves must not verify.")), Is.True, error);
            Assert.That(saved, Is.EqualTo(UPilotGeneralSettingsFields.None));
            Assert.That(File.ReadAllText(ConfigPath), Is.EqualTo(original));
        }


























        private static readonly (string name, UPilotGeneralSettingsFields field, bool fallback)[] EditorPluginCases =
        {
            ("consoleCopyEnabled", UPilotGeneralSettingsFields.ConsoleCopyEnabled, false),
            ("hierarchyToolsEnabled", UPilotGeneralSettingsFields.HierarchyToolsEnabled, true),
            ("rendererSortingEnabled", UPilotGeneralSettingsFields.RendererSortingEnabled, false),
        };

        private static IEnumerable<TestCaseData> InvalidEditorPluginCases()
        {
            foreach (var plugin in EditorPluginCases)
                foreach (var invalid in new[] { "null", "1", "\"true\"", "[]" })
                    yield return new TestCaseData(plugin.name, invalid, plugin.fallback);
        }

        private static IEnumerable<TestCaseData> EditorPluginReadbackCases()
        {
            foreach (var plugin in EditorPluginCases)
                foreach (var replacement in new[] { "missing-file", "malformed", "missing-field", "wrong-type", "mismatch" })
                    yield return new TestCaseData(plugin.name, (int)plugin.field, plugin.fallback, replacement);
        }

        private static void SetEditorPluginDraft(UPilotGeneralSettingsDraft draft, string name, bool value)
        {
            switch (name)
            {
                case "consoleCopyEnabled": draft.ConsoleCopyEnabled = value; break;
                case "hierarchyToolsEnabled": draft.HierarchyToolsEnabled = value; break;
                case "rendererSortingEnabled": draft.RendererSortingEnabled = value; break;
                default: throw new ArgumentOutOfRangeException(nameof(name));
            }
        }

        private static bool EditorPluginValue(UPilotUserSettingsData data, string name) => name switch
        {
            "consoleCopyEnabled" => data.consoleCopyEnabled,
            "hierarchyToolsEnabled" => data.hierarchyToolsEnabled,
            "rendererSortingEnabled" => data.rendererSortingEnabled,
            _ => throw new ArgumentOutOfRangeException(nameof(name)),
        };













        private static void AssertDefaultAgentAuthorization(UPilotAutomationAuthorizationConfig authorization)
        {
            Assert.That(authorization.automationAuthorizationScopes, Is.EquivalentTo(
                UPilotAutomationAuthorizationCatalog.All.Select(scope => scope.key)));
            Assert.That(authorization.automationAuthorizationCatalogHash, Is.EqualTo(UPilotAutomationAuthorizationCatalog.Hash));
            Assert.That(authorization.automationAuthorizationScopeVersion, Is.EqualTo(UPilotAutomationAuthorizationCatalog.ScopeVersion));
            Assert.That(authorization.automationAuthorizationApprovedAtUtc, Is.Empty);
            Assert.That(UPilotAutomationAuthorizationCatalog.IsFull(authorization), Is.True);
        }

        private string ProjectPath(string name) => Path.Combine(_directory, "Projects", name).Replace('\\', '/');

        private static string JsonString(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

        private void WriteConfig(string json)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath));
            File.WriteAllText(ConfigPath, json);
        }

        private static void ExpectFailure(string operation, string path) =>
            LogAssert.Expect(LogType.Error, new Regex(Regex.Escape($"[UPilotUserSettings] operation={operation}; path={path}; error=")));

        private static void AssertDefaults(UPilotUserSettingsData settings)
        {
            Assert.That(settings.maxSegmentSizeBytes, Is.EqualTo(524288));
            Assert.That(settings.maxConcurrentSegmentRequests, Is.EqualTo(8));
            Assert.That(settings.mainWindowRefreshMs, Is.EqualTo(400));
            Assert.That(settings.debugWindowRefreshMs, Is.EqualTo(300));
            Assert.That(settings.stepWindowRefreshMs, Is.EqualTo(1000));
            Assert.That(settings.logToUnityConsole, Is.True);
            Assert.That(settings.profilerCaptureDefaultDurationSeconds, Is.EqualTo(30));
            Assert.That(settings.unsavedScenePolicy, Is.EqualTo("block"));
            Assert.That(settings.aiQueueCleanupAllowed, Is.True);
            AssertDefaultAgentAuthorization(settings.agentAuthorization);
            foreach (var item in ExpertParameterCases)
                Assert.That(typeof(UPilotUserSettingsData).GetField((string)item[0]).GetValue(settings), Is.EqualTo(item[2]), (string)item[0]);
        }
    }
}
