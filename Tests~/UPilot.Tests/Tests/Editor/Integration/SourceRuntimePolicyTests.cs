// SPDX-License-Identifier: MIT
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Lifecycle;
using NUnit.Framework;
using UnityEditor.PackageManager;

namespace CodingRiver.UPilot.Tests
{
    public sealed class SourceRuntimePolicyTests
    {
        private static string Root => Path.Combine(Path.GetTempPath(), "upilot-source-runtime-fixture");
        private static string Python => Path.GetFullPath(Path.Combine(Root, "upilotserver~", ".venv",
            Path.DirectorySeparatorChar == '\\' ? "Scripts/python.exe" : "bin/python"));
        private static ServerLaunchSpec Spec() => new ServerLaunchSpec {
            sourceRuntime = true, projectPath = Root,
            expectedEntry = Path.Combine(Root, "upilotserver~", "run_upilot_mcp.py"),
            expectedModuleRoot = Path.Combine(Root, "upilotserver~", "src", "upilot_mcp")
        };
        private static HelloAckPayload Hello(ServerLaunchSpec spec) => new HelloAckPayload {
            accepted = true, configured_project_path = spec.projectPath, server_entry_path = spec.expectedEntry,
            server_module_root = spec.expectedModuleRoot, protocol_version = "1", identityContractVersion = 1,
            bridgeReadyContractVersion = UPilotBridge.BridgeReadyContractVersion, sourceRuntimeContractVersion = 1, registryVersion = 11,
            coreTools = SourceRuntimePolicy.RequiredCoreTools.ToArray(), server_version = "0.3.67", build_channel = "source"
        };

        [Test]
        public void ReleaseToSourceSelectsCurrentPackageEnvironmentAndRemovesExeReferences()
        {
            var previous = new UPilotProjectConfigData();
            previous.runtime = new UPilotRuntimeConfig { mode = "exe", serverExePath = "old-release.exe", serverVersion = "0.3.67" };
            previous.flowSourceDocument = "preserved-document";
            var python = SourceRuntimePolicy.SelectPython(previous.runtime, Root, path => path == Python);
            var next = SourceRuntimePolicy.Configuration(previous, python);
            SourceRuntimePolicy.VerifySaved(next, python);
            Assert.That(next.flowSourceDocument, Is.EqualTo(previous.flowSourceDocument));
            Assert.That(previous.runtime.mode, Is.EqualTo("exe"), "Never mutate the old cached config before Save succeeds.");
            Assert.That(previous.runtime.serverExePath, Is.EqualTo("old-release.exe"));
        }

        [Test]
        public void ExistingExplicitPythonCanBeReusedWhenPackageVenvIsMissing()
        {
            var selected = Path.Combine(Root, "external-python.exe");
            Assert.That(SourceRuntimePolicy.SelectPython(new UPilotRuntimeConfig { pythonPath = selected },
                Root, path => path == selected), Is.EqualTo(selected));
        }

        [Test]
        public async Task AutomaticEnvironmentInstallsAndReusesNativeInterpreter()
        {
            var packageRoot = Path.Combine(Path.GetTempPath(), "upilot venv " + Guid.NewGuid().ToString("N"));
            var venv = Path.Combine(packageRoot, "upilotserver~", ".venv");
            var expected = Path.DirectorySeparatorChar == '\\'
                ? Path.Combine(venv, "Scripts", "python.exe")
                : Path.Combine(venv, "bin", "python");
            var installs = 0;
            var validations = 0;
            Task Install(string interpreter)
            {
                Assert.That(interpreter, Is.EqualTo(expected));
                installs++;
                Directory.CreateDirectory(Path.GetDirectoryName(expected));
                File.WriteAllText(expected, "test interpreter");
                return Task.CompletedTask;
            }
            void Validate(string interpreter)
            {
                Assert.That(interpreter, Is.EqualTo(expected));
                validations++;
            }
            try
            {
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    var selected = await UPilotServerRuntimeService.PreparePythonEnvironmentAsync(
                        venv, Install, Validate, CancellationToken.None);
                    Assert.That(selected, Is.EqualTo(expected));
                }
                Assert.That(installs, Is.EqualTo(1));
                Assert.That(validations, Is.EqualTo(2));
                Assert.That(SourceRuntimePolicy.SelectPython(new UPilotRuntimeConfig(), packageRoot),
                    Is.EqualTo(Path.GetFullPath(expected)));
            }
            catch (OperationCanceledException ex) { Assert.Fail("Unexpected cancellation: " + ex); }
            finally
            {
                if (Directory.Exists(packageRoot)) Directory.Delete(packageRoot, true);
            }
        }

#if UNITY_EDITOR_OSX || UNITY_EDITOR_LINUX
        [Test]
        public void UnixPythonDiscoveryIncludesPathVersionedNamesAndMacGuiLocations()
        {
            var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "upilot-discovery-" + Guid.NewGuid())).FullName;
            try
            {
                var versioned = Path.Combine(root, "python3.11");
                File.WriteAllText(versioned, "");
                File.WriteAllText(versioned + "-config", "");
                var path = ":relative:" + root + ":" + root;
                var unix = UPilotServerRuntimeService.FindUnixPythonCandidates(path, false, default).ToArray();
                Assert.That(unix, Is.EqualTo(new[] { Path.Combine(root, "python3"), Path.Combine(root, "python"), versioned }));
                var mac = UPilotServerRuntimeService.FindUnixPythonCandidates("/usr/bin:/bin", true, default).ToArray();
                Assert.That(mac, Does.Contain("/opt/homebrew/bin/python3"));
                Assert.That(mac, Does.Contain("/usr/local/bin/python3"));
                Assert.That(mac, Does.Contain("/Library/Frameworks/Python.framework/Versions/Current/bin/python3"));
            }
            finally { Directory.Delete(root, true); }
        }

        [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "chmod")]
        private static extern int Chmod(string path, uint mode);

        [Test]
        public async Task UnixPythonDiscoverySkipsBrokenCandidatesAndRequiresCompleteProbeEvidence()
        {
            var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "upilot-discovery-" + Guid.NewGuid())).FullName;
            try
            {
                string Interpreter(string name, string version, int versionExit, string deps)
                {
                    var path = Path.Combine(root, name);
                    File.WriteAllText(path, "#!/bin/sh\nif [ \"$1\" = '--version' ]; then echo 'Python " +
                        version + "'; exit " + versionExit + "; fi\nprintf '%s\\n' " + deps + "\n");
                    Assert.That(Chmod(path, 448), Is.Zero, "chmod 0700 " + path);
                    return path;
                }
                var blocked = Path.Combine(root, "unlaunchable");
                File.WriteAllText(blocked, "");
                Assert.That(Chmod(blocked, 384), Is.Zero, "chmod 0600 " + blocked);
                var complete = "'mcp:True' 'websockets:True' 'yaml:True' 'PIL:True'";
                var failed = Interpreter("failed", "3.12", 1, complete);
                var old = Interpreter("old", "3.9", 0, complete);
                var partial = Interpreter("partial", "3.11", 0, "'mcp:True'");
                var usable = Interpreter("usable", "3.13", 0, complete);
                UnityEngine.TestTools.LogAssert.Expect(UnityEngine.LogType.Error,
                    new System.Text.RegularExpressions.Regex("无法执行候选 Python 解释器"));
                var result = await Task.Run(() => UPilotServerRuntimeService.ProbePythonCandidates(
                    new[] { blocked, failed, old, partial, usable }, default));
                Assert.That(result.PythonPath, Is.EqualTo(usable));
                Assert.That(result.IsUsable, Is.True);

                var fallback = await Task.Run(() => UPilotServerRuntimeService.ProbePythonCandidates(
                    new[] { failed, old, partial }, default));
                Assert.That(fallback.PythonPath, Is.EqualTo(partial));
                Assert.That(fallback.InterpreterUsable, Is.True);
                Assert.That(fallback.DependenciesComplete, Is.False);
            }
            catch (OperationCanceledException error) { Assert.Fail("Unexpected discovery cancellation: " + error); }
            finally { Directory.Delete(root, true); }
        }
#endif

        [Test]
        public void MissingEnvironmentFailsWithoutExeOrPathFallback()
        {
            Assert.Throws<FileNotFoundException>(() => SourceRuntimePolicy.SelectPython(
                new UPilotRuntimeConfig { mode = "exe", serverExePath = "still-exists.exe" }, Root, _ => false));
        }

        [TestCase("mode")]
        [TestCase("python")]
        [TestCase("exe")]
        [TestCase("version")]
        public void PersistedReadbackMustMatchEveryActiveRuntimeField(string field)
        {
            var config = SourceRuntimePolicy.Configuration(new UPilotProjectConfigData(), Python);
            if (field == "mode") config.runtime.mode = "exe";
            if (field == "python") config.runtime.pythonPath = Path.Combine(Root, "another-python.exe");
            if (field == "exe") config.runtime.serverExePath = "old.exe";
            if (field == "version") config.runtime.serverVersion = "0.3.67";
            Assert.Throws<InvalidOperationException>(() => SourceRuntimePolicy.VerifySaved(config, Python));
        }

        [Test]
        public void MatchingAuthenticatedSourceContractPasses()
        {
            var spec = Spec();
            SourceRuntimePolicy.VerifyHello(spec, Hello(spec));
        }

        [Test]
        public void UnavailableCommandLineEvidenceIsNotAnIdentityMismatch()
        {
            foreach (UPilotMcpServerManager.ProcessCommandLineOutcome outcome in
                Enum.GetValues(typeof(UPilotMcpServerManager.ProcessCommandLineOutcome)))
            {
                if (outcome == UPilotMcpServerManager.ProcessCommandLineOutcome.Succeeded) continue;
                var original = new TimeoutException("query-fixture-failure");
                var result = new UPilotMcpServerManager.ProcessCommandLineReadResult {
                    Outcome = outcome, ProcessId = 42, Stage = "process_exit", Exception = original
                };
                var error = Assert.Throws<SourceRuntimePreparationException>(() =>
                    UPilotMcpServerManager.VerifySourceCommandLine(Spec(), Python, result));
                Assert.That(error.Message, Does.Contain("无法核实身份").And.Contain("outcome=" + outcome));
                Assert.That(error.Message, Does.Not.Contain("不一致"));
                Assert.That(error.InnerException, Is.SameAs(original));
            }
        }

        [TestCase("matching")]
        [TestCase("entry")]
        [TestCase("project")]
        [TestCase("port")]
        public void AvailableCommandLineStillRequiresExactFrozenIdentity(string scenario)
        {
            var spec = Spec(); spec.httpPort = 18011; spec.wsPort = 18765;
            var log = Path.Combine(Root, "Logs", "upilot", "mcp-server.log");
            spec.arguments = $"--http-port {spec.httpPort} --port {spec.wsPort} --log-file \"{log}\"";
            var entry = scenario == "entry" ? Path.Combine(Root, "other.py") : spec.expectedEntry;
            var project = scenario == "project" ? Path.Combine(Root, "other-project") : spec.projectPath;
            var actualLog = Path.Combine(project, "Logs", "upilot", "mcp-server.log");
            var port = scenario == "port" ? 18012 : spec.httpPort;
            var result = new UPilotMcpServerManager.ProcessCommandLineReadResult {
                Outcome = UPilotMcpServerManager.ProcessCommandLineOutcome.Succeeded,
                CommandLine = $"\"{Python}\" \"{entry}\" --http-port {port} --port {spec.wsPort} --log-file \"{actualLog}\""
            };
            if (scenario == "matching") UPilotMcpServerManager.VerifySourceCommandLine(spec, Python, result);
            else
            {
                var error = Assert.Throws<SourceRuntimePreparationException>(() =>
                    UPilotMcpServerManager.VerifySourceCommandLine(spec, Python, result));
                Assert.That(error.Message, Does.Contain("不一致").And.Not.Contain("读取失败"));
            }
        }

        [TestCase("entry")]
        [TestCase("module")]
        [TestCase("project")]
        [TestCase("protocol")]
        [TestCase("identity")]
        [TestCase("bootstrap")]
        [TestCase("contract")]
        [TestCase("registry")]
        [TestCase("tool")]
        public void SameVersionAndSourceChannelDoNotHideWrongRuntimeOrMissingCore(string fault)
        {
            var spec = Spec(); var hello = Hello(spec);
            if (fault == "entry") hello.server_entry_path = Path.Combine(Root, "release.exe");
            if (fault == "module") hello.server_module_root = Path.Combine(Root, "old-package", "upilot_mcp");
            if (fault == "project") hello.configured_project_path = Path.Combine(Root, "other-project");
            if (fault == "protocol") hello.protocol_version = "2";
            if (fault == "identity") hello.identityContractVersion = 0;
            if (fault == "bootstrap") hello.bridgeReadyContractVersion = 0;
            if (fault == "contract") hello.sourceRuntimeContractVersion = 0;
            if (fault == "registry") hello.registryVersion = 10;
            if (fault == "tool") hello.coreTools = hello.coreTools.Skip(1).ToArray();
            Assert.Throws<SourceRuntimePreparationException>(() => SourceRuntimePolicy.VerifyHello(spec, hello));
        }
    }

    public sealed class PackageInstallIdentityTests
    {
        private string _workspace;
        private string _root;

        [SetUp]
        public void SetUp()
        {
            _workspace = Path.Combine(Path.GetTempPath(), "upilot-package-identity-" + Guid.NewGuid().ToString("N"));
            _root = Path.Combine(_workspace, "main-nightly-v0.3.67-dev");
            Directory.CreateDirectory(_root);
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_workspace)) Directory.Delete(_workspace, true);
        }

        [TestCase(PackageSource.Local, "none", true)]
        [TestCase(PackageSource.Embedded, "none", true)]
        [TestCase(PackageSource.Git, "none", false)]
        [TestCase(PackageSource.Registry, "none", false)]
        [TestCase(PackageSource.Git, "directory", true)]
        [TestCase(PackageSource.Git, "file", true)]
        [TestCase(PackageSource.Registry, "directory", true)]
        [TestCase(PackageSource.Registry, "file", true)]
        public void OnlyLocalOriginOrExactRootGitMarkerSelectsSource(PackageSource source, string marker, bool expected)
        {
            var path = Path.Combine(_root, ".git");
            if (marker == "directory") Directory.CreateDirectory(path);
            if (marker == "file") File.WriteAllText(path, "gitdir: unused-worktree-metadata");
            Assert.That(UPilotServerRuntimeService.IsSourcePackage(source, _root), Is.EqualTo(expected));
            Assert.That(UPilotPackageUpdateLifecycle.ShouldManagePackageUpdate(source, _root), Is.EqualTo(!expected));
        }

        [Test]
        public void HostAndNestedGitDirectoriesDoNotClassifyThePackage()
        {
            Directory.CreateDirectory(Path.Combine(_workspace, ".git"));
            Directory.CreateDirectory(Path.Combine(_root, "child", ".git"));
            Directory.CreateDirectory(Path.Combine(_root, ".github"));
            Assert.That(UPilotServerRuntimeService.IsSourcePackage(PackageSource.Git, _root), Is.False);
        }

        [Test]
        public void NextCheckObservesGitMarkerRemoval()
        {
            var marker = Path.Combine(_root, ".git");
            File.WriteAllText(marker, "gitdir: unused-worktree-metadata");
            Assert.That(UPilotServerRuntimeService.IsSourcePackage(PackageSource.Registry, _root), Is.True);
            File.Delete(marker);
            Assert.That(UPilotServerRuntimeService.IsSourcePackage(PackageSource.Registry, _root), Is.False);
        }

        [Test]
        public void UnknownOrUnreadablePackageRootNeverDefaultsToRelease()
        {
            Assert.Throws<InvalidOperationException>(() => UPilotServerRuntimeService.IsSourcePackage((PackageInfo)null));
            Assert.Throws<InvalidOperationException>(() => UPilotServerRuntimeService.IsSourcePackage(PackageSource.Local, null));
            Assert.Throws<InvalidOperationException>(() => UPilotServerRuntimeService.IsSourcePackage(PackageSource.Git, "relative"));
            Assert.Catch<IOException>(() => UPilotServerRuntimeService.IsSourcePackage(PackageSource.Registry, Path.Combine(_root, "missing")));
            var file = Path.Combine(_root, "file");
            File.WriteAllText(file, "not-a-directory");
            Assert.Throws<IOException>(() => UPilotServerRuntimeService.IsSourcePackage(PackageSource.Registry, file));
        }
    }

    public sealed class SourceRuntimeCleanupMachineTests
    {
        private long _now;
        private ServiceLifecycleMachine New(bool restore = true)
        {
            var machine = new ServiceLifecycleMachine(() => _now, "fixture-editor", "fixture-project");
            if (restore) machine.Restore(null);
            return machine;
        }
        private LifecycleRequest Request(LifecycleOperationKind kind) => new LifecycleRequest {
            RequestId = "fixture-request", Scope = "fixture-project", Kind = kind,
            Origin = LifecycleOrigin.User, TimeoutMs = 5000
        };
        private static void Signal(ServiceLifecycleMachine machine, LifecycleSignal signal, string reason = "") =>
            Assert.That(machine.Signal(machine.CaptureLease(), signal, reason), Is.True);

        [SetUp] public void SetUp() { _now = 1000; }

        [TestCase(LifecycleOperationKind.Restart)]
        [TestCase(LifecycleOperationKind.Start)]
        public void CleanupPreservesOwnerDeadlineAndCannotLaunchOrSucceed(LifecycleOperationKind kind)
        {
            var machine = New(); var admitted = machine.Admit(Request(kind));
            Signal(machine, LifecycleSignal.CleanupRequired, "source-validation-failed");
            Assert.That(machine.Snapshot().State, Is.EqualTo(LifecycleState.CleaningUp));
            Assert.That(machine.TryMarkDispatched(machine.CaptureLease(), LifecycleAction.Launch), Is.False);
            Assert.That(machine.TryMarkDispatched(machine.CaptureLease(), LifecycleAction.Cleanup), Is.True);
            Assert.That(machine.TryMarkDispatched(machine.CaptureLease(), LifecycleAction.Cleanup), Is.False);
            Signal(machine, LifecycleSignal.CleanupCompleted);
            var result = machine.Snapshot();
            Assert.That(result.Operation.Id, Is.EqualTo(admitted.OperationId));
            Assert.That(result.Operation.DeadlineMs, Is.EqualTo(admitted.DeadlineMs));
            Assert.That(result.Operation.Outcome, Is.EqualTo(LifecycleOutcome.Failed));
            Assert.That(result.Operation.Reason, Does.Contain("source-validation-failed"));
            Assert.That(result.HasPendingEffects, Is.False);
        }

        [Test]
        public void FailedNewLaunchCanCleanupAfterOriginalRestartStopWithoutReplayingStop()
        {
            var machine = New(); var admitted = machine.Admit(Request(LifecycleOperationKind.Restart));
            Signal(machine, LifecycleSignal.PreparedForStop);
            Assert.That(machine.TryMarkDispatched(machine.CaptureLease(), LifecycleAction.Stop), Is.True);
            Signal(machine, LifecycleSignal.StopCompleted);
            Assert.That(machine.TryMarkDispatched(machine.CaptureLease(), LifecycleAction.Launch), Is.True);
            Signal(machine, LifecycleSignal.LaunchCompleted);
            Signal(machine, LifecycleSignal.CleanupRequired, "wrong-module");
            Assert.That(machine.TryMarkDispatched(machine.CaptureLease(), LifecycleAction.Stop), Is.False);
            Assert.That(machine.TryMarkDispatched(machine.CaptureLease(), LifecycleAction.Cleanup), Is.True);
            Signal(machine, LifecycleSignal.CleanupCompleted);
            Assert.That(machine.Snapshot().Operation.Id, Is.EqualTo(admitted.OperationId));
            Assert.That(machine.Snapshot().Effects.Count(effect => effect.Action == LifecycleAction.Stop), Is.EqualTo(1));
            Assert.That(machine.Snapshot().Effects.Count(effect => effect.Action == LifecycleAction.Cleanup), Is.EqualTo(1));
        }

        [Test]
        public void DomainReloadPreservesCleanupDispatchReceiptAndOriginalDeadline()
        {
            var machine = New(); var admitted = machine.Admit(Request(LifecycleOperationKind.Restart));
            Signal(machine, LifecycleSignal.CleanupRequired, "bad-python");
            Assert.That(machine.TryMarkDispatched(machine.CaptureLease(), LifecycleAction.Cleanup), Is.True);
            _now += 100;
            var restored = New(false);
            Assert.That(restored.Restore(machine.Snapshot()).Accepted, Is.True);
            Assert.That(restored.Snapshot().State, Is.EqualTo(LifecycleState.CleaningUp));
            Assert.That(restored.Snapshot().Operation.DeadlineMs, Is.EqualTo(admitted.DeadlineMs));
            Assert.That(restored.TryMarkDispatched(restored.CaptureLease(), LifecycleAction.Cleanup), Is.False);
            Signal(restored, LifecycleSignal.CleanupCompleted);
            Assert.That(restored.Snapshot().Operation.Outcome, Is.EqualTo(LifecycleOutcome.Failed));
        }

        [Test]
        public void CleanupFailureKeepsOriginalRuntimeErrorAndReportsUnverifiedShutdown()
        {
            var machine = New(); machine.Admit(Request(LifecycleOperationKind.Restart));
            Signal(machine, LifecycleSignal.CleanupRequired, "wrong-source-module");
            Signal(machine, LifecycleSignal.Failed, "foreign-port-owner");
            Assert.That(machine.Snapshot().Operation.Reason, Does.Contain("wrong-source-module"));
            Assert.That(machine.Snapshot().Operation.Reason, Does.Contain("foreign-port-owner"));
            Assert.That(machine.Snapshot().Operation.Reason, Does.Contain("cleanup_unverified"));
            Assert.That(machine.Snapshot().Operation.Outcome, Is.EqualTo(LifecycleOutcome.Failed));
        }

        [Test]
        public void ExpiredCleanupNeverRenewsOrDispatchesAgain()
        {
            var machine = New(); var admitted = machine.Admit(Request(LifecycleOperationKind.Restart));
            Signal(machine, LifecycleSignal.CleanupRequired, "bad-python");
            _now = admitted.DeadlineMs;
            machine.Tick(machine.CaptureLease());
            Assert.That(machine.Snapshot().Operation.Outcome, Is.EqualTo(LifecycleOutcome.TimedOut));
            Assert.That(machine.TryMarkDispatched(machine.CaptureLease(), LifecycleAction.Cleanup), Is.False);
            Assert.That(machine.Admit(Request(LifecycleOperationKind.Restart)).Kind, Is.EqualTo(LifecycleAdmissionKind.Duplicate));
            Assert.That(machine.Snapshot().Operation.DeadlineMs, Is.EqualTo(admitted.DeadlineMs));
        }
    }
}
