// SPDX-License-Identifier: MIT
using System;
using System.IO;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests
{
    public sealed class UPilotAssetProbeSettingsTests
    {
        private UPilotTemporaryUserSettings _settings;
        private string ConfigPath => _settings.SettingsPath;

        [SetUp] public void SetUp() { _settings = new UPilotTemporaryUserSettings(); }
        [TearDown] public void TearDown()
        {
            UPilotUserSettings.ReadFallbackRecovered("load", ConfigPath);
            _settings.Dispose();
        }
        private void Write(string json)
        { Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)); File.WriteAllText(ConfigPath, json); }

        [Test]
        public void WorkbenchMenusFollowSavedAssetProbeSetting()
        {
            if (!UPilotEditorExtensions.Observe("assetprobe").Available)
                Assert.Ignore("AssetProbe integration is excluded from this Editor build.");

            try
            {
                UPilotEditorExtensions.ApplySavedPreferences(UPilotUserPreferences.Current);
                AssertWorkbenchMenus(visible: false);

                var draft = new UPilotGeneralSettingsDraft { AssetProbeEnabled = true };
                AssertWorkbenchMenus(visible: false);
                Assert.That(draft.TrySave(ConfigPath, out _, out var error), Is.True, error);
                UPilotEditorExtensions.ApplySavedPreferences(UPilotUserPreferences.Current);
                UPilotEditorExtensions.ApplySavedPreferences(UPilotUserPreferences.Current);
                AssertWorkbenchMenus(visible: true);

                draft.AssetProbeEnabled = false;
                AssertWorkbenchMenus(visible: true);
                Assert.That(draft.TrySave(ConfigPath, out _, out error), Is.True, error);
                UPilotEditorExtensions.ApplySavedPreferences(UPilotUserPreferences.Current);
                AssertWorkbenchMenus(visible: false);
            }
            finally
            {
                _settings.Dispose();
                UPilotEditorExtensions.ApplySavedPreferences(UPilotUserPreferences.Current);
            }
        }

        private static void AssertWorkbenchMenus(bool visible)
        {
            foreach (var root in new[] { "UPilot", "Window/Analysis", "Tools" })
            {
                // The Tools menu can be absent when no installed package has a command under it.
                var menus = Unsupported.GetSubmenus(root) ?? Array.Empty<string>();
                var expectedPath = root + "/资产工作台";
                Assert.That(Array.FindAll(menus, path => path == expectedPath).Length,
                    Is.EqualTo(visible && root == "UPilot" ? 1 : 0), expectedPath);
                Assert.That(menus, Does.Not.Contain(root + "/资产审计中心"));
            }
        }

        [Test]
        public void MissingSettingDefaultsOffWithoutCreatingTheFile()
        {
            Assert.That(UPilotUserPreferences.Current.AssetProbeEnabled, Is.False);
            Assert.That(UPilotUserSettings.Load(ConfigPath, out var error).assetProbeEnabled, Is.False);
            Assert.That(error, Is.Empty);
            Assert.That(File.Exists(ConfigPath), Is.False);
        }

        [Test]
        public void OneFieldSavePreservesOtherSettingsAndPublishesOnlyAfterVerification()
        {
            Write("{\"unrelated\":{\"keep\":17},\"hierarchyToolsEnabled\":false,\"mainWindowRefreshMs\":750}");
            var draft = new UPilotGeneralSettingsDraft();
            draft.Reload(ConfigPath, out _, out _);
            draft.AssetProbeEnabled = true;
            Assert.That(draft.GetChanges(out _, out _), Is.EqualTo(UPilotGeneralSettingsFields.AssetProbeEnabled));
            Assert.That(UPilotUserPreferences.Current.AssetProbeEnabled, Is.False);
            Assert.That(draft.TrySave(ConfigPath, out var saved, out var error), Is.True, error);
            Assert.That(saved, Is.EqualTo(UPilotGeneralSettingsFields.AssetProbeEnabled));
            Assert.That(draft.SavedDownloads.assetProbeEnabled, Is.True);
            Assert.That(UPilotUserPreferences.Current.AssetProbeEnabled, Is.True);
            var json = File.ReadAllText(ConfigPath);
            Assert.That(json, Does.Contain("unrelated").And.Contain("17"));
            var loaded = UPilotUserSettings.Load(ConfigPath, out _);
            Assert.That(loaded.hierarchyToolsEnabled, Is.False);
            Assert.That(loaded.mainWindowRefreshMs, Is.EqualTo(750));
            Assert.That(draft.GetChanges(out _, out _), Is.EqualTo(UPilotGeneralSettingsFields.None));
        }

        [Test]
        public void NoOpSaveDoesNotReadOrRepairAnExistingMalformedFile()
        {
            Write("malformed existing file");
            var draft = new UPilotGeneralSettingsDraft();
            Assert.That(draft.TrySave(ConfigPath, out var saved, out var error), Is.True, error);
            Assert.That(saved, Is.EqualTo(UPilotGeneralSettingsFields.None));
            Assert.That(File.ReadAllText(ConfigPath), Is.EqualTo("malformed existing file"));
        }

        [Test]
        public void MultiFieldSaveVerifiesOnlySubmittedFieldsAndExplicitDisablePersistsFalse()
        {
            var draft = new UPilotGeneralSettingsDraft { AssetProbeEnabled = true, ConsoleCopyEnabled = true };
            var expected = UPilotGeneralSettingsFields.AssetProbeEnabled | UPilotGeneralSettingsFields.ConsoleCopyEnabled;
            Assert.That(draft.GetChanges(out _, out _), Is.EqualTo(expected));
            Assert.That(draft.TrySave(ConfigPath, out var saved, out var error, () =>
                Write("{\"assetProbeEnabled\":true,\"consoleCopyEnabled\":true,\"rendererSortingEnabled\":true}")), Is.True, error);
            Assert.That(saved, Is.EqualTo(expected));
            Assert.That(draft.SavedDownloads.rendererSortingEnabled, Is.False, "An unsubmitted baseline does not advance.");
            draft.AssetProbeEnabled = false;
            Assert.That(draft.TrySave(ConfigPath, out saved, out error), Is.True, error);
            Assert.That(saved, Is.EqualTo(UPilotGeneralSettingsFields.AssetProbeEnabled));
            var loaded = UPilotUserSettings.Load(ConfigPath, out _);
            Assert.That(loaded.assetProbeEnabled, Is.False);
            Assert.That(loaded.consoleCopyEnabled && loaded.rendererSortingEnabled, Is.True);
            Assert.That(UPilotUserPreferences.Current.AssetProbeEnabled, Is.False);
        }

        [TestCase("missing-file")]
        [TestCase("malformed")]
        [TestCase("missing-field")]
        [TestCase("wrong-type")]
        [TestCase("mismatch")]
        public void UnverifiedSavePreservesDraftBaselineAndRuntimeSetting(string mutation)
        {
            Write("{}");
            var draft = new UPilotGeneralSettingsDraft { AssetProbeEnabled = true };
            LogAssert.Expect(LogType.Error, new Regex("operation=save-general-settings; path=" + Regex.Escape(ConfigPath)));
            Assert.That(draft.TrySave(ConfigPath, out _, out var error, () => {
                if (mutation == "missing-file") File.Delete(ConfigPath);
                else Write(mutation == "malformed" ? "{" : mutation == "missing-field" ? "{}" :
                    mutation == "wrong-type" ? "{\"assetProbeEnabled\":\"true\"}" : "{\"assetProbeEnabled\":false}");
            }), Is.False);
            Assert.That(error, Is.Not.Empty);
            Assert.That(draft.AssetProbeEnabled, Is.True);
            Assert.That(draft.SavedDownloads.assetProbeEnabled, Is.False);
            Assert.That(UPilotUserPreferences.Current.AssetProbeEnabled, Is.False);
            Assert.That(draft.UnconfirmedFields, Is.EqualTo(UPilotGeneralSettingsFields.AssetProbeEnabled));
        }

        [TestCase("null")]
        [TestCase("1")]
        [TestCase("\"true\"")]
        public void InvalidAssetProbeFieldFallsBackOffWithoutDiscardingOtherValidFields(string invalid)
        {
            Write("{\"assetProbeEnabled\":" + invalid + ",\"mainWindowRefreshMs\":750}");
            var before = File.ReadAllBytes(ConfigPath);
            LogAssert.Expect(LogType.Error, new Regex("operation=load; path=" + Regex.Escape(ConfigPath)));
            var loaded = UPilotUserSettings.Load(ConfigPath, out var error);
            Assert.That(loaded.assetProbeEnabled, Is.False);
            Assert.That(loaded.mainWindowRefreshMs, Is.EqualTo(750));
            Assert.That(error, Is.Not.Empty);
            Assert.That(File.ReadAllBytes(ConfigPath), Is.EqualTo(before));
        }

        [Test]
        public void FocusRefreshRetainsEditedDraftAndRefreshesUnchangedFields()
        {
            var draft = new UPilotGeneralSettingsDraft { AssetProbeEnabled = true };
            Write("{\"assetProbeEnabled\":true,\"rendererSortingEnabled\":true}");
            draft.Reload(ConfigPath, out _, out _);
            Assert.That(draft.AssetProbeEnabled, Is.True);
            Assert.That(draft.SavedDownloads.assetProbeEnabled, Is.False, "Keep the original baseline of an edited field.");
            Assert.That(draft.RendererSortingEnabled, Is.True);
            Assert.That(draft.SavedDownloads.rendererSortingEnabled, Is.True);
        }
    }
}
