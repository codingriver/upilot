// SPDX-License-Identifier: MIT
using System;
using System.IO;
using NUnit.Framework;

namespace CodingRiver.UPilot.Tests
{
    public sealed class UStatusViewTests
    {
        private string _directory;
        private UStatusService _owner;
        private long _now;
        [SetUp]
        public void SetUp()
        {
            _directory = Path.Combine(Path.GetTempPath(), nameof(UStatusViewTests), Guid.NewGuid().ToString("N"));
            _now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _owner = new UStatusService(_directory, 123, 456, () => ++_now);
            _owner.ObserveFacts(false, false, false, false, false);
        }
        [TearDown]
        public void TearDown() { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); }
        private UStatusView View() => new(_owner.Read(), _now);

        [TestCase(false, false, UStatus.EditModeIdle)]
        [TestCase(false, true, UStatus.EditModePausedIdle)]
        [TestCase(true, false, UStatus.PlayModeIdle)]
        [TestCase(true, true, UStatus.PlayModePausedIdle)]
        public void StartupDisplaysActualModeWithoutTaskCertification(bool play, bool pause, UStatus status)
        {
            _owner.ObserveFacts(play, pause, play, false, false); var view = View();
            Assert.That(view.UnityStatus, Is.EqualTo(status));
            Assert.That(view.Summary, Does.Contain("空闲")); Assert.That(view.Summary, Does.Not.Contain("验证"));
        }
        [Test]
        public void ViewRetainsFrozenSnapshotAndCurrentErrorsAreVisible()
        {
            var before = View(); _owner.ObserveFacts(false, false, false, false, false, scriptCompilationFailed: true);
            var after = View(); Assert.That(before.HasCompileFailure, Is.False);
            Assert.That(after.HasCompileFailure, Is.True); Assert.That(after.Summary, Does.Contain("编译错误"));
            Assert.That(before.UnityStatus, Is.EqualTo(UStatus.EditModeIdle));
        }
        [Test]
        public void StaleOrMissingObservationIsUnknown()
        {
            foreach (var value in new[] { _owner.Read(), null })
            {
                var view = new UStatusView(value, _now + UPilotCacheConfig.DefaultContextStaleMs + 1);
                Assert.That(view.UnityStatus, Is.EqualTo(UStatus.Unknown));
                Assert.That(view.UnityObservationFresh, Is.False);
            }
        }
        [Test]
        public void ReadingAndMutatingCopiesCannotWriteOwnerOrFiles()
        {
            var before = _owner.Read(); var path = UPilotOutputPaths.Resolve(UPilotOutputPaths.EditorState, _directory);
            var bytes = File.ReadAllBytes(path); var modified = File.GetLastWriteTimeUtc(path);
            for (int i = 0; i < 3; i++)
            {
                _owner.Read().scriptCompilationFailed = true;
                Assert.That(View().UnitySequence, Is.EqualTo(before.sequence));
            }
            Assert.That(_owner.Read().status, Is.EqualTo(UStatus.EditModeIdle));
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(bytes)); Assert.That(File.GetLastWriteTimeUtc(path), Is.EqualTo(modified));
        }
        [Test]
        public void NoCompileTaskHasNeutralPresentation()
        {
            var compiler = new UPilotCompileService(Path.Combine(_directory, "compile.json"), _directory, 123, 456, "task-producer", statusOwner: _owner);
            var task = new UPilotCompileTaskView(compiler.ReadCommittedObservation());
            Assert.That(task.HasOperation, Is.False); Assert.That(task.HasFailure, Is.False);
            Assert.That(task.Summary, Is.EqualTo("无"));
            Assert.That(task.EvidenceNotice, Is.Empty);
            Assert.That(View().UnityStatus, Is.EqualTo(UStatus.EditModeIdle));
        }

        [Test]
        public void NativeCompileFailureRemainsVisibleWithoutATask()
        {
            var compiler = new UPilotCompileService(Path.Combine(_directory, "compile.json"), _directory, 123, 456, "task-producer", statusOwner: _owner);
            _owner.ObserveFacts(false, false, false, false, false, scriptCompilationFailed: true);
            var task = new UPilotCompileTaskView(compiler.ReadCommittedObservation());
            Assert.That(task.Summary, Is.EqualTo("无"));
            Assert.That(task.EvidenceNotice, Is.Empty);
            Assert.That(View().HasCompileFailure, Is.True);
            Assert.That(View().Summary, Does.Contain("编译错误"));
            Assert.That(compiler.ErrorsVerified, Is.False);
        }
    }
}
