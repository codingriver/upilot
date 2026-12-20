// SPDX-License-Identifier: MIT
using System;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests
{
    public sealed class UStatusServiceTests
    {
        private string _project;
        private long _now;
        private UStatusService _owner;

        [SetUp]
        public void SetUp()
        {
            _project = Path.Combine(Path.GetTempPath(), "UPilotUStatusTests", Guid.NewGuid().ToString("N"));
            _now = 100000;
            _owner = NewOwner();
            Sample();
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_project)) Directory.Delete(_project, true);
        }

        private UStatusService NewOwner(int pid = 123, long started = 456) =>
            new UStatusService(_project, pid, started, () => ++_now);
        private void Sample(bool playing = false, bool paused = false, bool updating = false) =>
            _owner.ObserveFacts(playing, paused, playing, false, updating);
        private void Compile(bool error = false, bool assembly = true)
        {
            var context = new object();
            _owner.CompilationStarted(context);
            if (assembly) _owner.AssemblyFinished("Assembly-CSharp.dll", error
                ? new[] { new CompilerMessage { type = CompilerMessageType.Error, message = "fixture" } }
                : Array.Empty<CompilerMessage>());
            _owner.CompilationFinished(context);
        }

        [Test]
        public void NativeFlagWithoutObservedCycleStillReportsCompilation()
        {
            _owner.ObserveFacts(false, false, false, true, false);
            Assert.That(_owner.Read().status, Is.EqualTo(UStatus.EditModeCompiling));
            Assert.That(_owner.Read().compilerRunning, Is.False);
        }

        [Test]
        public void CompileFinishMustMatchOriginalContext()
        {
            var context = new object();
            _owner.CompilationStarted(context);
            _owner.CompilationFinished(new object());
            Assert.That(_owner.Read().status, Is.EqualTo(UStatus.EditModeCompiling));
            _owner.CompilationFinished(context);
            Sample();
            Assert.That(_owner.Read().status, Is.EqualTo(UStatus.EditModeIdle));
        }

        [Test]
        public void NativeFinishSampleDoesNotDiscardMatchingCallbacks()
        {
            var context = new object();
            _owner.CompilationStarted(context);
            _owner.ObserveFacts(false, false, false, false, false,
                native: new UStatusNativeCompiler.Facts(false, false, false));
            _owner.AssemblyFinished("Assembly-CSharp.dll", new[] {
                new CompilerMessage { type = CompilerMessageType.Error, message = "fixture" } });
            _owner.CompilationFinished(new object());
            Assert.That(_owner.Read().scriptCompilationFailed, Is.False);
            _owner.CompilationFinished(context);
            Assert.That(_owner.Read().status, Is.EqualTo(UStatus.EditModeCompileFailed));
            long sequence = _owner.Read().sequence;
            _owner.CompilationFinished(context);
            Assert.That(_owner.Read().sequence, Is.EqualTo(sequence));
        }

        [Test]
        public void CompileReloadIsCorrelatedAndConsumedAcrossDomain()
        {
            Compile();
            string cycle = _owner.Read().compileCycleId;
            _owner.BeforeReload();
            var before = _owner.Read();
            Assert.That(before.status, Is.EqualTo(UStatus.CompileDomainReloading));
            Assert.That(before.reloadCompileCycleId, Is.EqualTo(cycle));
            _owner = NewOwner();
            Assert.That(_owner.Read().observedAt, Is.Zero);
            _owner.AfterReload(); Sample();
            var after = _owner.Read();
            Assert.That(after.status, Is.EqualTo(UStatus.EditModeIdle));
            Assert.That(after.reloadId, Is.EqualTo(before.reloadId));
            Assert.That(after.reloadCompletedAt, Is.GreaterThan(before.reloadStartedAt));
            Assert.That(after.domainGeneration, Is.EqualTo(before.domainGeneration + 1));
            _owner.PlayModeChanged(PlayModeStateChange.ExitingEditMode);
            _owner.BeforeReload();
            Assert.That(_owner.Read().status, Is.EqualTo(UStatus.PlayModeDomainReloading));
            Assert.That(_owner.Read().reloadCompileCycleId, Is.Empty);
        }

        [Test]
        public void CompletedUnityReloadCannotClaimLaterPlayModeReload()
        {
            Compile();
            _owner.BeforeReload(); _owner.AfterReload(); Sample();
            _owner.PlayModeChanged(PlayModeStateChange.ExitingEditMode);
            _owner.BeforeReload();
            Assert.That(_owner.Read().status, Is.EqualTo(UStatus.PlayModeDomainReloading));
        }

        [Test]
        public void CompetingCompileAndModeEvidenceRemainsAmbiguous()
        {
            Compile();
            _owner.PlayModeChanged(PlayModeStateChange.ExitingEditMode);
            _owner.BeforeReload();
            Assert.That(_owner.Read().status, Is.EqualTo(UStatus.DomainReloading));
            Assert.That(_owner.Read().reloadCause, Is.EqualTo("ambiguous"));
            Assert.That(_owner.Read().reloadCompileCycleId, Is.Not.Empty);
        }

        [TestCase(true, true)]
        [TestCase(false, false)]
        public void FailedOrNoChangeCompileDoesNotInventPendingReload(bool error, bool assembly)
        {
            Compile(error, assembly);
            Assert.That(_owner.Read().compileReloadPending, Is.False);
            _owner.BeforeReload();
            Assert.That(_owner.Read().status, Is.EqualTo(UStatus.DomainReloading));
        }

        [Test]
        public void PlayModeWithoutDomainReloadDoesNotCreateReload()
        {
            _owner.PlayModeChanged(PlayModeStateChange.ExitingEditMode);
            _owner.PlayModeChanged(PlayModeStateChange.EnteredPlayMode); Sample(true);
            Assert.That(_owner.Read().status, Is.EqualTo(UStatus.PlayModeIdle));
            Assert.That(_owner.Read().reloadId, Is.Empty);
            Sample(true, true);
            Assert.That(_owner.Read().status, Is.EqualTo(UStatus.PlayModePausedIdle));
        }

        [Test]
        public void OldProcessRecordNeverRestoresActiveState()
        {
            Compile(); _owner.BeforeReload();
            var changed = NewOwner(started: 789).Read();
            Assert.That(changed.status, Is.EqualTo(UStatus.Unknown));
            Assert.That(changed.reloadPending, Is.False);
            Assert.That(changed.compileCycleId, Is.Empty);
        }

        [Test]
        public void SnapshotIsDetachedAndFileContainsOnlyUnityState()
        {
            var copy = _owner.Read(); copy.status = UStatus.EditModeCompiling;
            Assert.That(_owner.Read().status, Is.EqualTo(UStatus.EditModeIdle));
            string path = Path.Combine(_project, ".upilot/temp/EditorExecutionState.json");
            string json = File.ReadAllText(path);
            Assert.That(json, Does.Contain("unity-status"));
            Assert.That(json, Does.Not.Contain("connected"));
            Assert.That(json, Does.Not.Contain("serverReady"));
            Assert.That(File.Exists(path + ".tmp"), Is.False);
        }

        [Test]
        public void ReadersObserveCompleteRevisionsAcrossOverwrite()
        {
            string path = UPilotOutputPaths.Resolve(UPilotOutputPaths.EditorState, _project);
            string previous = File.ReadAllText(path);
            using var opened = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(opened);
            File.WriteAllText(path + ".tmp", "incomplete staging from a prior attempt");
            _now += 2000;
            Sample();
            Assert.That(reader.ReadToEnd(), Is.EqualTo(previous));
            Assert.That(JsonUtility.FromJson<UStatusSnapshot>(File.ReadAllText(path)).sequence, Is.EqualTo(_owner.Read().sequence));
            Assert.That(File.Exists(path + ".tmp"), Is.False);
        }

#if UNITY_EDITOR_WIN
        [TestCase(false)]
        [TestCase(true)]
        public void LockedDestinationPreservesSnapshotAndBoundsPeriodicRetry(bool stateBoundary)
        {
            string path = UPilotOutputPaths.Resolve(UPilotOutputPaths.EditorState, _project);
            byte[] previous = File.ReadAllBytes(path);
            using (var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                LogAssert.Expect(LogType.Error, new Regex("保存 Unity 状态失败; path=" + Regex.Escape(path)));
                _now += 2000;
                Sample();
                Assert.That(File.Exists(path + ".tmp"), Is.True);
            }
            Sample();
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(previous));
            if (!stateBoundary) _now += 2000;
            Sample(updating: stateBoundary);
            Assert.That(File.Exists(path + ".tmp"), Is.False);
            Assert.That(JsonUtility.FromJson<UStatusSnapshot>(File.ReadAllText(path)).sequence, Is.EqualTo(_owner.Read().sequence));
        }
#endif

        [TestCase(true)]
        [TestCase(false)]
        public void UpgradeRestoresOnlyMatchingLegacyIdentityAndRetiresLookup(bool matchingProcess)
        {
            string project = Path.Combine(_project, "upgrade");
            string old = Path.Combine(project, "Library/UPilot/EditorExecutionState.json");
            string current = UPilotOutputPaths.Resolve(UPilotOutputPaths.EditorState, project);
            Directory.CreateDirectory(Path.GetDirectoryName(old));
            var legacy = _owner.Read();
            legacy.projectPath = Path.GetFullPath(project); legacy.processCreatedAt = matchingProcess ? 456 : 789;
            legacy.reloadPending = true; legacy.reloadId = "pending-upgrade";
            File.WriteAllText(old, JsonUtility.ToJson(legacy));
            UStatusService RestoreOwner() => new UStatusService(project, 123, 456, () => ++_now);
            var upgraded = RestoreOwner();
            Assert.That(upgraded.Read().reloadPending, Is.EqualTo(matchingProcess));
            Assert.That(upgraded.Read().factsObserved, Is.False);
            Assert.That(upgraded.Read().observedAt, Is.Zero);
            upgraded.AfterReload();
            Assert.That(File.Exists(current), Is.True);
            Assert.That(RestoreOwner().Read().reloadPending, Is.False);
            File.Delete(current);
            Assert.That(RestoreOwner().Read().reloadId, Is.Empty);
        }

        [Test]
        public void CorruptNewSnapshotDoesNotRestoreLegacyOrStaging()
        {
            string project = Path.Combine(_project, "corrupt");
            string current = UPilotOutputPaths.Resolve(UPilotOutputPaths.EditorState, project);
            string old = Path.Combine(project, "Library/UPilot/EditorExecutionState.json");
            var prior = _owner.Read(); prior.projectPath = Path.GetFullPath(project); prior.reloadId = "obsolete";
            Directory.CreateDirectory(Path.GetDirectoryName(old)); File.WriteAllText(old, JsonUtility.ToJson(prior));
            Directory.CreateDirectory(Path.GetDirectoryName(current));
            File.WriteAllText(current + ".tmp", JsonUtility.ToJson(prior)); File.WriteAllText(current, "{");
            LogAssert.Expect(LogType.Error, new Regex("读取 Unity 状态失败; path=" + Regex.Escape(current)));
            var restored = new UStatusService(project, 123, 456, () => ++_now);
            Assert.That(restored.Read().reloadId, Is.Empty);
            Assert.That(restored.Read().factsObserved, Is.False);
        }

        [TestCase("automation.flow.state", true)]
        [TestCase("automation.flow.artifacts", true)]
        [TestCase("automation.flow.cancel", true)]
        [TestCase("automation.flow.admission", true)]
        [TestCase("compile.errors.get", true)]
        [TestCase("automation.flow.start", false)]
        [TestCase("automation.steps.start", false)]
        [TestCase("automation.flow.resume", false)]
        [TestCase("reflection.call", false)]
        [TestCase("service.restart", false)]
        public void CompileExemptionsUseExactCommands(string command, bool expected)
        {
            var method = typeof(UPilotBridge).GetMethod("IsCompileObservation", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.That(method.Invoke(null, new object[] { command }), Is.EqualTo(expected));
        }
    }
}
