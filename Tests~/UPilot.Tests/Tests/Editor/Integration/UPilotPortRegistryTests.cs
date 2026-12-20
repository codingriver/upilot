using System;
using System.IO;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests
{
    public sealed class UPilotPortRegistryTests
    {
        private string _root;
        private string _settingsPath;
        private string _a;
        private string _b;
        private UPilotPortRegistry _registry;
        private string _originalError;
        private string _originalWarning;

        [SetUp]
        public void SetUp()
        {
            _originalError = UPilotPortRegistration.LastError;
            _originalWarning = UPilotPortRegistration.LastWarning;
            UPilotPortRegistration.LastError = "";
            UPilotPortRegistration.LastWarning = "";
            _root = Path.Combine(Path.GetTempPath(), "UPilot-port-tests-" + Guid.NewGuid().ToString("N"));
            _settingsPath = Path.Combine(_root, "settings.json");
            _a = Path.Combine(_root, "project-a");
            _b = Path.Combine(_root, "project-b");
            _registry = new UPilotPortRegistry(_settingsPath, _ => true);
        }

        [TearDown]
        public void TearDown()
        {
            UPilotPortRegistration.ReadRecovered(_settingsPath);
            var prefix = Path.Combine(Path.GetTempPath(), "UPilot-port-tests-");
            Assert.That(Path.GetFullPath(_root).StartsWith(prefix, StringComparison.OrdinalIgnoreCase), Is.True);
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
            UPilotPortRegistration.LastError = _originalError;
            UPilotPortRegistration.LastWarning = _originalWarning;
        }

        private static UPilotProjectConfigData Config(int ws, int http) =>
            new UPilotProjectConfigData { mcp = new UPilotMcpConfig { wsPort = ws, httpPort = http } };

        private static void DiskConfig(string project, int ws, int http) =>
            UPilotPortRegistry.AtomicWrite(UPilotPortRegistry.ConfigPath(project), JsonUtility.ToJson(Config(ws, http)));

        private string RegistryText() => File.Exists(_settingsPath) ? File.ReadAllText(_settingsPath) : "";

        private void AssertPorts(string project, int ws, int http) =>
            Assert.That(UPilotUserSettings.ReadProjectPorts(_settingsPath)[UPilotPortRegistry.NormalizeProject(project)],
                Is.EqualTo(new[] { ws, http }));

        private void ExpectError(string message) =>
            LogAssert.Expect(LogType.Error, new Regex(@"\[UPilotPorts\] operation=[\s\S]*registry=" +
                Regex.Escape(_settingsPath) + @"[\s\S]*" + Regex.Escape(message)));

        private void ExpectReadFallback(string exceptionType) =>
            LogAssert.Expect(LogType.Error, new Regex(@"\[UPilotUserSettings\] operation=读取参考端口登记; path=" +
                Regex.Escape(_settingsPath) + @"; error=[\s\S]*field=projectPorts[\s\S]*空表[\s\S]*" + exceptionType));





















































        [TestCase("null")]
        [TestCase("{\"D:/Project\":[18001,65536]}")]
        public void CorruptRegistrationUsesEmptyTableAndStillProbesWithoutWriting(string registration)
        {
            Directory.CreateDirectory(_root);
            File.WriteAllText(_settingsPath, "{\"projectPorts\":" + registration + "}");
            var before = RegistryText();
            var probes = new System.Collections.Generic.List<int>();
            var registry = new UPilotPortRegistry(_settingsPath, port => { probes.Add(port); return true; });
            ExpectReadFallback("InvalidDataException");
            Assert.That(registry.Recommend(_a, 18001, 19001, 100), Is.EqualTo((18001, 19001)));
            Assert.That(probes, Is.EqualTo(new[] { 18001, 18002, 19001 }));
            Assert.That(RegistryText(), Is.EqualTo(before));
            Assert.That(File.Exists(UPilotPortRegistry.ConfigPath(_a)), Is.False);
            Assert.That(UPilotPortRegistration.LastError, Is.Empty);
            Assert.That(UPilotPortRegistration.LastWarning, Is.Not.Empty);
        }



































    }
}
