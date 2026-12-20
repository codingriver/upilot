// SPDX-License-Identifier: MIT
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Codingriver.AssetProbe.Editor;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace CodingRiver.UPilot.Tests.AssetProbe
{
    public sealed class AssetWorkbenchPageTests
    {
        private string _folder, _saved;
        private Mesh _main, _child;
        private Object _selected;
        private AssetWorkbenchPage _page;
        private AssetWorkbenchStore _store;
        private bool _enabled, _failWrite;
        private int _writeAttempts, _repaints, _navigations;

        [SetUp]
        public void SetUp()
        {
            _selected = null;
            _saved = string.Empty;
            _enabled = true;
            _failWrite = false;
            _writeAttempts = _repaints = _navigations = 0;
            _folder = "Assets/__UPilotWorkbenchPageTests_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets", Path.GetFileName(_folder));
            string path = _folder + "/meshes.asset";
            _main = new Mesh { name = "Workbench Main" };
            AssetDatabase.CreateAsset(_main, path);
            _child = new Mesh { name = "Workbench Child" };
            AssetDatabase.AddObjectToAsset(_child, path);
            AssetDatabase.SaveAssetIfDirty(_main);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            _store = new AssetWorkbenchStore(() => _saved, value =>
            {
                _writeAttempts++;
                if (_failWrite) throw new IOException("fixture write failure");
                _saved = value;
            });
        }

        [TearDown]
        public void TearDown()
        {
            _page?.Dispose();
            _page = null;
            if (!string.IsNullOrEmpty(_folder) && AssetDatabase.IsValidFolder(_folder))
                Assert.That(AssetDatabase.DeleteAsset(_folder), Is.True, "Could not delete test-owned workbench assets.");
            Assert.That(AssetDatabase.IsValidFolder(_folder), Is.False, "Test-owned folder remains after cleanup.");
        }

        private AssetWorkbenchPage CreatePage() => _page = new AssetWorkbenchPage(
            (_, __) => _navigations++, () => _repaints++, _store, () => _enabled, () => _selected);

        private static AssetWorkbenchEntry Identity(Object target)
        {
            Assert.That(AssetWorkbenchIdentity.TryCreate(target, out var entry, out string error), Is.True, error);
            return entry;
        }

        private static void InvokeSelectionCallback(AssetWorkbenchPage page)
        {
            MethodInfo callback = typeof(AssetWorkbenchPage).GetMethod("OnSelectionChanged", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(callback, Is.Not.Null);
            callback.Invoke(page, null);
        }

        private static bool HasSubscription(Type type, object owner, string fieldName, AssetWorkbenchPage page)
        {
            FieldInfo field = type.GetField(fieldName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static);
            Assert.That(field, Is.Not.Null, "Expected the real subscription backing field: " + type.Name + "." + fieldName);
            return (field.GetValue(owner) as Delegate)?.GetInvocationList().Any(callback => ReferenceEquals(callback.Target, page)) == true;
        }

        [Test]
        public void DisabledPageShowTargetDoesNotWriteRecentOrNavigate()
        {
            _enabled = false;
            CreatePage().ShowTarget(_main);
            Assert.That(_store.Recent, Is.Empty);
            Assert.That(_writeAttempts, Is.Zero);
            Assert.That(_saved, Is.Empty);
            Assert.That(_navigations, Is.Zero);
        }

        [Test]
        public void ExistingPageStopsRecordingSelectionImmediatelyAfterDisable()
        {
            _selected = _main;
            CreatePage();
            InvokeSelectionCallback(_page);
            Assert.That(_store.Recent.Single().Id, Is.EqualTo(Identity(_main).Id));
            Assert.That(_writeAttempts, Is.EqualTo(1), "The enabled callback must exercise a real persistence write.");

            _enabled = false;
            _selected = _child;
            InvokeSelectionCallback(_page);
            _page.ShowTarget(_child);
            Assert.That(_store.Recent.Single().Id, Is.EqualTo(Identity(_main).Id));
            Assert.That(_writeAttempts, Is.EqualTo(1));
            Assert.That(_navigations, Is.Zero);
        }

        [Test]
        public void DisposeUnsubscribesAndLateCallbacksCannotRecordOrRepaint()
        {
            CreatePage().ShowTarget(_main);
            Assert.That(HasSubscription(typeof(AssetWorkbenchStore), _store, "Changed", _page), Is.True);
            Assert.That(HasSubscription(typeof(Selection), null, "selectionChanged", _page), Is.True);
            _page.Dispose();
            _page.Dispose();
            Assert.That(HasSubscription(typeof(AssetWorkbenchStore), _store, "Changed", _page), Is.False);
            Assert.That(HasSubscription(typeof(Selection), null, "selectionChanged", _page), Is.False);

            int writes = _writeAttempts, repaints = _repaints;
            _selected = _child;
            InvokeSelectionCallback(_page);
            _page.ShowTarget(_child);
            Assert.That(_writeAttempts, Is.EqualTo(writes));
            Assert.That(_store.Recent.Single().Id, Is.EqualTo(Identity(_main).Id));
            _store.AddFavorite(Identity(_child));
            Assert.That(_store.Favorites.Single().Id, Is.EqualTo(Identity(_child).Id));
            Assert.That(_repaints, Is.EqualTo(repaints), "Store changes after disposal cannot reach the released view.");
        }

        [Test]
        public void FailedFavoriteWriteIsNotHiddenByIncidentalRecentRecording()
        {
            CreatePage().ShowTarget(_main);
            _failWrite = true;
            string loggedStack = null;
            Application.LogCallback capture = (message, stack, type) =>
            {
                if (type == LogType.Exception && message == "IOException: fixture write failure") loggedStack = stack;
            };
            Application.logMessageReceived += capture;
            try
            {
                LogAssert.Expect(LogType.Exception, "IOException: fixture write failure");
                _store.AddFavorite(Identity(_child));
            }
            finally { Application.logMessageReceived -= capture; }
            Assert.That(loggedStack, Does.Contain("InvalidOperationException: [AssetProbe] 保存资源工作台偏好失败"));
            Assert.That(loggedStack, Does.Contain("AssetWorkbenchStore.Change"));
            string failure = _store.LastError;
            Assert.That(failure, Is.Not.Empty);
            Assert.That(_store.Favorites, Is.Empty);
            int failedAttempts = _writeAttempts;

            // A retry would now succeed: only the page's failure boundary prevents incidental writes.
            _failWrite = false;
            _page.ShowTarget(_child);
            _selected = _child;
            InvokeSelectionCallback(_page);
            Assert.That(_writeAttempts, Is.EqualTo(failedAttempts));
            Assert.That(_store.LastError, Is.EqualTo(failure));
            Assert.That(_store.Recent.Single().Id, Is.EqualTo(Identity(_main).Id));
            Assert.That(_store.Favorites, Is.Empty);

            _store.Reload();
            _page.ShowTarget(_child);
            Assert.That(_store.LastError, Is.Empty);
            Assert.That(_store.Recent[0].Id, Is.EqualTo(Identity(_child).Id));
            Assert.That(_writeAttempts, Is.EqualTo(failedAttempts + 1));
        }
    }

    public sealed class AssetWorkbenchIdentityTests
    {
        private string _folder, _path;
        private Mesh _main, _child;

        [SetUp]
        public void SetUp()
        {
            _folder = "Assets/__UPilotWorkbenchTests_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets", Path.GetFileName(_folder));
            _path = _folder + "/meshes.asset";
            _main = new Mesh { name = "Main" }; AssetDatabase.CreateAsset(_main, _path);
            _child = new Mesh { name = "Child" }; AssetDatabase.AddObjectToAsset(_child, _path);
            AssetDatabase.SaveAssetIfDirty(_main); AssetDatabase.ImportAsset(_path, ImportAssetOptions.ForceSynchronousImport);
        }

        [TearDown]
        public void TearDown()
        {
            if (!string.IsNullOrEmpty(_folder) && AssetDatabase.IsValidFolder(_folder))
                Assert.That(AssetDatabase.DeleteAsset(_folder), Is.True, "Could not delete test-owned workbench assets.");
            Assert.That(AssetDatabase.IsValidFolder(_folder), Is.False, "Test-owned folder remains after cleanup.");
        }

        private static AssetWorkbenchEntry Identity(Object value)
        {
            Assert.That(AssetWorkbenchIdentity.TryCreate(value, out var entry, out string error), Is.True, error);
            return entry;
        }

        [Test]
        public void SubassetsHaveDistinctStableIdentityAndResolveExactly()
        {
            var main = Identity(_main); var child = Identity(_child);
            Assert.That(child.guid, Is.EqualTo(main.guid)); Assert.That(child.Id, Is.Not.EqualTo(main.Id));
            Assert.That(AssetWorkbenchIdentity.Resolve(child), Is.EqualTo(_child));
            Assert.That(AssetWorkbenchIdentity.TryResolveInput(child.Id, out Object resolved, out string error), Is.True, error);
            Assert.That(resolved, Is.EqualTo(_child));
        }

        [Test]
        public void GuidIdentitySurvivesMoveAndDeletedEntryDoesNotResolve()
        {
            var child = Identity(_child); string moved = _folder + "/renamed.asset";
            Assert.That(AssetDatabase.MoveAsset(_path, moved), Is.Empty);
            Assert.That(AssetDatabase.GetAssetPath(AssetWorkbenchIdentity.Resolve(child)), Is.EqualTo(moved));
            Assert.That(child.path, Is.EqualTo(_path), "Display cache must not determine identity.");
            Assert.That(AssetDatabase.DeleteAsset(moved), Is.True);
            Assert.That(AssetWorkbenchIdentity.Resolve(child), Is.Null);
        }

        [Test]
        public void MissingSubassetNeverFallsBackToMainAsset()
        {
            var child = Identity(_child);
            AssetDatabase.RemoveObjectFromAsset(_child); Object.DestroyImmediate(_child);
            AssetDatabase.SaveAssetIfDirty(_main); AssetDatabase.ImportAsset(_path, ImportAssetOptions.ForceSynchronousImport);
            Assert.That(AssetDatabase.LoadMainAssetAtPath(_path), Is.Not.Null);
            Assert.That(AssetWorkbenchIdentity.Resolve(child), Is.Null);
            Assert.That(AssetWorkbenchIdentity.TryResolveInput(child.Id, out Object resolved, out _), Is.False);
            Assert.That(resolved, Is.Null);
        }

        [Test]
        public void PathGuidAndFolderInputsResolveWithoutProjectScan()
        {
            var main = Identity(_main);
            Assert.That(AssetWorkbenchIdentity.TryResolveInput(_path, out Object byPath, out _), Is.True);
            Assert.That(AssetWorkbenchIdentity.TryResolveInput(main.guid, out Object byGuid, out _), Is.True);
            Assert.That(byPath, Is.EqualTo(_main)); Assert.That(byGuid, Is.EqualTo(_main));
            Assert.That(AssetWorkbenchIdentity.TryResolveInput(_folder, out Object folder, out _), Is.True);
            Assert.That(AssetWorkbenchIdentity.Resolve(Identity(folder)), Is.EqualTo(folder));
        }

        [TestCase("Assets/../outside.asset")]
        [TestCase("C:/outside.asset")]
        [TestCase("00000000000000000000000000000000")]
        [TestCase("12345678901234567890123456789012:not-a-number")]
        public void InvalidInputDoesNotResolve(string input)
        {
            Assert.That(AssetWorkbenchIdentity.TryResolveInput(input, out Object target, out string error), Is.False);
            Assert.That(target, Is.Null); Assert.That(error, Is.Not.Empty);
        }

        [Test]
        public void UnsavedObjectsCannotBecomeBookmarks()
        {
            var transient = new Mesh();
            try { Assert.That(AssetWorkbenchIdentity.TryCreate(transient, out _, out string error), Is.False); Assert.That(error, Is.Not.Empty); }
            finally { Object.DestroyImmediate(transient); }
        }
    }
}
