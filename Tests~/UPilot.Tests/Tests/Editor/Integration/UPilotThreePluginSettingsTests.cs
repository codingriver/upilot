// SPDX-License-Identifier: MIT
using System;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests
{
    [TestFixture("MemoryExplorerEnabled", "memoryExplorerEnabled")]
    [TestFixture("UGUILayoutEnabled", "uguiLayoutEnabled")]
    [TestFixture("RenderingDiagnosticsEnabled", "renderingDiagnosticsEnabled")]
    public sealed class UPilotThreePluginSettingsTests
    {
        private readonly string _draftField, _jsonField;
        private UPilotTemporaryUserSettings _settings;
        private string PathName => _settings.SettingsPath;
        private UPilotGeneralSettingsFields Field => (UPilotGeneralSettingsFields)Enum.Parse(typeof(UPilotGeneralSettingsFields), _draftField);
        public UPilotThreePluginSettingsTests(string draftField, string jsonField) { _draftField = draftField; _jsonField = jsonField; }
        [SetUp] public void SetUp() => _settings = new UPilotTemporaryUserSettings();
        [TearDown] public void TearDown() { UPilotUserSettings.ReadFallbackRecovered("load", PathName); _settings.Dispose(); }
        private bool Read(object instance, string name) => (bool)instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).GetValue(instance);
        private void Enable(UPilotGeneralSettingsDraft draft, bool value = true) => typeof(UPilotGeneralSettingsDraft).GetField(_draftField, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(draft, value);
        private void Write(string text) { Directory.CreateDirectory(Path.GetDirectoryName(PathName)); File.WriteAllText(PathName, text); }

        [Test] public void MissingDefaultsOffAndEachFieldHasItsOwnMask()
        {
            Assert.That(Read(UPilotUserSettings.Load(PathName, out var error), _jsonField), Is.False);
            Assert.That(error, Is.Empty); Assert.That(File.Exists(PathName), Is.False);
            var draft = new UPilotGeneralSettingsDraft(); Enable(draft);
            Assert.That(draft.GetChanges(out _, out _), Is.EqualTo(Field));
            Assert.That((Field & UPilotGeneralSettingsFields.EditorPlugins), Is.EqualTo(Field));
        }

        [Test] public void SavePublishesOnlyVerifiedFieldPreservesUnknownAndDisablePersists()
        {
            Write("{\"future\":{\"keep\":17},\"mainWindowRefreshMs\":750,\"assetProbeEnabled\":true}");
            var draft = new UPilotGeneralSettingsDraft(); draft.Reload(PathName, out _, out _); Enable(draft);
            Assert.That(draft.TrySave(PathName, out var saved, out var error), Is.True, error);
            Assert.That(saved, Is.EqualTo(Field)); Assert.That(Read(UPilotUserPreferences.Current, _draftField), Is.True);
            Assert.That(File.ReadAllText(PathName), Does.Contain("future").And.Contain("17"));
            var loaded = UPilotUserSettings.Load(PathName, out _);
            Assert.That(loaded.mainWindowRefreshMs, Is.EqualTo(750)); Assert.That(loaded.assetProbeEnabled, Is.True);
            Enable(draft, false); Assert.That(draft.TrySave(PathName, out saved, out error), Is.True, error);
            Assert.That(saved, Is.EqualTo(Field)); Assert.That(Read(UPilotUserSettings.Load(PathName, out _), _jsonField), Is.False);
            Assert.That(draft.GetChanges(out _, out _), Is.EqualTo(UPilotGeneralSettingsFields.None));
        }

        [TestCase("missing")][TestCase("malformed")][TestCase("field")][TestCase("type")][TestCase("mismatch")]
        public void StrictReadbackFailureKeepsDraftAndBaseline(string mutation)
        {
            Write("{}"); var draft = new UPilotGeneralSettingsDraft(); Enable(draft);
            LogAssert.Expect(LogType.Error, new Regex("operation=save-general-settings; path=" + Regex.Escape(PathName)));
            Assert.That(draft.TrySave(PathName, out _, out _, () => {
                if (mutation == "missing") File.Delete(PathName);
                else Write(mutation == "malformed" ? "{" : mutation == "field" ? "{}" : "{\"" + _jsonField + "\":" + (mutation == "type" ? "\"true\"" : "false") + "}");
            }), Is.False);
            Assert.That(Read(draft, _draftField), Is.True); Assert.That(Read(draft.SavedDownloads, _jsonField), Is.False);
            Assert.That(draft.UnconfirmedFields, Is.EqualTo(Field));
        }

        [Test] public void InvalidFieldFallsBackWithoutReplacingDocumentOrValidFields()
        {
            Write("{\"" + _jsonField + "\":null,\"mainWindowRefreshMs\":750}"); var original = File.ReadAllBytes(PathName);
            LogAssert.Expect(LogType.Error, new Regex("operation=load; path=" + Regex.Escape(PathName)));
            var value = UPilotUserSettings.Load(PathName, out var error);
            Assert.That(Read(value, _jsonField), Is.False); Assert.That(error, Is.Not.Empty);
            Assert.That(value.mainWindowRefreshMs, Is.EqualTo(750)); Assert.That(File.ReadAllBytes(PathName), Is.EqualTo(original));
        }

        [Test] public void FocusPreservesEditedFieldAndNoOpNeverReadsMalformedFile()
        {
            var draft = new UPilotGeneralSettingsDraft(); Enable(draft);
            Write("{\"" + _jsonField + "\":true,\"rendererSortingEnabled\":true}"); draft.Reload(PathName, out _, out _);
            Assert.That(Read(draft, _draftField), Is.True); Assert.That(Read(draft.SavedDownloads, _jsonField), Is.False);
            Assert.That(draft.RendererSortingEnabled, Is.True);
            Write("malformed"); var unchanged = new UPilotGeneralSettingsDraft();
            Assert.That(unchanged.TrySave(PathName, out var saved, out var error), Is.True, error);
            Assert.That(saved, Is.EqualTo(UPilotGeneralSettingsFields.None)); Assert.That(File.ReadAllText(PathName), Is.EqualTo("malformed"));
        }

        [Test] public void ThreeFieldsSaveTogetherAndDoNotShareBits()
        {
            var draft = new UPilotGeneralSettingsDraft { MemoryExplorerEnabled = true, UGUILayoutEnabled = true, RenderingDiagnosticsEnabled = true };
            var mask = UPilotGeneralSettingsFields.MemoryExplorerEnabled | UPilotGeneralSettingsFields.UGUILayoutEnabled | UPilotGeneralSettingsFields.RenderingDiagnosticsEnabled;
            Assert.That(draft.TrySave(PathName, out var saved, out var error), Is.True, error); Assert.That(saved, Is.EqualTo(mask));
            var value = UPilotUserSettings.Load(PathName, out error);
            Assert.That(value.memoryExplorerEnabled && value.uguiLayoutEnabled && value.renderingDiagnosticsEnabled, Is.True);
            Assert.That(value.assetProbeEnabled, Is.False);
        }
    }
}
