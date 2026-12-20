// SPDX-License-Identifier: MIT
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    [Serializable]
    internal sealed class UPilotLocalPythonBinding
    {
        public string interpreterPath;
        public string lockSha256;
        public string platform;
        public string architecture;
    }

    [Serializable]
    internal sealed class UPilotDefaultPython
    {
        public string basePythonPath;
        public string version;
        public string runtimePath;
        public string lockSha256;
        public string platform;
        public string architecture;

        internal bool IsAvailable =>
            UPilotPythonRuntimeSettings.MatchesMachine(platform, architecture) &&
            Version.TryParse(version, out var parsed) && PythonEnvironmentService.SupportsPythonVersion(parsed) &&
            Path.IsPathFullyQualified(basePythonPath ?? "") && File.Exists(basePythonPath);
    }

    internal static class UPilotPythonRuntimeSettings
    {
        internal static string BindingKey => UPilotPreferences.ProjectKey("upilot.PythonRuntimeBinding");
        internal static string Platform => RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "windows"
            : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "macos" : "linux";
        internal static string Architecture => RuntimeInformation.ProcessArchitecture.ToString();
        private static UPilotLocalPythonBinding _binding;

        internal static UPilotLocalPythonBinding Binding => Volatile.Read(ref _binding);
        internal static bool MatchesMachine(string platform, string architecture) =>
            platform == Platform && architecture == Architecture;

        // Unity preferences are captured on the Editor thread. Background checks use the snapshot.
        internal static void ReloadBinding() => Volatile.Write(ref _binding, ReadBinding());
        internal static void ClearBindingCache() => Volatile.Write(ref _binding, null);

        internal static UPilotLocalPythonBinding ReadBinding()
        {
            try
            {
                var json = EditorPrefs.GetString(BindingKey, "");
                if (string.IsNullOrEmpty(json)) return null;
                var candidate = JsonUtility.FromJson<UPilotLocalPythonBinding>(json);
                return candidate != null && MatchesMachine(candidate.platform, candidate.architecture) &&
                    Path.IsPathFullyQualified(candidate.interpreterPath ?? "") ? candidate : null;
            }
            catch (Exception error)
            {
                Logger.ReportFailure("SETUP", "无法读取本机 Python 运行绑定", error);
                return null;
            }
        }

        internal static string ResolvePath(string mode, string legacyPath, UPilotLocalPythonBinding binding) =>
            mode == "python" && binding != null ? binding.interpreterPath : legacyPath;

        internal static UPilotRuntimeConfig ApplyBinding(UPilotRuntimeConfig runtime, UPilotLocalPythonBinding binding)
        {
            if (runtime?.mode != "python" || binding == null) return runtime;
            return new UPilotRuntimeConfig {
                mode = runtime.mode, pythonPath = binding.interpreterPath, pythonLockSha256 = binding.lockSha256 ?? "",
                serverExePath = runtime.serverExePath, serverVersion = runtime.serverVersion
            };
        }

        // Write and read back the local binding before removing its legacy project representation.
        internal static void CommitBinding(string interpreter, string digest, Action commitProject, Action verifyProject = null)
        {
            if (!Path.IsPathFullyQualified(interpreter ?? "") || !File.Exists(interpreter))
                throw new FileNotFoundException("本机 Python 解释器不可用。", interpreter);
            var binding = new UPilotLocalPythonBinding {
                interpreterPath = interpreter, lockSha256 = digest ?? "",
                platform = Platform, architecture = Architecture
            };
            var key = BindingKey;
            var previous = EditorPrefs.GetString(key, "");
            var json = JsonUtility.ToJson(binding);
            try
            {
                EditorPrefs.SetString(key, json);
                if (EditorPrefs.GetString(key, "") != json)
                    throw new IOException("本机 Python 运行绑定回读不匹配。");
                commitProject();
            }
            catch
            {
                if (EditorPrefs.GetString(key, "") == json)
                {
                    if (string.IsNullOrEmpty(previous)) EditorPrefs.DeleteKey(key);
                    else EditorPrefs.SetString(key, previous);
                }
                throw;
            }
            Volatile.Write(ref _binding, binding);
            // If readback fails after an atomic project write, the verified local binding
            // still resolves a document whose legacy fields may already be gone.
            verifyProject?.Invoke();
        }

        internal static async Task RememberDefaultAsync(PythonEnvironmentResult result, bool replace = false)
        {
            try
            {
                var record = new UPilotDefaultPython {
                    basePythonPath = result.BasePythonPath, version = result.PythonVersion?.ToString(),
                    runtimePath = result.PythonPath, lockSha256 = result.DependencyLockSha256,
                    platform = Platform, architecture = Architecture
                };
                if (!result.RuntimeReady || !record.IsAvailable) return;
                var path = UPilotUserSettings.ConfigPath;
                await Task.Run(async () =>
                {
                    UPilotDefaultPython rejected = null;
                    var existing = UPilotUserSettings.ReadDefaultPython(path);
                    if (!replace && existing?.IsAvailable == true &&
                        !UPilotIdentityPaths.SamePath(existing.basePythonPath, record.basePythonPath) &&
                        !await PythonEnvironmentService.IsUsableBaseInterpreterAsync(existing.basePythonPath).ConfigureAwait(false))
                        rejected = existing;
                    UPilotUserSettings.SaveDefaultPython(path, record, replace, rejected);
                });
            }
            catch (Exception error) { Logger.ReportFailure("SETUP", "无法保存本机默认 Python", error); }
        }
    }
}
