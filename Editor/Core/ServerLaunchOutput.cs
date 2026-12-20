// SPDX-License-Identifier: MIT
using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace CodingRiver.UPilot
{
    // Bounded process evidence, never a service state or recovery controller.
    internal sealed class ServerLaunchOutput
    {
        private const int Limit = 8192;
        private readonly object _gate = new object();
        private readonly StringBuilder _output = new StringBuilder();
        internal Task Drained { get; }

        internal ServerLaunchOutput(Process process)
        {
            Drained = Task.WhenAll(Task.Run(() => DrainAsync(process.StandardOutput)),
                Task.Run(() => DrainAsync(process.StandardError)));
        }

        private async Task DrainAsync(StreamReader reader)
        {
            try
            {
                var buffer = new char[1024];
                int count;
                while ((count = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
                    Append(new string(buffer, 0, count));
            }
            catch (Exception error)
            {
                // Reader teardown cannot become another service-state writer.
                Logger.ReportFailure("SERVER", "读取 Server 启动输出失败。", error, scope: "server-launch-output");
            }
        }

        private void Append(string value)
        {
            lock (_gate)
            {
                _output.Append(value);
                if (_output.Length > Limit) _output.Remove(0, _output.Length - Limit);
            }
        }

        internal string Snapshot()
        {
            lock (_gate) return UPilotServerProcessInspection.RedactCommandLine(_output.ToString());
        }

        internal static Exception ObserveExit(Process process, ServerLaunchOutput output)
        {
            if (!process.HasExited) return null;
            return new InvalidOperationException("Server 启动进程在就绪前退出；pid=" + process.Id +
                " exitCode=" + process.ExitCode + "\n" + (output?.Snapshot() ?? "启动输出不可用（可能已发生 Domain Reload）。"));
        }
    }
}
