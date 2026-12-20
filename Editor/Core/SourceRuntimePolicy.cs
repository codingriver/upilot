// SPDX-License-Identifier: MIT
using System;
using System.IO;
using System.Linq;
using CodingRiver.UPilot.Lifecycle;
using UnityEngine;

namespace CodingRiver.UPilot
{
    // Package/runtime facts only. Service decisions and effects remain with the Manager FSM.
    internal static class SourceRuntimePolicy
    {
        internal static readonly string[] RequiredCoreTools = {
            "unity_flow_yaml_import", "unity_capabilities_get", "unity_write_batch_register",
            "unity_operation_validate", "unity_operation_start"
        };

        internal static string SelectPython(UPilotRuntimeConfig runtime, string packageRoot,
            Func<string, bool> exists = null)
        {
            exists ??= File.Exists;
            // Existing source checkouts may bootstrap from their local .venv. A configured
            // absolute path remains authoritative, including environments prepared in the user cache.
            var selected = runtime?.pythonPath?.Trim();
            if (string.IsNullOrWhiteSpace(selected) || !string.Equals(runtime?.mode, "python", StringComparison.OrdinalIgnoreCase))
            {
                var venv = Path.Combine(packageRoot, "upilotserver~", ".venv");
                selected = Path.DirectorySeparatorChar == '\\'
                    ? Path.Combine(venv, "Scripts", "python.exe") : Path.Combine(venv, "bin", "python");
            }
            if (string.IsNullOrWhiteSpace(selected) || !Path.IsPathRooted(selected) || !exists(selected))
                throw new FileNotFoundException("源码 Server 需要现有 Python 3.11+ 环境；请先配置 Python 环境。不会回退旧 EXE 或 PATH。", selected);
            return Path.GetFullPath(selected);
        }

        internal static UPilotProjectConfigData Configuration(UPilotProjectConfigData current, string python)
        {
            var result = JsonUtility.FromJson<UPilotProjectConfigData>(JsonUtility.ToJson(current));
            result.flowSourceDocument = current.flowSourceDocument;
            result.runtime ??= new UPilotRuntimeConfig();
            result.runtime.mode = "python";
            result.runtime.pythonPath = python;
            result.runtime.serverExePath = "";
            result.runtime.serverVersion = "";
            return result;
        }

        internal static bool Matches(UPilotRuntimeConfig runtime, string python) => runtime != null &&
            string.Equals(runtime.mode, "python", StringComparison.OrdinalIgnoreCase) &&
            LifecycleIdentity.SamePath(runtime.pythonPath, python) &&
            string.IsNullOrEmpty(runtime.serverExePath) && string.IsNullOrEmpty(runtime.serverVersion);

        internal static void VerifySaved(UPilotProjectConfigData saved, string python)
        {
            if (!Matches(saved?.runtime, python))
                throw new InvalidOperationException("源码运行配置落盘回读不一致：预期 mode=python、匹配解释器且无 EXE/version 引用。");
        }

        internal static void VerifyHello(ServerLaunchSpec spec, HelloAckPayload hello)
        {
            if (spec?.sourceRuntime != true) return;
            var error = hello == null ? "hello_missing" :
                !LifecycleIdentity.SamePath(spec.projectPath, hello.configured_project_path) ? "project_identity_mismatch" :
                !LifecycleIdentity.SamePath(spec.expectedEntry, hello.server_entry_path) ? "entry_identity_mismatch" :
                !LifecycleIdentity.SamePath(spec.expectedModuleRoot, hello.server_module_root) ? "module_identity_mismatch" :
                hello.protocol_version != "1" || hello.identityContractVersion != 1 || hello.bridgeReadyContractVersion != UPilotBridge.BridgeReadyContractVersion
                    ? "protocol_contract_mismatch" :
                hello.sourceRuntimeContractVersion != 1 || hello.registryVersion < 11 ||
                RequiredCoreTools.Any(tool => hello.coreTools == null || !hello.coreTools.Contains(tool))
                    ? "core_capability_missing" : "";
            if (error.Length > 0)
                throw new SourceRuntimePreparationException($"源码 Server 校验失败 stage=hello reason={error} " +
                    $"expectedEntry={spec.expectedEntry} actualEntry={hello?.server_entry_path} " +
                    $"expectedModule={spec.expectedModuleRoot} actualModule={hello?.server_module_root} " +
                    $"actualProtocol={hello?.protocol_version} registryVersion={hello?.registryVersion}");
        }
    }

    internal sealed class SourceRuntimePreparationException : InvalidOperationException
    {
        internal SourceRuntimePreparationException(string message, Exception inner = null) : base(message, inner) { }
    }
}
