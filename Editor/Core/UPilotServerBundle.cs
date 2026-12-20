// SPDX-License-Identifier: MIT
using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace CodingRiver.UPilot
{
    // Package preparation only. This class never launches or controls a service.
    internal static class UPilotServerBundle
    {
        private const string Magic = "UPBNDL01";
        private const int MaximumMetadataBytes = 65536;
        private const int MaximumOutputChars = 16384;

        [Serializable]
        internal sealed class Metadata
        {
            public int formatVersion;
            public string architecture, payloadSha256, runtimeFileName, runtimeSha256, versionOutput;
        }

        [Serializable]
        private sealed class PreparedRuntime
        {
            public int formatVersion;
            public string payloadSha256, executablePath;
        }

        internal sealed class PreparationOutput
        {
            internal int ExitCode;
            internal string Output = "", Error = "";
        }

        // Only the current marked bundle format is accepted.
        internal static Metadata ReadMetadata(string executable)
        {
            using var stream = new FileStream(executable, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length < 12) throw new InvalidDataException("Server bundle marker UPBNDL01 is required.");
            stream.Position = stream.Length - 12;
            using var reader = new BinaryReader(stream, new UTF8Encoding(false, true), true);
            var length = reader.ReadUInt32();
            if (Encoding.ASCII.GetString(reader.ReadBytes(8)) != Magic)
                throw new InvalidDataException("Server bundle marker UPBNDL01 is required.");
            if (length == 0 || length > MaximumMetadataBytes || length > stream.Length - 12)
                throw new InvalidDataException("Server bundle metadata length is invalid.");
            stream.Position = stream.Length - 12 - length;
            var json = new UTF8Encoding(false, true).GetString(reader.ReadBytes((int)length));
            var metadata = JsonUtility.FromJson<Metadata>(json);
            if (metadata == null || metadata.formatVersion != 1 || metadata.architecture != "x64" ||
                !IsDigest(metadata.payloadSha256) || !IsDigest(metadata.runtimeSha256) ||
                string.IsNullOrWhiteSpace(metadata.runtimeFileName) ||
                metadata.runtimeFileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                metadata.runtimeFileName.IndexOfAny("<>:\"/\\|?*\0".ToCharArray()) >= 0 ||
                Regex.IsMatch(metadata.runtimeFileName, @"[\x00-\x1f]", RegexOptions.CultureInvariant) ||
                metadata.runtimeFileName != Path.GetFileName(metadata.runtimeFileName) ||
                !Regex.IsMatch(metadata.runtimeFileName, @"\Aupilot-mcp-server(?:-.+)?\.exe\z", RegexOptions.IgnoreCase) ||
                string.IsNullOrWhiteSpace(metadata.versionOutput) || metadata.versionOutput.IndexOfAny(new[] { '\r', '\n' }) >= 0)
                throw new InvalidDataException("Server bundle metadata is invalid or unsupported.");
            return metadata;
        }

        internal static string ExpectedRuntimePath(Metadata metadata, string localApplicationData = null)
        {
            var root = localApplicationData ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(root) || !Path.IsPathRooted(root))
                throw new InvalidOperationException("Local application data directory is unavailable.");
            return Path.GetFullPath(Path.Combine(root, "UPilot", "RuntimeCache", metadata.architecture,
                metadata.payloadSha256.ToLowerInvariant(), metadata.runtimeFileName));
        }

        internal static string Prepare(string executable, MonotonicProbeBudget budget,
            CancellationToken token = default, string localApplicationData = null,
            Func<string, MonotonicProbeBudget, CancellationToken, PreparationOutput> prepareOverride = null)
        {
            Check(budget, token);
            executable = Path.GetFullPath(executable);
#if UNITY_EDITOR_OSX
            if (prepareOverride == null)
                return UPilotMacServerBundle.Prepare(executable, budget, token);
#endif
            var metadata = ReadMetadata(executable);
#if !UNITY_EDITOR_WIN
            if (prepareOverride == null) throw new PlatformNotSupportedException("Server bundles require Windows.");
#endif
            var expected = ExpectedRuntimePath(metadata, localApplicationData);
            var result = (prepareOverride ?? RunPreparation)(executable, budget, token);
            Check(budget, token);
            if (result == null || result.ExitCode != 0)
                throw PreparationFailure(result, executable, expected, "Server runtime preparation failed stage=prepare_runtime exitCode=" +
                    (result?.ExitCode.ToString() ?? "unknown") + "\n" +
                    UPilotServerProcessInspection.RedactCommandLine(result?.Error ?? "No preparation result."));
            if (result.Output == null || result.Output.Length > MaximumOutputChars)
                throw new InvalidDataException("Server runtime preparation output is missing or too large.");
            var prepared = JsonUtility.FromJson<PreparedRuntime>(result.Output.Trim());
            if (prepared == null || prepared.formatVersion != 1 || prepared.payloadSha256 != metadata.payloadSha256 ||
                !UPilotIdentityPaths.SamePath(prepared.executablePath, expected))
                throw new InvalidDataException("Server runtime preparation returned a different package or entry.");
            var after = ReadMetadata(executable);
            if (after == null || after.payloadSha256 != metadata.payloadSha256 ||
                after.runtimeSha256 != metadata.runtimeSha256 || after.runtimeFileName != metadata.runtimeFileName ||
                after.versionOutput != metadata.versionOutput || after.architecture != metadata.architecture ||
                after.formatVersion != metadata.formatVersion)
                throw new InvalidDataException("Server distribution changed during preparation.");
            VerifyRuntime(metadata, expected, budget, token);
            return expected;
        }

        private static Exception PreparationFailure(PreparationOutput result, string executable, string expected, string message)
        {
            // Parse only the launcher's existing structured failure boundary, never arbitrary log text.
            var native = Regex.Match(result?.Error ?? "",
                @"(?:\A|\r?\n)\[UPilot launcher\] stage=([a-z_][a-z0-9_]*) nativeError=([0-9]+)(?: |$)");
            if (!native.Success || !uint.TryParse(native.Groups[2].Value, out var code))
                return new InvalidOperationException(message);
            var stage = native.Groups[1].Value;
            var target = stage.StartsWith("cache_", StringComparison.Ordinal) ? expected : executable;
            if (code == 5)
                return new UPilotServerPreparationException("server_file_access_denied", message, target);
            if (code == 32 || code == 33)
                return new UPilotServerPreparationException("server_file_locked", message, target);
            if (code == 39 || code == 112)
                return new UPilotServerPreparationException("server_disk_full", message, target);
            if (stage == "cache_validate" && (code == 2 || code == 3 || code == 13 || code == 23 || code == 4393))
                return new UPilotServerPreparationException("server_runtime_cache_invalid",
                    "共享 Server 运行缓存校验失败，原缓存已保留。请关闭使用该版本的工程或先明确停止服务，再处理缓存；本次没有重建缓存或重放服务操作。\n" + message,
                    expected);
            if (stage == "payload_sha256" && code == 23)
                return new UPilotServerPreparationException("server_distribution_sha256_mismatch", message, executable);
            return new InvalidOperationException(message);
        }

        // Status/maintenance resolution is read-only: never unpack or repair from a query.
        internal static string ResolveExistingEntry(string executable, MonotonicProbeBudget budget,
            string localApplicationData = null)
        {
            if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable)) return executable;
            Check(budget, default);
#if UNITY_EDITOR_OSX
            return UPilotMacServerBundle.ResolveExistingEntry(executable, budget);
#else
            var metadata = ReadMetadata(executable);
            var expected = ExpectedRuntimePath(metadata, localApplicationData);
            VerifyRuntime(metadata, expected, budget, default);
            return expected;
#endif
        }

        private static void VerifyRuntime(Metadata metadata, string expected, MonotonicProbeBudget budget,
            CancellationToken token)
        {
            try
            {
                Check(budget, token);
                using var hash = SHA256.Create();
                using var stream = new FileStream(expected, FileMode.Open, FileAccess.Read, FileShare.Read);
                var buffer = new byte[65536];
                int count;
                while ((count = stream.Read(buffer, 0, buffer.Length)) != 0)
                {
                    Check(budget, token);
                    hash.TransformBlock(buffer, 0, count, buffer, 0);
                }
                hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                var digest = BitConverter.ToString(hash.Hash).Replace("-", "").ToLowerInvariant();
                if (!string.Equals(digest, metadata.runtimeSha256, StringComparison.OrdinalIgnoreCase))
                    throw new UPilotServerPreparationException("server_runtime_cache_invalid",
                        "共享 Server 运行入口 SHA256 校验失败，原缓存已保留；本次未启动服务。", expected,
                        expectedSha256: metadata.runtimeSha256, actualSha256: digest);
                Check(budget, token);
            }
            catch (FileNotFoundException error)
            {
                throw new UPilotServerPreparationException("server_runtime_cache_invalid",
                    "共享 Server 运行入口缺失，原缓存已保留；本次未启动服务。", expected, error);
            }
            catch (DirectoryNotFoundException error)
            {
                throw new UPilotServerPreparationException("server_runtime_cache_invalid",
                    "共享 Server 运行缓存缺失；本次未启动服务。", expected, error);
            }
        }

        private static PreparationOutput RunPreparation(string executable, MonotonicProbeBudget budget,
            CancellationToken token)
        {
            Check(budget, token);
            using var process = Process.Start(new ProcessStartInfo {
                FileName = executable, Arguments = "--prepare-runtime", UseShellExecute = false,
                CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            }) ?? throw new InvalidOperationException("Server runtime preparation did not create a helper process.");
            var output = ReadBoundedAsync(process.StandardOutput);
            var error = ReadBoundedAsync(process.StandardError);
            // Always observe asynchronous read failures, including when the original budget expires.
            _ = output.ContinueWith(task => { var ignored = task.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
            _ = error.ContinueWith(task => { var ignored = task.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
            try
            {
                while (!process.WaitForExit(0))
                {
                    Check(budget, token);
                    if (output.IsFaulted) output.GetAwaiter().GetResult();
                    if (error.IsFaulted) error.GetAwaiter().GetResult();
                    process.WaitForExit(budget.RemainingMilliseconds(25));
                }
                var reads = Task.WhenAll(output, error);
                while (!reads.IsCompleted)
                {
                    Check(budget, token);
                    reads.Wait(budget.RemainingMilliseconds(25));
                }
                reads.GetAwaiter().GetResult();
                Check(budget, token);
                return new PreparationOutput { ExitCode = process.ExitCode, Output = output.Result, Error = error.Result };
            }
            catch (Exception original)
            {
                try
                {
                    if (!process.HasExited) process.Kill(); // Only this non-service preparation helper.
                }
                catch (Exception cleanup) { throw new AggregateException(original, cleanup); }
                throw;
            }
        }

        private static async Task<string> ReadBoundedAsync(StreamReader reader)
        {
            var text = new StringBuilder();
            var buffer = new char[1024];
            int count;
            while ((count = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) != 0)
            {
                if (text.Length + count > MaximumOutputChars)
                    throw new InvalidDataException("Server runtime preparation output exceeded its limit.");
                text.Append(buffer, 0, count);
            }
            return text.ToString();
        }

        private static bool IsDigest(string value) => value != null &&
            Regex.IsMatch(value, @"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant);
        private static void Check(MonotonicProbeBudget budget, CancellationToken token)
        { token.ThrowIfCancellationRequested(); budget.ThrowIfExpired("Server runtime preparation exceeded its original budget."); }
    }
}
