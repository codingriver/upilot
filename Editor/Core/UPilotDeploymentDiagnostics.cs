// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace CodingRiver.UPilot
{
    [Serializable]
    internal sealed class UPilotServerIdentity
    {
        public string server_version, protocol_version, build_channel, build_commit;
        public int identity_contract_version, server_pid;
        public string server_instance_id;
        public long server_started_at_ms;
        public string server_entry_path, server_module_root, server_install_source;
        public string configured_project_path, project_path, bridge_session_id;
    }

    [Serializable]
    internal sealed class UPilotServerHealth
    {
        public string server_version;
        public string protocol_version;
        public string build_channel;
        public string build_commit;
        public int identity_contract_version;
        public int server_pid;
        public string server_instance_id;
        public long server_started_at_ms;
        public string server_entry_path;
        public string server_module_root;
        public string server_install_source;
        public string configured_project_path;
        public string project_path;
        public string bridge_session_id;
        public bool bridge_probe_ok;
        public string bridge_probe_nonce;
        public string bridge_probe_error;
        public UPilotBridgeHealthDiagnostic bridge_diagnostics;
        public UPilotEditorObservation editor_observation;
    }

    [Serializable]
    internal sealed class UPilotEditorObservation
    {
        public string status;
        public string reason;
        public long observed_at_ms;
        public string session_id;
        public string producer_epoch;
        public long last_main_thread_pump_at_ms;
        public long pump_age_ms;
        public long heartbeat_at_ms;
        public long heartbeat_age_ms;
        public int main_thread_queue_depth;
        public string last_dequeued_command_id;
        public long waiting_since_ms;
        public long waiting_duration_ms;
        public int observation_count;
        public string lifecycle_phase;
        public string lifecycle_id;
        public long lifecycle_started_at_ms;
        public UPilotEditorStallSummary recent_stall;
    }

    [Serializable]
    internal sealed class UPilotEditorStallSummary
    {
        public string outcome;
        public string reason;
        public long started_at_ms;
        public long ended_at_ms;
        public long duration_ms;
        public long observed_update_gap_ms;
        public int observation_count;
        public string session_id;
        public string producer_epoch;
    }

    [Serializable]
    internal sealed class UPilotBridgeHealthDiagnostic
    {
        public long connected_at_ms;
        public long authenticated_at_ms;
        public long disconnected_at_ms;
        public string last_close_reason;
        public int oversize_count;
        public long oversize_at_ms;
        public string oversize_source;
        public int oversize_actual_bytes;
        public int oversize_limit_bytes;
        public string last_close_code;
    }

    internal enum UPilotHealthDisposition { Normal, ConfirmedFailure, WaitingLifecycle, Unconfirmed }
    internal static class UPilotHealthAssessment
    {
        internal static bool HasServiceIdentity(McpServerStatus server) =>
            server.ProcessOwnership == McpProcessOwnership.CurrentUPilot && server.ProcessId > 0 &&
            server.Identity?.server_pid == server.ProcessId && !string.IsNullOrEmpty(server.Identity.server_instance_id) &&
            UPilotDeploymentDiagnostics.SamePath(server.Identity.configured_project_path, UPilotProjectConfig.ProjectRoot);

        internal static bool HasLifecycleEvidence(McpServerStatus server) =>
            server.EditorObservationAvailable && server.EditorObservationStatus == "waiting_lifecycle" &&
            !string.IsNullOrEmpty(server.EditorObservationLifecycleId) &&
            server.EditorObservationLifecycleStartedAtUtcMs > 0 && HasServiceIdentity(server) &&
            !string.IsNullOrEmpty(server.EditorObservationSessionId) &&
            server.EditorObservationSessionId == server.Identity.bridge_session_id &&
            (server.EditorObservationLifecyclePhase == "enteringPlay" || server.EditorObservationLifecyclePhase == "exitingPlay" ||
             server.EditorObservationLifecyclePhase == "compiling" || server.EditorObservationLifecyclePhase == "domain_reload");

        // Health and cached Editor observations are advisory, including reported identity changes.
        internal static UPilotHealthDisposition Classify(BridgeStatus bridge, McpServerStatus server)
        {
            if (!string.IsNullOrEmpty(bridge.AuthenticationError) || server.ProcessOwnership == McpProcessOwnership.Foreign ||
                server.FailureKind == McpStatusFailureKind.Confirmed ||
                (server.IdentityAvailable && server.Identity != null &&
                 ((server.ProcessId > 0 && server.Identity.server_pid != server.ProcessId) ||
                  !UPilotDeploymentDiagnostics.SamePath(server.Identity.configured_project_path, UPilotProjectConfig.ProjectRoot))))
                return UPilotHealthDisposition.ConfirmedFailure;
            if (!server.StatusQueryCompleted || !server.IdentityAvailable || server.DiagnosisPending ||
                server.ProcessOwnership == McpProcessOwnership.Unknown)
                return UPilotHealthDisposition.Unconfirmed;
            return UPilotHealthDisposition.Normal;
        }

        internal static string LifecycleTitle(string phase) => phase == "enteringPlay" ? "Unity 正在进入 PlayMode" :
            phase == "exitingPlay" ? "Unity 正在退出 PlayMode" : phase == "domain_reload" ? "Unity 正在重载" : "Unity 正在编译";

        internal static string ObservationStatus(BridgeStatus bridge, McpServerStatus server) =>
            server.EditorObservationStatus == "waiting_lifecycle" &&
            Classify(bridge, server) != UPilotHealthDisposition.WaitingLifecycle
                ? "unknown" : server.EditorObservationStatus;

        internal static bool CanVerifyRecovery(BridgeStatus bridge, McpServerStatus server, long observedNowUtcMs = 0) =>
            HasServiceIdentity(server) && server.IdentityAvailable && bridge.IsWsOpen && bridge.IsAuthenticated &&
            bridge.SessionId == server.Identity.bridge_session_id;
    }

    internal sealed class UPilotDeploymentIssue
    {
        public string Code;
        public string Message;
        public bool Confirmed;
        public bool Blocking => Code != "health" && Code != "version" && Code != "channel" &&
            Code != "configured_entry" && Code != "module" && Code != "timeout";
    }

    // A domain's Bridge and its package identity stay together until reload.
    internal static class UPilotDeploymentDiagnostics
    {
        private static readonly Dictionary<string, UPilotDeploymentIssue> Issues = new();
        private static long _checkingSince;
        private static bool _transientStatus;
        private static string _lastDetails = "";

        internal static string Version => UPilotPackageIdentity.Version;
        internal static string PackageRoot => UPilotPackageIdentity.PackageRoot;
        internal static string Channel => UPilotPackageIdentity.Channel;
        internal static string InstallSource => UPilotPackageIdentity.InstallSource;
        internal static bool IsMain => UPilotPackageIdentity.IsMain;
        internal static string PythonEntry => UPilotPackageIdentity.PythonEntry;
        internal static string Details => _lastDetails;

        private static void Initialize() => UPilotPackageIdentity.Initialize();

        internal static string ExpectedEntry
        {
            get
            {
                if (UPilotServerRuntimeService.Instance.GetConfiguredMode() == UPilotServerRuntimeMode.Python)
                    return RealPath(PythonEntry);
                return RealPath(UPilotProjectConfig.Current.runtime?.serverExePath);
            }
        }

        internal static UPilotDeploymentIssue[] Observe(BridgeStatus bridge, McpServerStatus server, ServerLaunchSpec launchSpec = null)
        {
            Initialize();
            launchSpec ??= UPilotMcpServerManager.Instance.LaunchSpec;
            var entry = launchSpec?.expectedEntry ?? ExpectedEntry;
            var entrySource = launchSpec?.expectedEntry != null ? "当前启动记录" : "当前配置";
            var module = launchSpec != null ? launchSpec.expectedModuleRoot :
                UPilotServerRuntimeService.Instance.GetConfiguredMode() == UPilotServerRuntimeMode.Python
                    ? Path.Combine(PackageRoot, "upilotserver~", "src", "upilot_mcp") : "";
            if (string.IsNullOrEmpty(module)) { Issues.Remove("configured_entry"); Issues.Remove("module"); }
            if (!bridge.IsStarted && !server.IsRunning && server.StatusQueryCompleted &&
                string.IsNullOrEmpty(server.ErrorMessage))
            {
                _checkingSince = 0;
                return Issues.Values.ToArray();
            }
            _transientStatus = server.FailureKind == McpStatusFailureKind.Transient;
            var waiting = UPilotHealthAssessment.Classify(bridge, server) == UPilotHealthDisposition.WaitingLifecycle;
            if (waiting) { Issues.Remove("timeout"); _checkingSince = 0; }
            else if (_checkingSince == 0) _checkingSince = Stopwatch.GetTimestamp();
            Check("authentication", bridge.IsAuthenticated ? true :
                    string.IsNullOrEmpty(bridge.AuthenticationError) ? (bool?)null : false,
                bridge.AuthenticationError ?? "Bridge 尚未完成身份握手", missingIsError: false);
            Check("status", _transientStatus ? (bool?)null :
                    string.IsNullOrEmpty(server.ErrorMessage) ? server.StatusQueryCompleted ? true : (bool?)null : false,
                server.ErrorMessage ?? "状态尚未返回", missingIsError: false);
            if (server.StatusQueryCompleted && server.IsRunning)
            {
                Check("ownership", server.ProcessOwnership == McpProcessOwnership.Unknown ? (bool?)null :
                        server.ProcessOwnership == McpProcessOwnership.CurrentUPilot,
                    $"{(server.ProcessOwnership == McpProcessOwnership.Foreign ? "已确认端口属于其他项目或程序；" : "")}项目或进程身份未通过：期望 {UPilotProjectConfig.ProjectRoot}；PID={server.ProcessId?.ToString() ?? "未知"}；{server.ProcessOwnershipEvidence}");
                Check("identity", server.IdentityAvailable ? true : (bool?)null,
                    "等待当前连接的 Server 身份 ACK。");
                if (!string.IsNullOrEmpty(module))
                    Check("configured_entry", launchSpec != null ? SamePath(launchSpec.expectedEntry, PythonEntry) : SamePath(
                        Path.IsPathRooted(UPilotMcpServerManager.Instance.PythonEntryPath)
                            ? UPilotMcpServerManager.Instance.PythonEntryPath
                            : Path.Combine(UPilotProjectConfig.ProjectRoot, UPilotMcpServerManager.Instance.PythonEntryPath ?? ""),
                        PythonEntry),
                        $"配置入口与当前包不一致：配置={UPilotMcpServerManager.Instance.PythonEntryPath}；配套={PythonEntry}。自定义入口需要明确修改。");
            }
            var health = server.Identity;
            if (server.IdentityAvailable && health != null)
            {
                Compare("version", IsMain ? true : Known(health.server_version)
                    ? string.Equals(Version, health.server_version, StringComparison.Ordinal) : (bool?)null,
                    $"版本不一致：Bridge={Version}；Server={Text(health.server_version)}");
                Compare("channel", Known(health.build_channel) ? Channel == health.build_channel : (bool?)null,
                    $"渠道不一致：Bridge={Channel} ({InstallSource})；Server={Text(health.build_channel)} ({Text(health.server_install_source)})");
                Compare("protocol", health.identity_contract_version == 0 || !Known(health.protocol_version) ? (bool?)null :
                    health.identity_contract_version == UPilotBridge.IdentityContractVersion && health.protocol_version == "1",
                    $"协议不兼容：期望身份契约={UPilotBridge.IdentityContractVersion}、协议=1；实际身份契约=" +
                    $"{(health.identity_contract_version == 0 ? "未知/未返回" : health.identity_contract_version.ToString())}、协议={Text(health.protocol_version)}");
                Compare("entry", Known(health.server_entry_path) ? SamePath(entry, health.server_entry_path) : (bool?)null,
                    $"启动入口不一致（期望来源：{entrySource}）\n期望入口：{entry}\n实际入口：{Text(health.server_entry_path)}");
                if (!string.IsNullOrEmpty(module))
                    Compare("module", Known(health.server_module_root) ?
                        SamePath(module, health.server_module_root) : (bool?)null,
                        $"Server 模块来源错误：当前包={PackageRoot}；实际模块={Text(health.server_module_root)}");
                Compare("project", Known(health.configured_project_path) ?
                    SamePath(UPilotProjectConfig.ProjectRoot, health.configured_project_path) : (bool?)null,
                    $"项目身份冲突：期望={UPilotProjectConfig.ProjectRoot}；Server={Text(health.configured_project_path)}");
                Compare("instance", health.server_pid > 0 && Known(health.server_instance_id) && health.server_started_at_ms > 0 ?
                    server.ProcessId == health.server_pid : (bool?)null,
                    $"进程身份不完整或冲突：监听 PID={server.ProcessId?.ToString() ?? "未知"}；Server PID={health.server_pid}；实例={Text(health.server_instance_id)}");
            }
            var complete = server.StatusQueryCompleted && server.IdentityAvailable &&
                           bridge.IsAuthenticated && bridge.IsWsOpen && server.HttpPortListening && server.WsPortListening &&
                           !Issues.Values.Any(issue => issue.Blocking);
            if (complete)
            {
                Issues.Remove("timeout");
                _checkingSince = 0;
            }
            else if (!waiting && (Stopwatch.GetTimestamp() - _checkingSince) / (double)Stopwatch.Frequency >= 30)
            {
                Check("timeout", null, "状态尚未确认（观察超过 30 秒）：等待连接、进程身份、健康信息或握手证据；不凭等待时长确认故障。");
            }
            _lastDetails = $"Bridge：{Version}；渠道={Channel}；安装方式={InstallSource}；明确 main={IsMain}\n" +
                $"当前包：{PackageRoot}\n期望入口（{entrySource}）：{entry}\n" +
                $"Server：{Text(health?.server_version)}；渠道={Text(health?.build_channel)}；安装来源={Text(health?.server_install_source)}\n" +
                $"实际入口：{Text(health?.server_entry_path)}\n实际模块：{Text(health?.server_module_root)}\n" +
                $"期望项目：{UPilotProjectConfig.ProjectRoot}\n实际项目：{Text(health?.configured_project_path)}\n" +
                $"PID：{server.ProcessId?.ToString() ?? "未知"}；实例：{Text(health?.server_instance_id)}\n" +
                $"最后成功状态：{(server.LastSuccessfulStatusAtUtcMs > 0 ? UPilotRestartDiagnosticView.Time(server.LastSuccessfulStatusAtUtcMs) : "未知")}\n" +
                string.Join("\n", Issues.Values.Select(issue => issue.Code + "： " + issue.Message));
            return Issues.Values.ToArray();
        }

        internal static void ClearTransientHealthIssues()
        {
            foreach (var key in Issues.Where(pair => !pair.Value.Confirmed).Select(pair => pair.Key).ToArray())
                Issues.Remove(key);
            _checkingSince = 0;
        }

        private static void Compare(string key, bool? passed, string message) =>
            Check(key, passed, passed.HasValue ? message : "协议字段缺失或未返回；" + message);

        private static void Check(string key, bool? passed, string message, bool missingIsError = true)
        {
            if (passed == true) { if (Issues.Remove(key)) Logger.CloseDiagnostics("deployment-observation|" + key); return; }
            if (!passed.HasValue && !missingIsError)
            {
                if (key == "status" && _transientStatus) Issues.Remove(key);
                return;
            }
            if (!passed.HasValue && Issues.TryGetValue(key, out var existing) && existing.Confirmed) return;
            var issue = new UPilotDeploymentIssue { Code = key, Message = message, Confirmed = passed.HasValue };
            if (!issue.Blocking && (!Issues.TryGetValue(key, out var previous) || previous.Message != message))
                Logger.ReportServiceObservation("SERVER", message, scope: "deployment-observation|" + key, fingerprint: key);
            Issues[key] = issue;
        }

        private static bool Known(string value) => !string.IsNullOrWhiteSpace(value) && value != "unknown";
        private static string Text(string value) => Known(value) ? value : "未知/未返回";

        internal static bool SamePath(string left, string right) =>
            UPilotIdentityPaths.SamePath(left, right);

        internal static string RealPath(string path) => UPilotIdentityPaths.RealPath(path);
    }
}
