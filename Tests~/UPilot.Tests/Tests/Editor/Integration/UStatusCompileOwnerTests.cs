// SPDX-License-Identifier: MIT
using System;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEditor.Compilation;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests
{
    public sealed class UStatusCompileOwnerTests
    {
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        private string _project, _path;
        private UStatusService _owner;
        private UPilotCompileService _compiler;
        private object _context;
        private long _now;
        private bool _nativeError;

        [SetUp]
        public void SetUp()
        {
            _project = Path.Combine(Path.GetTempPath(), nameof(UStatusCompileOwnerTests), Guid.NewGuid().ToString("N"));
            _path = Path.Combine(_project, "compile.json");
            _now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); _nativeError = false;
            _owner = Owner(); Sample(); _compiler = Compiler();
        }
        [TearDown]
        public void TearDown() { if (Directory.Exists(_project)) Directory.Delete(_project, true); }
        private UStatusService Owner() => new(_project, 123, 456, () => ++_now);
        private UPilotCompileService Compiler(Func<string, string> readback = null) =>
            new(_path, _project, 123, 456, "compiler-producer", readback, _owner);
        private void Sample(bool playing = false, bool paused = false, bool updating = false) =>
            _owner.ObserveFacts(playing, paused, playing, false, updating, scriptCompilationFailed: _nativeError);
        private void Signal(string name, params object[] args) => typeof(UPilotCompileService).GetMethod(name, Private).Invoke(_compiler, args);
        private void Start()
        { _context = new object(); _owner.CompilationStarted(_context); Signal("OnCompilationStarted", _context); }
        private void Finish(bool assembly = false, bool errors = false)
        {
            _nativeError = errors;
            if (assembly)
            {
                var messages = errors ? new[] { new CompilerMessage { type = CompilerMessageType.Error,
                    message = "fixture", file = "Assets/Synthetic.cs", line = 1, column = 1 } } : Array.Empty<CompilerMessage>();
                _owner.AssemblyFinished("Synthetic.dll", messages);
                Signal("OnAssemblyCompilationFinished", "Synthetic.dll", messages);
            }
            _owner.CompilationFinished(_context); Signal("OnCompilationFinished", _context);
        }

        [TestCase(false, false, UStatus.EditModeIdle)]
        [TestCase(false, true, UStatus.EditModePausedIdle)]
        [TestCase(true, false, UStatus.PlayModeIdle)]
        [TestCase(true, true, UStatus.PlayModePausedIdle)]
        public void NativeStartupIdleDoesNotCreateCompileSuccess(bool play, bool pause, UStatus idle)
        {
            Sample(play, pause);
            Assert.That(_owner.Read().status, Is.EqualTo(idle));
            Assert.That(_compiler.Phase, Is.EqualTo("unknown"));
            Assert.That(_compiler.CompileOperationId, Is.Empty);
            Assert.That(_compiler.ErrorsVerified, Is.False);
            Assert.That(File.Exists(_path), Is.False);
        }

        [TestCase(false, false, "edit")]
        [TestCase(false, true, "pause")]
        [TestCase(true, false, "play")]
        [TestCase(true, true, "pause")]
        public void CompileAdmissionPreservesPausedEditorFacts(bool playing, bool paused, string expected)
        {
            Sample(playing, paused); var snapshot = _owner.Read();
            Assert.That(UPilotPlayModeCompilePolicy.ReadCompileMode(snapshot), Is.EqualTo(expected));
            Assert.That(snapshot.playModeState, Is.EqualTo(playing ? (paused ? "pause" : "play") : "edit"));
            if (expected == "edit") UPilotPlayModeCompilePolicy.RequireEditMode("fixture", expected);
            else Assert.Throws<UPilotCompilePolicyException>(() => UPilotPlayModeCompilePolicy.RequireEditMode("fixture", expected));
            Assert.That(_owner.Read().sequence, Is.EqualTo(snapshot.sequence));
        }

        [TestCase(false, false, UStatus.EditModeCompiling, UStatus.EditModeCompileReloadPending)]
        [TestCase(false, true, UStatus.EditModePausedCompiling, UStatus.EditModePausedCompileReloadPending)]
        [TestCase(true, false, UStatus.PlayModeCompiling, UStatus.PlayModeCompileReloadPending)]
        [TestCase(true, true, UStatus.PlayModePausedCompiling, UStatus.PlayModePausedCompileReloadPending)]
        public void ChangedAssemblyCallbacksPreserveModeAndWaitForUnityReload(bool play, bool pause, UStatus compiling, UStatus pending)
        {
            Sample(play, pause); Start(); Assert.That(_owner.Read().status, Is.EqualTo(compiling));
            Signal("OnCompilationFinished", new object());
            Assert.That(_compiler.Phase, Is.EqualTo("compiling"));
            Finish(assembly: true); Sample(play, pause);
            Assert.That(_owner.Read().status, Is.EqualTo(pending));
            Assert.That(_compiler.CompleteVerification(), Is.False);
            Assert.That(_owner.Read().status, Is.EqualTo(pending));
        }

        [Test]
        public void NoChangeCompilerFinishReturnsIdleWhileTaskStillNeedsVerification()
        {
            Start(); Finish(); Sample(); var before = _owner.Read();
            Assert.That(before.status, Is.EqualTo(UStatus.EditModeIdle));
            Assert.That(before.compileReloadPending, Is.False);
            Assert.That(_compiler.Phase, Is.EqualTo("compiler_finished"));
            Assert.That(_compiler.Terminal, Is.False);
            Assert.That(_compiler.CompleteVerification(), Is.True);
            Assert.That(_owner.Read().sequence, Is.EqualTo(before.sequence), "Task verification never advances Unity state.");
        }

        [Test]
        public void DomainReloadAndTaskVerificationCompleteIndependently()
        {
            Start(); Finish(assembly: true); var op = _compiler.CompileOperationId;
            _owner.BeforeReload(); _compiler.MarkDomainReload(); var before = _owner.Read();
            Assert.That(before.status, Is.EqualTo(UStatus.CompileDomainReloading));
            _owner = Owner(); Assert.That(_owner.Read().observedAt, Is.Zero);
            _owner.AfterReload(); Assert.That(_owner.Read().status, Is.EqualTo(UStatus.Unknown));
            Sample(); Assert.That(_owner.Read().status, Is.EqualTo(UStatus.EditModeIdle));
            var sequence = _owner.Read().sequence;
            _compiler = Compiler(); Assert.That(_compiler.Phase, Is.EqualTo("verifying"));
            Assert.That(_compiler.CompileOperationId, Is.EqualTo(op));
            Assert.That(_compiler.CompleteVerification(), Is.True);
            Assert.That(_owner.Read().sequence, Is.EqualTo(sequence));
            Assert.That(_owner.Read().reloadId, Is.EqualTo(before.reloadId));
        }

        [TestCase(false, false, UStatus.EditModeCompileFailed, UStatus.EditModeUpdatingAssets)]
        [TestCase(false, true, UStatus.EditModePausedCompileFailed, UStatus.EditModePausedUpdatingAssets)]
        [TestCase(true, false, UStatus.PlayModeCompileFailed, UStatus.PlayModeUpdatingAssets)]
        [TestCase(true, true, UStatus.PlayModePausedCompileFailed, UStatus.PlayModePausedUpdatingAssets)]
        public void NativeErrorsExistWithoutTaskErrorCollection(bool play, bool pause, UStatus failed, UStatus updating)
        {
            _nativeError = true; Sample(play, pause); Assert.That(_owner.Read().status, Is.EqualTo(failed));
            Assert.That(_compiler.LastErrorCount, Is.Zero); Assert.That(_compiler.Phase, Is.EqualTo("unknown"));
            Sample(play, pause, true); Assert.That(_owner.Read().status, Is.EqualTo(updating));
            Sample(play, pause); Assert.That(_owner.Read().status, Is.EqualTo(failed));
            _nativeError = false; Sample(play, pause); Assert.That(UStatusService.IsIdle(_owner.Read().status), Is.True);
        }

        [TestCase(false, UStatus.PlayModeCompileDeferred)]
        [TestCase(true, UStatus.PlayModePausedCompileDeferred)]
        public void DeferralRequiresNativePendingRequestAndNoRunningCompiler(bool paused, UStatus deferred)
        {
            _owner.ObserveFacts(true, paused, true, false, false, 1);
            Assert.That(UStatusService.IsIdle(_owner.Read().status), Is.True, "A preference alone is not a pending request.");
            _owner.ObserveFacts(true, paused, true, true, false, 1);
            Assert.That(UStatusService.IsCompiling(_owner.Read().status), Is.True, "Unavailable details do not invent deferral.");
            _owner.ObserveFacts(true, paused, true, true, false, 1, native: new UStatusNativeCompiler.Facts(true, false, false));
            Assert.That(_owner.Read().status, Is.EqualTo(deferred));
            _owner.ObserveFacts(true, paused, true, true, false, 1, native: new UStatusNativeCompiler.Facts(false, true, false));
            Assert.That(UStatusService.IsCompiling(_owner.Read().status), Is.True);
        }

        [Test]
        public void NativeReloadFactsRecoverMissedCallbacksAndDoNotWaitForTask()
        {
            _owner.ObserveFacts(false, false, false, false, false, native: new UStatusNativeCompiler.Facts(false, false, true));
            Assert.That(_owner.Read().status, Is.EqualTo(UStatus.EditModeCompileReloadPending));
            _owner.ObserveFacts(false, false, false, false, false, native: new UStatusNativeCompiler.Facts(false, false, false));
            Assert.That(_owner.Read().status, Is.EqualTo(UStatus.EditModeIdle));
            Assert.That(_compiler.CompileOperationId, Is.Empty);
        }

        [Test]
        public void TargetUnityExposesReadOnlyCompilerFacts()
        { Assert.That(UStatusNativeCompiler.Read().Available, Is.True, "Validate the actual Unity interface, not just injected fixtures."); }

        [Test]
        public void FailedTaskReadbackDoesNotPolluteUnityState()
        {
            bool fail = false; _compiler = Compiler(path => fail ? "mismatched" : File.ReadAllText(path));
            Start(); Finish(); Sample(); var before = _owner.Read(); fail = true;
            LogAssert.Expect(LogType.Error, new Regex("Persist/readback compile evidence failed"));
            Assert.That(_compiler.CompleteVerification(), Is.False);
            Assert.That(_compiler.ErrorsVerified, Is.False);
            Assert.That(_owner.Read().status, Is.EqualTo(UStatus.EditModeIdle));
            Assert.That(_owner.Read().sequence, Is.EqualTo(before.sequence));
        }

        [Test]
        public void CompletedHistoricalTaskCannotOverrideCurrentNativeCompiler()
        {
            Start(); Finish(); Assert.That(_compiler.CompleteVerification(), Is.True);
            _owner.ObserveFacts(false, false, false, true, false);
            var before = _owner.Read(); Signal("NotifyLocalState", "terminal");
            Assert.That(_owner.Read().status, Is.EqualTo(UStatus.EditModeCompiling));
            Assert.That(_owner.Read().sequence, Is.EqualTo(before.sequence));
        }

        [Test]
        public void OtherTaskProducerCannotChangeUnityState()
        {
            var before = _owner.Read();
            var other = new UPilotCompileService(Path.Combine(_project, "other.json"), _project, 123, 456, "other-producer", statusOwner: _owner);
            Assert.That(other.Phase, Is.EqualTo("unknown"));
            Assert.That(_owner.Read().sequence, Is.EqualTo(before.sequence));
        }

        [Test]
        public void LegacyWireSnapshotDoesNotChangeAuthorityOrCreateReceipt()
        {
            var current = _owner.Read(); var legacy = UStatusService.LegacySnapshot(current);
            Assert.That(legacy.version, Is.EqualTo(1)); Assert.That(legacy.status, Is.EqualTo(UStatus.EditMode));
            Assert.That(current.version, Is.EqualTo(3)); Assert.That(current.status, Is.EqualTo(UStatus.EditModeIdle));
            Assert.That(JsonUtility.ToJson(current), Does.Not.Contain("compileEvidence"));
            Assert.That(JsonUtility.ToJson(current), Does.Not.Contain("operationId"));
            Assert.That(_owner.Read().sequence, Is.EqualTo(current.sequence));
        }

        [Test]
        public void BuildingFactClearsBackToCurrentIdle()
        {
            _owner.ObserveFacts(false, false, false, false, false, buildingPlayer: true);
            Assert.That(_owner.Read().status, Is.EqualTo(UStatus.BuildingPlayer));
            Sample(); Assert.That(_owner.Read().status, Is.EqualTo(UStatus.EditModeIdle));
        }
    }
}
