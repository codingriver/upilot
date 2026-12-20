// SPDX-License-Identifier: MIT
using System;
using System.IO;
using NUnit.Framework;

namespace CodingRiver.UPilot.Tests
{
    public sealed class UPilotTestRunStoreTests
    {
        private string _directory;

        [SetUp]
        public void SetUp()
        {
            _directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),
                "UPilot 测试快照 " + Guid.NewGuid().ToString("N"))).FullName;
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
        }

        [Test]
        public void AdmissionHandoverAndSnapshotUpdatePreserveOpenReaders()
        {
            var admission = "admission-" + Guid.NewGuid().ToString("N");
            var run = new TestRunResultPayload {
                runGuid = admission, runAdmissionId = admission, serviceLifecycleId = Guid.NewGuid().ToString("N")
            };
            UPilotTestRunStore.Admit(_directory, run);
            var last = Path.Combine(_directory, UPilotOutputPaths.Files.LastRun);
            var active = Path.Combine(_directory, UPilotOutputPaths.Files.ActiveRun);
            using var lastReader = OpenShared(last);
            using var activeReader = OpenShared(active);
            run.runGuid = Guid.NewGuid().ToString();
            run.status = "running";
            UPilotTestRunStore.Save(_directory, run, true, false);
            Assert.That(lastReader.ReadToEnd(), Is.EqualTo(admission));
            Assert.That(activeReader.ReadToEnd(), Is.EqualTo(admission));
            Assert.That(File.ReadAllText(last), Is.EqualTo(run.runGuid));
            Assert.That(File.ReadAllText(active), Is.EqualTo(run.runGuid));
            var path = Path.Combine(_directory, run.runGuid + ".json");
            var before = File.ReadAllText(path);
            using var reader = OpenShared(path);
            long previous = run.snapshotSequence;
            UPilotTestRunStore.Save(_directory, run, true, false);
            Assert.That(reader.ReadToEnd(), Is.EqualTo(before));
            Assert.That(UPilotTestRunStore.Read(path).snapshotSequence, Is.EqualTo(previous + 1));
            Assert.That(Directory.GetFiles(_directory, "*.tmp"), Is.Empty);
        }

        private static StreamReader OpenShared(string path) => new StreamReader(
            new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));

#if UNITY_EDITOR_WIN
        [Test]
        public void LockedRunPointerRejectsReplacementAndKeepsThePreviousOwner()
        {
            var path = Path.Combine(_directory, UPilotOutputPaths.Files.LastRun);
            UPilotTestRunStore.AtomicWrite(path, "previous");
            using (var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                Assert.Throws<IOException>(() => UPilotTestRunStore.AtomicWrite(path, "next"));
            Assert.That(File.ReadAllText(path), Is.EqualTo("previous"));
            Assert.That(Directory.GetFiles(_directory, "*.tmp"), Is.Empty);
        }
#endif
    }
}
