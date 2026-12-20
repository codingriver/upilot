// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace CodingRiver.UPilot.Tests
{
    public sealed class MacPythonEnvironmentTests
    {
        [TestCase(false, true, UPilotServerRuntimeMode.Python, true)]
        [TestCase(false, true, UPilotServerRuntimeMode.StandaloneExe, true)]
        [TestCase(false, false, UPilotServerRuntimeMode.Python, true)]
        [TestCase(true, false, UPilotServerRuntimeMode.Python, true)]
        public void WizardUsesPythonAcrossPlatformsAndLegacyRuntimeModes(bool source, bool macOS,
            UPilotServerRuntimeMode mode, bool python)
        {
            Assert.That(UPilotMainWindow.DefaultSetupUsesPython(source, macOS, mode), Is.EqualTo(python));
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task LockedInstallOnlyBootstrapsAMissingBase(bool baseInstalled)
        {
            var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "UPilot 环境 " + Guid.NewGuid())).FullName;
            try
            {
                var requirements = Path.Combine(root, "requirements.lock");
                var python = Path.Combine(root, "base python");
                File.WriteAllText(requirements, "");
                File.WriteAllText(python, "");
                var commands = new List<string>();
                var downloads = 0;
                await PythonVirtualEnvironment.InstallAsync(Path.Combine(root, "venv"), requirements, true,
                    () => baseInstalled ? python : null, token => { downloads++; return Task.FromResult(python); },
                    (interpreter, token) => true, (file, args, timeout, token) => commands.Add(args),
                    phase => { }, CancellationToken.None);
                Assert.That(downloads, Is.EqualTo(baseInstalled ? 0 : 1));
                Assert.That(commands, Has.Count.EqualTo(4));
                Assert.That(commands[0], Does.Contain("-m venv"));
                Assert.That(commands[1], Does.Contain("sys.prefix"));
                Assert.That(commands[2], Does.Contain("--require-hashes --only-binary=:all:"));
                Assert.That(commands[3], Does.EndWith(" check"));
            }
            catch (OperationCanceledException error) { Assert.Fail("Unexpected cancellation: " + error); }
            finally { Directory.Delete(root, true); }
        }

        [Test]
        public void UvDiscoveryReadsOnlyAbsolutePathsAndChecksUserBin()
        {
            var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "UPilot uv 路径 " + Guid.NewGuid())).FullName;
            try
            {
                var windows = Path.DirectorySeparatorChar == '\\';
                var bin = Directory.CreateDirectory(Path.Combine(root, ".local", "bin")).FullName;
                var uv = Path.Combine(bin, windows ? "uv.exe" : "uv");
                File.WriteAllText(uv, "");
                Assert.That(UPilotServerRuntimeService.FindUvExecutables(bin, root, windows),
                    Does.Contain(uv));
                Assert.That(UPilotServerRuntimeService.FindUvExecutables("", root, windows), Does.Contain(uv));
                var python = Path.Combine(root, "python with spaces");
                var json = "[{\"path\":null},{\"path\":\"relative\"},{\"path\":\"" +
                    python.Replace("\\", "\\\\") + "\"}]";
                Assert.That(UPilotServerRuntimeService.ReadUvPythonPaths(json), Is.EqualTo(new[] { python }));
                Assert.Throws<InvalidDataException>(() => UPilotServerRuntimeService.ReadUvPythonPaths("{}"));
            }
            finally { Directory.Delete(root, true); }
        }

#if UNITY_EDITOR_WIN
        [Test]
        public async Task ConcurrentWindowsVenvWaitsForCancelledInstallationAndRetries()
        {
            var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "UPilot concurrent " + Guid.NewGuid())).FullName;
            var venv = Path.Combine(root, ".venv");
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var firstOwner = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            var writing = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int installs = 0;
            async Task Install(string path)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, "ready");
                if (Interlocked.Increment(ref installs) == 1)
                {
                    writing.SetResult(true);
                    await Task.Delay(Timeout.Infinite, firstOwner.Token);
                }
            }
            Task<string> Prepare(CancellationToken token) => UPilotServerRuntimeService.PreparePythonEnvironmentAsync(
                venv, Install, path => Assert.That(File.ReadAllText(path), Is.EqualTo("ready")), token);
            try
            {
                var first = Prepare(firstOwner.Token);
                if (await Task.WhenAny(writing.Task, first) == first) await first;
                var second = Prepare(deadline.Token);
                var waiting = !second.IsCompleted && installs == 1;
                firstOwner.Cancel();
                OperationCanceledException cancelled = null;
                try { await first; }
                catch (OperationCanceledException error) { cancelled = error; }
                var selected = await second;
                Assert.That(waiting, Is.True);
                Assert.That(cancelled, Is.Not.Null);
                Assert.That(selected, Is.EqualTo(PythonVirtualEnvironment.InterpreterPath(venv)));
                Assert.That(installs, Is.EqualTo(2));
            }
            catch (OperationCanceledException error) { Assert.Fail("Unexpected cancellation: " + error); }
            finally { firstOwner.Cancel(); Directory.Delete(root, true); }
        }

        [Test, Explicit("Requires a host with uv and an installed Python absent from PATH."), Timeout(1200000)]
        public async Task ConfigureFromUvOnlyHostAndReuse()
        {
            var server = Path.Combine(UPilotServerRuntimeService.GetPackageRoot(), "upilotserver~");
            var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "UPilot uv host " + Guid.NewGuid())).FullName;
            var tools = Path.Combine(root, "tools");
            var venv = Path.Combine(root, "venv");
            var cleanup = true;
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(18));
            try
            {
                var probe = await Task.Run(() => UPilotServerRuntimeService.ProbePython("", deadline.Token));
                Assert.That(probe.DiscoverySource, Is.EqualTo("uv"), probe.Message);
                TestContext.Progress.WriteLine("uv: " + probe.PythonPath + " " + probe.VersionText);
                int probes = 0;
                Task<string> Prepare() => Task.Run(() => UPilotServerRuntimeService.PrepareAutomaticPythonEnvironmentAsync(
                    venv, server, tools, true, false, () => { probes++; return probe.PythonPath; }, path => { },
                    phase => TestContext.Progress.WriteLine(phase), new UPilotDownloadOptions(), deadline.Token));
                var interpreter = await Prepare();
                Assert.That(await Prepare(), Is.EqualTo(interpreter));
                Assert.That(probes, Is.EqualTo(1));
                Assert.That(Directory.Exists(tools), Is.False, "Reusing the base interpreter must skip all tool downloads.");
                var version = await Task.Run(() => UPilotServerRuntimeService.RunProcessWithResult(interpreter,
                    "-B \"" + Path.Combine(server, "run_upilot_mcp.py") + "\" --version", 30000, deadline.Token));
                Assert.That(version.ExitCode, Is.Zero, version.Output);
                Assert.That(version.Output, Does.StartWith("upilot-mcp "));
            }
            catch (PythonPreparationUnconfirmedException) { cleanup = false; throw; }
            catch (OperationCanceledException error) { Assert.Fail("Unexpected cancellation: " + error); }
            finally { if (cleanup) await Task.Run(() => Directory.Delete(root, true)); }
        }

        [Test]
        public async Task FailedNewWindowsVenvCanRetryWithoutOverwritingExistingEnvironments()
        {
            var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "UPilot venv " + Guid.NewGuid())).FullName;
            try
            {
                var venv = Path.Combine(root, ".venv");
                Task Install(string interpreter)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(interpreter));
                    File.WriteAllText(interpreter, "owned");
                    return Task.CompletedTask;
                }
                Task<string> Prepare(Action<string> validate) => PythonVirtualEnvironment.PrepareAsync(
                    venv, Install, validate, (path, token) => Task.FromResult<IDisposable>(File.Create(path)),
                    false, _ => { }, CancellationToken.None);
                IOException failure = null;
                try { await Prepare(path => throw new IOException("invalid")); }
                catch (IOException error) { failure = error; }
                Assert.That(failure, Is.Not.Null);
                Assert.That(Directory.Exists(venv), Is.False);
                var py = await Prepare(path => Assert.That(File.Exists(path), Is.True));
                InvalidOperationException existingFailure = null;
                try { await Prepare(path => throw new IOException("existing invalid")); }
                catch (InvalidOperationException error) { existingFailure = error; }
                Assert.That(existingFailure, Is.Not.Null);
                Assert.That(File.ReadAllText(py), Is.EqualTo("owned"));
            }
            catch (OperationCanceledException error) { Assert.Fail("Unexpected cancellation: " + error); }
            finally { Directory.Delete(root, true); }
        }
#endif

#if UNITY_EDITOR_OSX
        [Test]
        public async Task InterruptedInstallStartsFreshAndOnlyPublishesAfterVerification()
        {
            var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "UPilot partial " + Guid.NewGuid())).FullName;
            try
            {
                var venv = Path.Combine(root, "venv");
                var prepared = new List<string>();
                var validates = 0;
                Task Install(string path)
                {
                    Assert.That(Directory.Exists(venv), Is.False);
                    prepared.Add(path);
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    File.WriteAllText(path, "test interpreter");
                    if (prepared.Count == 1) throw new InvalidDataException("injected pip check failure");
                    return Task.CompletedTask;
                }
                Task<string> Prepare() => PythonVirtualEnvironment.PrepareAsync(venv, Install, path =>
                {
                    Assert.That(File.Exists(path), Is.True);
                    validates++;
                }, (path, token) => Task.FromResult<IDisposable>(File.Open(path, FileMode.OpenOrCreate)),
                    false, _ => { }, CancellationToken.None, publishAfterValidation: true);
                InvalidDataException failure = null;
                try { await Prepare(); }
                catch (InvalidDataException error) { failure = error; }
                Assert.That(failure, Is.Not.Null);
                Assert.That(Directory.Exists(venv), Is.False);
                Assert.That(File.Exists(prepared[0]), Is.False);
                var selected = await Prepare();
                Assert.That(prepared, Has.Count.EqualTo(2));
                Assert.That(prepared[0], Is.Not.EqualTo(prepared[1]));
                Assert.That(File.ReadAllText(selected), Is.EqualTo("test interpreter"));
                Assert.That(await Prepare(), Is.EqualTo(selected));
                Assert.That(prepared, Has.Count.EqualTo(2));
                Assert.That(validates, Is.EqualTo(2));
            }
            catch (OperationCanceledException error) { Assert.Fail("Unexpected cancellation: " + error); }
            finally { Directory.Delete(root, true); }
        }

        [Test]
        public void SharedPythonInstallLockExcludesAnotherOpenFile()
        {
            var path = Path.Combine(Path.GetTempPath(), "upilot-lock-" + Guid.NewGuid());
            try
            {
                using var other = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite);
                using (var first = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
                {
                    Assert.That(PythonVirtualEnvironment.TryLockForPythonInstall(first), Is.True);
                    Assert.That(PythonVirtualEnvironment.TryLockForPythonInstall(other), Is.False);
                }
                Assert.That(PythonVirtualEnvironment.TryLockForPythonInstall(other), Is.True);
            }
            finally { File.Delete(path); }
        }

#endif
#if UNITY_EDITOR_OSX || UNITY_EDITOR_WIN
        [Test]
        public async Task CorruptBootstrapCannotLaunchAProcess()
        {
            if (!ManagedPythonBootstrap.IsSupported) Assert.Ignore("当前 Editor 不支持受管安装。");
            var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "UPilot corrupt " + Guid.NewGuid())).FullName;
            try
            {
                var launched = false;
                InvalidDataException rejected = null;
                try
                {
                    await ManagedPythonBootstrap.EnsureInterpreterAsync(Path.Combine(root, "tools"),
                        (url, path, bytes, hash, token) =>
                        {
                            File.WriteAllBytes(path, new byte[] { 0 });
                            return Task.CompletedTask;
                        },
                        (path, token) => Task.FromResult<IDisposable>(File.Create(path)),
                        (process, timeout, token) => { launched = true; return ""; }, _ => { }, CancellationToken.None);
                }
                catch (InvalidDataException error) { rejected = error; }
                Assert.That(rejected, Is.Not.Null);
                Assert.That(launched, Is.False);
                Assert.That(Directory.GetDirectories(Path.Combine(root, "tools")), Is.Empty);
            }
            catch (OperationCanceledException error) { Assert.Fail("Unexpected cancellation: " + error); }
            finally { Directory.Delete(root, true); }
        }

        [Test, Explicit("Downloads the pinned platform runtime and wheels into a temporary environment."), Timeout(2400000)]
        public async Task ColdInstallWithoutHostPythonAndReuse()
        {
            if (!ManagedPythonBootstrap.IsSupported) Assert.Ignore("当前 Editor 不支持受管安装。");
            var server = Path.Combine(UPilotServerRuntimeService.GetPackageRoot(), "upilotserver~");
            var expectedVersion = UPilotServerRuntimeService.ReadBridgePackageVersion();
            var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "UPilot cold Python " + Guid.NewGuid())).FullName;
            var cleanup = true;
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(38));
            try
            {
                var calls = 0;
                string basePython = null;
                var venv = Path.Combine(root, "venv");
                var tools = Path.Combine(root, "tools");
                Task<string> Prepare() => Task.Run(() => UPilotServerRuntimeService.PrepareAutomaticPythonEnvironmentAsync(
                    venv, server, tools, true, false, () => { calls++; return null; }, path => basePython = path,
                    phase => TestContext.Progress.WriteLine(phase), new UPilotDownloadOptions(), deadline.Token));
                var interpreter = await Prepare();
                Assert.That(basePython, Does.StartWith(tools + Path.DirectorySeparatorChar));
                Assert.That(interpreter, Is.EqualTo(PythonVirtualEnvironment.InterpreterPath(venv)));
                var version = await Task.Run(() => UPilotServerRuntimeService.RunProcessWithResult(interpreter,
                    "-B \"" + Path.Combine(server, "run_upilot_mcp.py") + "\" --version", 30000, deadline.Token));
                Assert.That(version.TimedOut, Is.False);
                Assert.That(version.ExitCode, Is.Zero, version.Output);
                Assert.That(version.Output, Does.StartWith("upilot-mcp " + expectedVersion + " "));
                Assert.That(await Prepare(), Is.EqualTo(interpreter));
                Assert.That(calls, Is.EqualTo(1));
            }
            catch (PythonPreparationUnconfirmedException)
            {
                cleanup = false;
                TestContext.Progress.WriteLine("安装进程终止未确认，保留测试目录 " + root);
                throw;
            }
            catch (OperationCanceledException error) { Assert.Fail("Unexpected cancellation: " + error); }
            finally { if (cleanup) await Task.Run(() => Directory.Delete(root, true)); }
        }
#endif
    }
}
