// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using CodingRiver.UPilot.Lifecycle;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests
{
    public sealed class UPilotProjectSettingsTests
    {
        private string _directory, _path;
        private IDisposable _preferencesScope;
        private readonly Dictionary<string, object> _preferences = new Dictionary<string, object>();
        private UPilotProjectSettingsStorage _storage;
        private UPilotProjectSettingsDraft _draft;
        private int _writes, _applications;

        [SetUp]
        public void SetUp()
        {
            _directory = Path.Combine(Path.GetTempPath(), "UPilotProjectSettingsTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory);
            _path = Path.Combine(_directory, "config.json");
            File.WriteAllText(_path, WithEndpoints());
            _preferencesScope = UPilotPreferences.UseTestProjectSuffix("project-settings-" + Guid.NewGuid().ToString("N"));
            _storage = new UPilotProjectSettingsStorage {
                ConfigPath = _path,
                HasPreference = key => _preferences.ContainsKey(key),
                ReadPreference = (key, fallback) => _preferences.TryGetValue(key, out var value) ? value : fallback,
                WritePreference = (key, value) => { ++_writes; _preferences[key] = value; },
                WriteDocument = (path, json) => { ++_writes; File.WriteAllText(path, json); },
                PortAvailable = _ => true,
                StopReason = () => "",
                SaveStopped = save => save(),
                ValidatePython = _ => Task.CompletedTask,
                ApplyVerified = (_, __) => ++_applications,
                NotifyChanged = () => { },
            };
            _draft = new UPilotProjectSettingsDraft(_storage);
        }

        [TearDown]
        public void TearDown()
        {
            _preferencesScope.Dispose();
            _preferences.Clear(); _writes = _applications = 0;
            if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
        }











        [Test]
        public async Task JsonSaveRemovesLegacyMaintenanceSettingsAndPreservesOtherFields()
        {
            File.WriteAllText(_path, WithEndpoints("\"outputs\":{\"retentionDays\":3,\"unknown\":true},\"aiServiceMaintenance\":{\"approved\":false,\"projectPath\":\"old-project\",\"autoHardStopOnSoftFailure\":true},\"safety\":{\"writeAccessApproved\":false},\"unknown\":{\"keep\":7}"));
            _draft.Reload(out var error);
            Assert.That(error, Is.Empty);
            _draft.Values.outputRetentionDays = 9;
            File.WriteAllText(_path, File.ReadAllText(_path).Replace("\"keep\":7", "\"keep\":8"));
            var result = await _draft.SaveAsync();
            Assert.That(result.Success, Is.True, result.Message);
            var root = UPilotUserSettings.ReadDocument(_path, true);
            Assert.That(UPilotUserSettings.FindProperty(root, "aiServiceMaintenance"), Is.Null);
            Assert.That(UPilotUserSettings.FindProperty(UPilotUserSettings.FindProperty(root, "safety"), "writeAccessApproved").Value,
                Is.EqualTo("false"));
            Assert.That(UPilotUserSettings.FindProperty(UPilotUserSettings.FindProperty(root, "unknown"), "keep").Value, Is.EqualTo("8"));
            Assert.That(_writes, Is.EqualTo(1));
            Assert.That(_draft.HasChanges, Is.False);
        }

















































        [TestCase("Debug")]
        [TestCase("Info")]
        [TestCase("Warning")]
        [TestCase("Error")]
        [TestCase("Exception")]
        public async Task ProjectLogLevelUsesVerifiedProjectDocumentWhileServerIsRunning(string level)
        {
            string initial = level == "Debug" ? "Info" : "Debug";
            File.WriteAllText(_path, WithEndpoints("\"outputs\":{\"logLevel\":\"" + initial + "\",\"retentionDays\":12}"));
            _storage.StopReason = () => throw new AssertionException("Log levels do not require a stopped service.");
            _draft.Reload(out var error);
            Assert.That(error, Is.Empty);
            _draft.Values.logLevel = level;
            var result = await _draft.SaveAsync();
            Assert.That(result.Success, Is.True, result.Message);
            var actual = UPilotProjectConfig.Parse(File.ReadAllText(_path));
            Assert.That(actual.outputs.logLevel, Is.EqualTo(level));
            Assert.That(actual.outputs.retentionDays, Is.EqualTo(12));
            Assert.That(_writes, Is.EqualTo(1));
            Assert.That(_applications, Is.EqualTo(1));
            Assert.That(_preferences, Is.Empty);
        }

        [Test] public void MissingLogLevelDefaultsToInfo() =>
            Assert.That(UPilotProjectConfig.Parse("{}").outputs.logLevel, Is.EqualTo("Info"));

        [TestCase("{}")]
        [TestCase("{\"safety\":{},\"aiServiceMaintenance\":{}}")]
        public void MissingWritePermissionDefaultsToApproved(string json)
        {
            var config = UPilotProjectConfig.Parse(json);
            Assert.That(config.safety.writeAccessApproved, Is.True);
        }

        [TestCase("{\"approved\":false,\"projectPath\":\"old-project\",\"autoHardStopOnSoftFailure\":true}")]
        [TestCase("null")]
        [TestCase("false")]
        public void LegacyMaintenanceSettingsAreIgnoredAndNotReserialized(string legacy)
        {
            var config = UPilotProjectConfig.Parse("{\"safety\":{\"writeAccessApproved\":false},\"aiServiceMaintenance\":" + legacy + "}");
            Assert.That(config.safety.writeAccessApproved, Is.False);
            Assert.That(UPilotProjectConfig.Serialize(config), Does.Not.Contain("aiServiceMaintenance"));
        }

        [TestCase("{\"safety\":{\"writeAccessApproved\":\"true\"}}")]
        public void InvalidProjectPermissionsDoNotBecomeDefaults(string json)
        {
            Assert.Throws<InvalidDataException>(() => UPilotProjectConfig.Parse(json));
        }

        private static void ExpectSaveError() => LogAssert.Expect(LogType.Error, new Regex(@"\[UPilotProjectSettings\] operation=save;"));

        private static string WithEndpoints(string properties = "") =>
            "{\"mcp\":{\"wsHost\":\"127.0.0.1\",\"wsPort\":8765,\"httpPort\":8011}" +
            (string.IsNullOrEmpty(properties) ? "" : "," + properties) + "}";
    }
}
