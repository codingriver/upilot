// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CodingRiver.UPilot
{
    internal static class EnvironmentProcessRunner
    {
        private static readonly List<Process> ActiveUvProcesses = new();

        internal static string ActiveUvExecutable
        {
            get
            {
                lock (ActiveUvProcesses)
                    return ActiveUvProcesses.Count == 0 ? "" : ActiveUvProcesses[ActiveUvProcesses.Count - 1].StartInfo.FileName;
            }
        }

        internal static ProcessStartInfo Command(string executable, params string[] arguments)
        {
            var start = new ProcessStartInfo(executable) {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            if (Path.DirectorySeparatorChar == '\\')
                start.Arguments = string.Join(" ", arguments.Select(QuoteWindows));
            else
                foreach (var argument in arguments) start.ArgumentList.Add(argument);
            foreach (var key in start.Environment.Keys.ToArray())
                if (key.StartsWith("PYTHON", StringComparison.OrdinalIgnoreCase) ||
                    key.StartsWith("UV_", StringComparison.OrdinalIgnoreCase) ||
                    key.StartsWith("DYLD_", StringComparison.OrdinalIgnoreCase) ||
                    key == "VIRTUAL_ENV" || key == "__PYVENV_LAUNCHER__") start.Environment.Remove(key);
            return start;
        }

        private static string QuoteWindows(string value) =>
            "\"" + System.Text.RegularExpressions.Regex.Replace(value, @"(\\*)(""|$)", match =>
                new string('\\', match.Groups[1].Length * 2 + (match.Groups[2].Length > 0 ? 1 : 0)) +
                match.Groups[2].Value) + "\"";

        internal static string RunUv(ProcessStartInfo start, int timeoutMs, CancellationToken token) =>
            Run(start, timeoutMs, token, tracksUv: true);

        internal static string Run(ProcessStartInfo start, int timeoutMs, CancellationToken token) =>
            Run(start, timeoutMs, token, tracksUv: false);

        private static string Run(ProcessStartInfo start, int timeoutMs, CancellationToken token, bool tracksUv)
        {
            token.ThrowIfCancellationRequested();
            var elapsed = Stopwatch.StartNew();
            using var process = Process.Start(start) ?? throw new IOException("无法启动环境准备命令：" + start.FileName);
            if (tracksUv)
                lock (ActiveUvProcesses) ActiveUvProcesses.Add(process);
            var stdout = ReadTailAsync(process.StandardOutput);
            var stderr = ReadTailAsync(process.StandardError);
            Exception failure = null;
            int Remaining() => Math.Max(0, timeoutMs - (int)Math.Min(int.MaxValue, elapsed.ElapsedMilliseconds));
            try
            {
                while (!process.WaitForExit(Math.Min(50, Remaining())))
                {
                    token.ThrowIfCancellationRequested();
                    if (Remaining() == 0) throw new TimeoutException("环境准备命令超时：" + start.FileName);
                }
                if (tracksUv)
                    lock (ActiveUvProcesses) ActiveUvProcesses.Remove(process);
                token.ThrowIfCancellationRequested();
                if (!Task.WaitAll(new Task[] { stdout, stderr }, Remaining()))
                    throw new TimeoutException("读取环境准备命令输出超时：" + start.FileName);
                if (process.ExitCode != 0)
                    throw new IOException($"环境命令失败：{start.FileName} (exit={process.ExitCode})\n{stderr.Result}\n{stdout.Result}");
                return stdout.Result.Trim();
            }
            catch (Exception error)
            {
                failure = error;
                throw;
            }
            finally
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill();
                        if (!process.WaitForExit(Remaining())) throw new TimeoutException("子进程退出未确认。");
                    }
                    if ((!stdout.IsCompleted || !stderr.IsCompleted) &&
                        !Task.WaitAll(new Task[] { stdout, stderr }, Remaining()))
                        throw new TimeoutException("子进程的输出管道仍被占用。");
                }
                catch (Exception cleanup)
                {
                    throw new PythonPreparationUnconfirmedException(
                        "环境命令退出未确认，保留本次目录。PID=" + process.Id,
                        failure == null ? cleanup : new AggregateException(failure, cleanup));
                }
                finally
                {
                    if (tracksUv)
                        lock (ActiveUvProcesses) ActiveUvProcesses.Remove(process);
                }
            }
        }

        private static async Task<string> ReadTailAsync(StreamReader reader)
        {
            var tail = new StringBuilder();
            var buffer = new char[1024];
            int count;
            while ((count = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
            {
                tail.Append(buffer, 0, count);
                if (tail.Length > 32768) tail.Remove(0, tail.Length - 32768);
            }
            return tail.ToString();
        }
    }
}

