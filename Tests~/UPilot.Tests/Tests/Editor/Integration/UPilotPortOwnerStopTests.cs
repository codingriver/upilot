// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using NUnit.Framework;
using StopManager = CodingRiver.UPilot.UPilotMcpServerManager;

namespace CodingRiver.UPilot.Tests
{
    public sealed class UPilotPortOwnerStopTests
    {
        private static readonly string Root = Path.Combine(Path.GetTempPath(), "UPilot Port Owner Stop Tests");
        private const int HttpPort = 18011, WsPort = 18765;
        private static string Quote(string value) => "\"" + value + "\"";
        private static MonotonicProbeBudget Budget() => MonotonicProbeBudget.FromDeadline(8000, () => 0);
        private static StopManager.ServerStopScope Scope(string entry = "") => new(Root, "", entry, HttpPort, WsPort,
            StopManager.ServerStopDiscoveryPolicy.PortOwnerCleanup);













#if UNITY_EDITOR_WIN


        private static Dictionary<int, List<int>> Ports(int pid = 0, int port = HttpPort) => pid == 0
            ? new Dictionary<int, List<int>>() : new Dictionary<int, List<int>> { [pid] = new List<int> { port } };

        private static StopManager.ServerStopDiscoveryProbes Probes(params Dictionary<int, List<int>>[] snapshots)
        {
            var index = 0;
            return new StopManager.ServerStopDiscoveryProbes {
                ReadListeningPorts = _ => snapshots[Math.Min(index++, snapshots.Length - 1)],
                ReadCommandLines = (_, _) => throw new InvalidOperationException("An EXE owner must not require a command-line query.")
            };
        }

        private static StopManager.ServerStopDiscovery Discover(StopManager.ServerStopScope scope,
            StopManager.ServerStopDiscoveryProbes probes, IEnumerable<int> known = null, int excluded = 0) =>
            StopManager.DiscoverStopTargets(scope, known ?? Array.Empty<int>(), Budget(), excluded,
                policy: StopManager.ServerStopDiscoveryPolicy.PortOwnerCleanup, probes: probes);

















        // All handles are opened only for these owned helpers. Discovery never invokes Terminate.
        internal sealed class OwnedProcess : IDisposable
        {
            internal readonly Process Process;
            internal readonly string Executable;
            private readonly string _directory;
            private OwnedProcess(Process process, string executable, string directory)
            { Process = process; Executable = executable; _directory = directory; }

            internal static OwnedProcess Start(string basename)
            {
                var directory = Path.Combine(Path.GetTempPath(), "upilot-owner-stop-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(directory);
                var executable = Path.Combine(directory, basename);
                File.Copy(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"), executable);
                Process process = null;
                try
                {
                    process = Process.Start(new ProcessStartInfo {
                        FileName = executable,
                        Arguments = "/d /q /c \"echo UPILOT_OWNED_PROCESS_READY & set /p UPILOT_OWNED_INPUT=\"",
                        UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                        RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
                    });
                    if (process == null) throw new InvalidOperationException("The owned helper did not start.");
                    var owned = new OwnedProcess(process, executable, directory);
                    try
                    {
                        var ready = process.StandardOutput.ReadLineAsync();
                        Assert.That(ready.Wait(5000), Is.True, "The owned helper did not become ready.");
                        Assert.That(ready.Result?.TrimEnd(), Is.EqualTo("UPILOT_OWNED_PROCESS_READY"));
                        Assert.That(process.HasExited, Is.False);
                        return owned;
                    }
                    catch { owned.Dispose(); throw; }
                }
                catch
                {
                    if (process == null) Directory.Delete(directory, true);
                    throw;
                }
            }

            public void Dispose()
            {
                try
                {
                    if (!Process.HasExited)
                    {
                        Process.StandardInput.WriteLine();
                        Process.StandardInput.Flush();
                        if (!Process.WaitForExit(5000))
                        {
                            Process.Kill(); // Only this fixture's exact owned child, if normal exit did not finish.
                            if (!Process.WaitForExit(5000)) throw new TimeoutException("The owned helper did not exit.");
                        }
                    }
                }
                finally { Process.Dispose(); Directory.Delete(_directory, true); }
            }
        }
#endif
    }
}
