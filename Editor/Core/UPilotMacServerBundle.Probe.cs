// SPDX-License-Identifier: MIT
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace CodingRiver.UPilot
{
    internal static partial class UPilotMacServerBundle
    {
        private static void ValidateArchitecture(Metadata metadata, Options options)
        {
            var actual = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64";
            if (metadata.architecture != actual || options.ExpectedArchitecture != null && options.ExpectedArchitecture != metadata.architecture)
                throw Invalid("Distribution architecture does not match the running host/accepted target.");
        }

        private static void ValidateHost(Metadata metadata, Options options, MonotonicProbeBudget budget, CancellationToken token)
        {
            ValidateArchitecture(metadata, options);
            var version = RunProbe("/usr/bin/sw_vers", new[] { "-productVersion" }, budget, token).Output.Trim();
            if (ParseVersion(version) < ParseVersion(metadata.minOsVersion)) throw Invalid("Host macOS is older than the bundle minimum.");
        }

        private static void ProbeWorker(string worker, Metadata metadata, MonotonicProbeBudget budget, CancellationToken token)
        {
            // Do not execute the payload before its architecture/signature probes.
            var actual = RunProbe("/usr/bin/lipo", new[] { "-archs", worker }, budget, token).Output.Trim();
            if (actual != (metadata.architecture == "arm64" ? "arm64" : "x86_64")) throw Invalid("Worker Mach-O architecture differs.");
            RunProbe("/usr/bin/codesign", new[] { "--verify", "--strict", "--verbose=2", worker }, budget, token);
            var signature = RunProbe("/usr/bin/codesign", new[] { "--display", "--verbose=4", worker }, budget, token);
            if (!Regex.IsMatch(signature.Output + "\n" + signature.Error, @"(?m)^Signature=adhoc\s*$"))
                throw Invalid("This candidate format requires an observed ad-hoc worker signature.");
            if (RunProbe(worker, new[] { "--version" }, budget, token).Output.Trim() != metadata.versionOutput)
                throw Invalid("Prepared worker version identity differs from bundle metadata.");
        }

        private sealed class ProbeOutput { internal string Output, Error; }

        private static ProbeOutput RunProbe(string executable, string[] arguments, MonotonicProbeBudget budget, CancellationToken token)
        {
            Check(budget, token);
            var start = new ProcessStartInfo {
                FileName = executable, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            // ArgumentList is part of .NET Standard 2.1 and avoids shell quoting.
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            foreach (var key in start.Environment.Keys.ToArray())
                if (key.StartsWith("DYLD_", StringComparison.OrdinalIgnoreCase) ||
                    key.StartsWith("PYTHON", StringComparison.OrdinalIgnoreCase) ||
                    key.StartsWith("UPILOT_", StringComparison.OrdinalIgnoreCase) ||
                    key.StartsWith("CONDA_", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(key, "VIRTUAL_ENV", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(key, "LD_LIBRARY_PATH", StringComparison.OrdinalIgnoreCase))
                    start.Environment.Remove(key);
            start.Environment["PYINSTALLER_RESET_ENVIRONMENT"] = "1";
            using var process = Process.Start(start) ?? throw new IOException("Mac bundle probe did not start: " + executable);
            var stdout = ReadProbeOutput(process.StandardOutput);
            var stderr = ReadProbeOutput(process.StandardError);
            _ = stdout.ContinueWith(task => { var ignored = task.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
            _ = stderr.ContinueWith(task => { var ignored = task.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
            try
            {
                // This method is worker-only; both producers are asynchronous
                // pipe reads with no Unity/main-thread continuation dependency.
                while (!process.WaitForExit(0))
                {
                    Check(budget, token);
                    if (stdout.IsFaulted) stdout.GetAwaiter().GetResult();
                    if (stderr.IsFaulted) stderr.GetAwaiter().GetResult();
                    process.WaitForExit(budget.RemainingMilliseconds(25));
                }
                while (!stdout.IsCompleted || !stderr.IsCompleted)
                {
                    Check(budget, token);
                    Thread.Sleep(Math.Min(5, budget.RemainingMilliseconds()));
                }
                // Completion has been proven for both producers.
                var output = stdout.GetAwaiter().GetResult();
                var error = stderr.GetAwaiter().GetResult();
                Check(budget, token);
                if (process.ExitCode != 0) throw new IOException("Mac bundle probe failed: " + executable +
                    " exitCode=" + process.ExitCode + "\n" + error);
                return new ProbeOutput { Output = output, Error = error };
            }
            catch (Exception original)
            {
                Exception cleanupError = null;
                var verified = false;
                try
                {
                    if (!process.HasExited) process.Kill(); // Only this short-lived probe, never a service.
                    // Cancellation does not authorize a new cleanup deadline. A
                    // Kill receipt alone does not prove process/resource release.
                    while ((!process.HasExited || !stdout.IsCompleted || !stderr.IsCompleted) && budget.RemainingMilliseconds() > 0)
                    {
                        if (!process.HasExited) process.WaitForExit(budget.RemainingMilliseconds(25));
                        else Thread.Sleep(Math.Min(5, budget.RemainingMilliseconds()));
                    }
                    verified = process.HasExited && stdout.IsCompleted && stderr.IsCompleted;
                }
                catch (Exception cleanup) { cleanupError = cleanup; }
                if (!verified)
                {
                    var failure = new AggregateException("Mac probe termination/resource cleanup is unverified under the original budget.",
                        original, cleanupError ?? new IOException("Probe work may still reference its prepared directory."));
                    failure.Data["UPilotMacProbeCleanupUnverified"] = true;
                    throw failure;
                }
                if (cleanupError != null) throw new AggregateException(original, cleanupError);
                throw;
            }
        }

        private static async Task<string> ReadProbeOutput(StreamReader reader)
        {
            var text = new StringBuilder();
            var chars = new char[1024];
            int count;
            while ((count = await reader.ReadAsync(chars, 0, chars.Length).ConfigureAwait(false)) != 0)
            {
                if (text.Length + count > 16384) throw Invalid("Native probe output exceeded its limit.");
                text.Append(chars, 0, count);
            }
            return text.ToString();
        }
    }
}
