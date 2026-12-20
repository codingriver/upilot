// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Codingriver.AssetProbe.Editor;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace CodingRiver.UPilot.Tests.AssetProbe
{
    public sealed class AssetWorkbenchNavigationTests
    {
        private static readonly FieldInfo ConfigData = typeof(AuditConfigStore).GetField("s_data", BindingFlags.NonPublic | BindingFlags.Static);
        private static readonly FieldInfo IndexSettings = typeof(AuditConfigStore).GetField("s_dependencyIndexSettings", BindingFlags.NonPublic | BindingFlags.Static);
        private readonly List<AuditPageBase> _pages = new List<AuditPageBase>();
        private object _previousConfig, _previousIndexSettings;
        private bool _configReplaced;
        private string _folder, _prefabPath, _texturePath;
        private GameObject _prefab;
        private Texture2D _texture;
        private Sprite _sprite;
        private Object _folderAsset;

        [SetUp]
        public void SetUp()
        {
            AssertIdle();
            Assert.That(ConfigData, Is.Not.Null); Assert.That(IndexSettings, Is.Not.Null);
            _previousConfig = ConfigData.GetValue(null); _previousIndexSettings = IndexSettings.GetValue(null);
            _configReplaced = true;
            // Even a page with restorePreferences=false reads ActiveTemplate from its constructor.
            // Seed isolated memory before constructing pages so EnsureLoaded cannot create real preferences.
            ConfigData.SetValue(null, new AuditConfigData
            { Templates = new List<AuditConfigTemplate> { new AuditConfigTemplate { Name = "Navigation fixture" } } });
            IndexSettings.SetValue(null, new DependencyIndexLocalSettings());
            _folder = "Assets/__UPilotWorkbenchNavigation_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets", Path.GetFileName(_folder));
            _folderAsset = AssetDatabase.LoadMainAssetAtPath(_folder);
            _prefabPath = _folder + "/target.prefab";
            Scene preview = EditorSceneManager.NewPreviewScene();
            GameObject root = null;
            try
            {
                root = new GameObject("WorkbenchTarget");
                SceneManager.MoveGameObjectToScene(root, preview);
                root.AddComponent<BoxCollider>();
                _prefab = PrefabUtility.SaveAsPrefabAsset(root, _prefabPath);
            }
            finally
            {
                if (root != null) Object.DestroyImmediate(root);
                EditorSceneManager.ClosePreviewScene(preview);
            }
            _texturePath = _folder + "/sprite.asset";
            _texture = new Texture2D(2, 2) { name = "Texture" };
            AssetDatabase.CreateAsset(_texture, _texturePath);
            _sprite = Sprite.Create(_texture, new Rect(0, 0, 2, 2), Vector2.zero); _sprite.name = "Sprite";
            AssetDatabase.AddObjectToAsset(_sprite, _texturePath);
            AssetDatabase.SaveAssetIfDirty(_texture);
            Assert.That(_prefab, Is.Not.Null); Assert.That(EditorUtility.IsPersistent(_sprite), Is.True);
        }

        [TearDown]
        public void TearDown()
        {
            try
            {
                foreach (AuditPageBase page in _pages) page.Dispose();
                _pages.Clear();
                AssertIdle();
            }
            finally
            {
                try
                {
                    if (!string.IsNullOrEmpty(_folder) && AssetDatabase.IsValidFolder(_folder))
                        Assert.That(AssetDatabase.DeleteAsset(_folder), Is.True, "Could not delete test-owned workbench assets.");
                    Assert.That(AssetDatabase.IsValidFolder(_folder), Is.False, "Test-owned folder remains after cleanup.");
                }
                finally
                {
                    if (_configReplaced)
                    {
                        ConfigData.SetValue(null, _previousConfig); IndexSettings.SetValue(null, _previousIndexSettings);
                        _configReplaced = false;
                    }
                }
            }
        }

        private T Own<T>(T page) where T : AuditPageBase { _pages.Add(page); return page; }

        private static AuditRequest Capture(AuditPageBase page)
        {
            MethodInfo capture = page.GetType().GetMethod("CaptureRequest", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(capture, Is.Not.Null);
            return (AuditRequest)capture.Invoke(page, null);
        }

        private static void AssertIdle()
        {
            AuditPluginObservation observation = AuditPluginRuntime.Observe();
            Assert.That(observation.hasActiveWork, Is.False, "Navigation must not own or replace scan work.");
            Assert.That(observation.holdsUnityResources, Is.False);
            Assert.That(observation.cleanupPending, Is.False);
            Assert.That(DependencyGuidIndexService.HasPendingWork, Is.False, "Navigation must not start a dependency index.");
        }

        [TestCase(AuditMode.DirectDependency)]
        [TestCase(AuditMode.RecursiveDependency)]
        [TestCase(AuditMode.DependencyHierarchy)]
        public void DependencyNavigationOnlyPreparesTheSelectedAsset(AuditMode mode)
        {
            var page = Own(new DependencyAuditPage(mode, false)); long generation = DependencyGuidIndexService.Generation;
            Assert.That(page.TrySetTarget(_texture, out string error), Is.True, error);
            AuditRequest request = Capture(page);
            Assert.That(request.mode, Is.EqualTo(mode.ToString()));
            Assert.That(request.targetAssetPath, Is.EqualTo(_texturePath));
            Assert.That(request.targetGlobalObjectId, Is.EqualTo(AuditRequestIdentity.GlobalId(_texture)));
            Assert.That(page.IsRunning, Is.False); Assert.That(page.CurrentResult.Items, Is.Empty);
            Assert.That(DependencyGuidIndexService.Generation, Is.EqualTo(generation)); AssertIdle();
        }

        [TestCase(AuditMode.DirectReverseDependency)]
        [TestCase(AuditMode.RecursiveReverseDependency)]
        [TestCase(AuditMode.ReverseDependencyHierarchy)]
        [TestCase(AuditMode.SpriteExactReference)]
        public void ReverseNavigationPreservesTheExactSubassetIdentity(AuditMode mode)
        {
            var page = Own(new ReverseDependencyAuditPage(mode, false));
            Assert.That(page.TrySetTarget(_sprite, out string error), Is.True, error);
            AuditRequest request = Capture(page);
            Assert.That(request.mode, Is.EqualTo(mode.ToString()));
            Assert.That(request.targetAssetPath, Is.EqualTo(_texturePath));
            Assert.That(request.targetLocalFileId, Is.EqualTo(AuditRequestIdentity.LocalId(_sprite)));
            Assert.That(request.targetGlobalObjectId, Is.EqualTo(AuditRequestIdentity.GlobalId(_sprite)));
            Assert.That(page.IsRunning, Is.False); AssertIdle();
        }

        [TestCase(AuditMode.PrefabNested)]
        [TestCase(AuditMode.PrefabVariant)]
        [TestCase(AuditMode.PrefabOverride)]
        [TestCase(AuditMode.PrefabReference)]
        [TestCase(AuditMode.PrefabColliderStatistics)]
        public void PrefabNavigationSwitchesBetweenExactPrefabAndFolderDrafts(AuditMode mode)
        {
            AuditPageBase page = mode == AuditMode.PrefabReference ? Own<AuditPageBase>(new PrefabReferenceAuditPage(false)) :
                mode == AuditMode.PrefabColliderStatistics ? Own<AuditPageBase>(new PrefabColliderStatisticsPage(false)) :
                Own<AuditPageBase>(new PrefabAuditPage(mode, false));
            var targetPage = (IAuditTargetPage)page;
            Assert.That(targetPage.TrySetTarget(_prefab, out string error), Is.True, error);
            AuditRequest selected = Capture(page);
            Assert.That(selected.scope, Is.EqualTo("SelectedPrefab")); Assert.That(selected.targetAssetPath, Is.EqualTo(_prefabPath));
            Assert.That(targetPage.TrySetTarget(_folderAsset, out error), Is.True, error);
            AuditRequest folder = Capture(page);
            Assert.That(folder.scope, Is.EqualTo("PrefabFolder")); Assert.That(folder.folder, Is.EqualTo(_folder));
            Assert.That(folder.targetAssetPath, Is.Null.Or.Empty, "Changing scope must clear the old prefab target.");
            Assert.That(page.IsRunning, Is.False); AssertIdle();
        }

        [Test]
        public void DependencyHealthAcceptsOnlyFolderAndPreservesDraftAfterRejectedTarget()
        {
            var page = Own(new PrefabDependencyHealthPage(false));
            Assert.That(page.TrySetTarget(_folderAsset, out string error), Is.True, error);
            Assert.That(Capture(page).folder, Is.EqualTo(_folder));
            Assert.That(page.TrySetTarget(_prefab, out error), Is.False); Assert.That(error, Is.Not.Empty);
            Assert.That(Capture(page).folder, Is.EqualTo(_folder)); AssertIdle();
        }

        [Test]
        public void MenusExposeSpriteExactOnlyForSpriteAndRejectMismatchedTargets()
        {
            Assert.That(AssetWorkbenchNavigation.GetSupportedModes(_sprite).Contains(AuditMode.SpriteExactReference), Is.True);
            Assert.That(AssetWorkbenchNavigation.GetSupportedModes(_texture).Contains(AuditMode.SpriteExactReference), Is.False);
            Assert.That(AssetWorkbenchNavigation.GetSupportedModes(_folderAsset).Contains(AuditMode.DirectDependency), Is.False);
            Assert.That(AssetWorkbenchNavigation.GetSupportedModes(_prefab).Contains(AuditMode.PrefabDependencyHealth), Is.False);
            var page = Own(new ReverseDependencyAuditPage(AuditMode.SpriteExactReference, false));
            Assert.That(page.TrySetTarget(_sprite, out _), Is.True);
            Assert.That(page.TrySetTarget(_texture, out string error), Is.False); Assert.That(error, Is.Not.Empty);
            Assert.That(Capture(page).targetLocalFileId, Is.EqualTo(AuditRequestIdentity.LocalId(_sprite)));
            Assert.That(AssetWorkbenchNavigation.ValidateTarget(_texture, AuditMode.PrefabNested, false, out _), Is.False);
            Assert.That(AssetWorkbenchNavigation.GetSupportedModes(null), Is.Empty);
        }

        [Test]
        public void RunningPageRejectsTargetChangeWithoutChangingItsPreparedRequest()
        {
            var page = Own(new DependencyAuditPage(AuditMode.DirectDependency, false));
            Assert.That(page.TrySetTarget(_texture, out _), Is.True);
            Assert.That(AssetWorkbenchNavigation.ValidateTarget(_prefab, page.Mode, true, out string error), Is.False);
            Assert.That(error, Is.Not.Empty);
            FieldInfo enumerator = typeof(AuditPageBase).GetField("m_scanEnumerator", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.That(enumerator, Is.Not.Null);
            using (IEnumerator<AuditResultItem> ownedEnumerator = Enumerable.Empty<AuditResultItem>().GetEnumerator())
            {
                enumerator.SetValue(page, ownedEnumerator);
                try
                {
                    Assert.That(page.IsRunning, Is.True);
                    Assert.That(page.TrySetTarget(_prefab, out error), Is.False); Assert.That(error, Is.Not.Empty);
                    Assert.That(Capture(page).targetAssetPath, Is.EqualTo(_texturePath));
                }
                finally { enumerator.SetValue(page, null); }
            }
            Assert.That(page.IsRunning, Is.False); AssertIdle();
        }

        [Test]
        public void ResultNavigationFollowsGuidMoveButMissingSubassetNeverFallsBack()
        {
            Assert.That(AssetWorkbenchIdentity.TryCreate(_sprite, out var identity, out string error), Is.True, error);
            var finding = new AuditResultItem { Guid = identity.guid, LocalFileId = identity.localFileId, AssetPath = _texturePath };
            Assert.That(AssetWorkbenchNavigation.ResolveResultAsset(finding), Is.EqualTo(_sprite));
            string moved = _folder + "/moved.asset";
            Assert.That(AssetDatabase.MoveAsset(_texturePath, moved), Is.Empty);
            Assert.That(AssetDatabase.GetAssetPath(AssetWorkbenchNavigation.ResolveResultAsset(finding)), Is.EqualTo(moved));
            AssetDatabase.RemoveObjectFromAsset(_sprite); Object.DestroyImmediate(_sprite);
            AssetDatabase.SaveAssetIfDirty(_texture);
            Assert.That(AssetDatabase.LoadMainAssetAtPath(moved), Is.Not.Null);
            Assert.That(AssetWorkbenchNavigation.ResolveResultAsset(finding), Is.Null);
            finding.LocalFileId = 0;
            Assert.That(AssetWorkbenchNavigation.ResolveResultAsset(finding), Is.EqualTo(_texture), "GUID-only findings may resolve the containing main asset.");
        }
    }
}
