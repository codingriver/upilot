using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    // Reference data only: actual project config and bind probes remain authoritative.
    internal sealed class UPilotPortRegistry
    {
        private readonly string _settingsPath;
        private readonly Func<int, bool> _available;
        private readonly Action<string, string> _write;
        private readonly Func<string, Dictionary<string, int[]>> _readRegistration;
        private readonly Action<string, string, int, int> _writeRegistration;

        // Explicit settings paths isolate callers/tests from the real user settings and legacy key.
        internal UPilotPortRegistry(string settingsPath = null, Func<int, bool> available = null,
            Action<string, string> write = null, Func<string, Dictionary<string, int[]>> readRegistration = null,
            Action<string, string, int, int> writeRegistration = null)
        {
            if (settingsPath != null && (string.IsNullOrWhiteSpace(settingsPath) || !Path.IsPathRooted(settingsPath)))
                throw new ArgumentException("用户配置文件必须使用绝对路径。", nameof(settingsPath));
            _settingsPath = Path.GetFullPath(settingsPath ?? UPilotUserSettings.ConfigPath);
            _available = available ?? UPilotPortAllocator.IsPortAvailable;
            _write = write ?? AtomicWrite;
            _readRegistration = readRegistration ?? UPilotUserSettings.ReadProjectPorts;
            _writeRegistration = writeRegistration ?? UPilotUserSettings.SetProjectPorts;
        }

        internal static UPilotPortRegistry ForUser() => new UPilotPortRegistry();

        internal static string NormalizeProject(string path) => UPilotUserSettings.NormalizeProjectPath(path);

        internal static string ConfigPath(string project) => Path.Combine(project, ".upilot", "config.json");

        internal static void ValidatePorts(int ws, int http)
        {
            if (ws < 1 || ws > 65535 || http < 1 || http > 65535 || ws == http)
                throw new InvalidDataException($"HTTP/WS 必须是不同的有效端口：WS={ws}, HTTP={http}。");
        }

        internal static UPilotProjectConfigData ReadConfig(string project)
        {
            var path = ConfigPath(project);
            // Missing fields must not silently become the default ports.
            var config = new UPilotProjectConfigData { mcp = new UPilotMcpConfig { wsPort = -1, httpPort = -1 } };
            string document = File.ReadAllText(path);
            JsonUtility.FromJsonOverwrite(document, config);
            config.flowSourceDocument = document;
            if (config.mcp == null)
                throw new InvalidDataException($"工程缺少端口配置：{path}");
            ValidatePorts(config.mcp.wsPort, config.mcp.httpPort);
            return config;
        }

        internal static void AtomicWrite(string path, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
            // On failure retain the candidate for diagnosis. Never delete the destination first.
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var bytes = new UTF8Encoding(false).GetBytes(text);
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(true);
            }
            try
            {
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            catch (Exception ex)
            {
                throw new IOException($"原子写入失败：source={temporary}, target={path}；临时文件已保留。", ex);
            }
        }

        internal (int wsPort, int httpPort) Recommend(string project, int ws, int http, int attempts,
            IEnumerable<int> excluded = null)
        {
            var registered = ReadRegisteredPorts();
            if (excluded != null) registered.UnionWith(excluded);
            return UPilotPortAllocator.FindAvailablePair(ws, http, attempts, _available, registered, wrap: true);
        }

        // A saved port may already be registered by this project. Only its replacement is a recommendation.
        internal int RecommendReplacement(int start, int retained, int attempts)
        {
            var registered = ReadRegisteredPorts();
            for (var i = 0; i < attempts; i++)
            {
                var candidate = (start - 1 + i) % 65535 + 1;
                if (candidate == retained || registered.Contains(candidate) || !_available(candidate)) continue;
                ValidateRecommendation(retained, candidate, retained);
                return candidate;
            }
            throw new IOException("本次搜索范围未找到可用端口，请手动指定其他端口范围。");
        }

        // Registration remains advisory for manual configuration, but recommendations must avoid it.
        private HashSet<int> ReadRegisteredPorts()
        {
            TryReadRegistration(out var projects);
            var ports = new HashSet<int>();
            foreach (var pair in projects.Values)
            {
                ports.Add(pair[0]);
                ports.Add(pair[1]);
            }
            return ports;
        }

        private bool TryReadRegistration(out Dictionary<string, int[]> projects)
        {
            try
            {
                projects = _readRegistration(_settingsPath) ?? throw new InvalidDataException("端口登记读取结果为空。");
                foreach (var pair in projects.Values)
                {
                    if (pair == null || pair.Length != 2)
                        throw new InvalidDataException("端口登记必须是 [WS端口, HTTP端口]。");
                    ValidatePorts(pair[0], pair[1]);
                }
                UPilotPortRegistration.ReadRecovered(_settingsPath);
                return true;
            }
            catch (Exception ex)
            {
                UPilotPortRegistration.ReportReadFallback(ex, _settingsPath);
                projects = new Dictionary<string, int[]>();
                return false;
            }
        }

        internal void ValidateRecommendation(int ws, int http, int retained = 0)
        {
            ValidatePorts(ws, http);
            var registered = ReadRegisteredPorts();
            foreach (var port in new[] { ws, http })
            {
                if (port != retained && registered.Contains(port))
                    throw new IOException($"推荐端口 {port} 已被登记，请重新推荐。");
                if (!_available(port))
                    throw new IOException($"推荐端口 {port} 当前不可绑定，请重新推荐。");
            }
        }

        // Only the actual project configuration and bind probes can block saving or startup.
        internal static UPilotProjectConfigData ValidateConfig(string project, UPilotProjectConfigData requested = null,
            bool requireAvailable = false, bool preserveExistingPorts = false, Func<int, bool> available = null)
        {
            project = NormalizeProject(project);
            var configPath = ConfigPath(project);
            var existing = File.Exists(configPath) ? ReadConfig(project) : null;
            var config = requested ?? existing ?? throw new IOException($"工程配置不存在：{configPath}");
            // The already-required read supplies the latest Flow segment, even if a caller holds an older DTO.
            if (requested != null) config.flowSourceDocument = existing?.flowSourceDocument;
            if (preserveExistingPorts && existing != null) config.mcp = existing.mcp;
            var ports = config.mcp ?? throw new InvalidDataException("工程缺少 mcp 配置。");
            ValidatePorts(ports.wsPort, ports.httpPort);
            var pairChanged = requested != null && existing != null &&
                              (ports.wsPort != existing.mcp.wsPort || ports.httpPort != existing.mcp.httpPort);
            available ??= UPilotPortAllocator.IsPortAvailable;
            foreach (var port in new[] { ports.wsPort, ports.httpPort })
            {
                var unchanged = existing != null && (existing.mcp.wsPort == port || existing.mcp.httpPort == port);
                if ((requireAvailable || pairChanged || !unchanged) && !available(port))
                    throw new IOException($"端口 {port} 当前不可绑定，可能被占用或受系统保留/权限限制；请在设置中确认推荐端口。");
            }
            return config;
        }

        internal void Sync(string project, bool requireAvailable = false) =>
            Commit(project, null, requireAvailable);

        // Project validation still throws; this result describes this call's advisory write only.
        internal bool TrySyncReference(string project, bool requireAvailable = false) =>
            CommitCore(project, null, requireAvailable, false);

        internal void Commit(string project, UPilotProjectConfigData requested, bool requireAvailable = false,
            bool preserveExistingPorts = false) =>
            CommitCore(project, requested, requireAvailable, preserveExistingPorts);

        private bool CommitCore(string project, UPilotProjectConfigData requested, bool requireAvailable,
            bool preserveExistingPorts)
        {
            project = NormalizeProject(project);
            var config = ValidateConfig(project, requested, requireAvailable, preserveExistingPorts, _available);
            var ports = config.mcp;
            var configPath = ConfigPath(project);
            if (requested != null) _write(configPath, UPilotProjectConfig.Serialize(config));
            var verified = ReadConfig(project).mcp;
            if (verified.wsPort != ports.wsPort || verified.httpPort != ports.httpPort)
                throw new IOException($"工程端口在保存期间发生变化：{configPath}");
            try
            {
                _writeRegistration(_settingsPath, project, ports.wsPort, ports.httpPort);
                UPilotPortRegistration.Recovered("同步参考端口登记", _settingsPath);
                return true;
            }
            catch (Exception ex)
            {
                UPilotPortRegistration.Report("同步参考端口登记", ex, _settingsPath);
                return false;
            }
        }

        internal void Print()
        {
            var readSucceeded = TryReadRegistration(out var projects);
            if (!readSucceeded)
            {
                Debug.Log($"[UPilotPorts] {_settingsPath}\n读取端口登记失败，运行时使用默认空表；原配置文件未修改。");
                return;
            }
            var names = new List<string>(projects.Keys);
            names.Sort(StringComparer.Ordinal);
            var value = new StringBuilder();
            foreach (var project in names)
            {
                var ports = projects[project];
                if (value.Length != 0) value.Append('\n');
                value.Append(project).Append(": WS=").Append(ports[0]).Append(", HTTP=").Append(ports[1]);
            }
            Debug.Log($"[UPilotPorts] {_settingsPath}\n" + (value.Length == 0 ? "暂无端口登记" : value.ToString()));
        }

        internal void Clear()
        {
            try
            {
                UPilotUserSettings.ClearProjectPorts(_settingsPath);
                Logger.Log("Ports", $"[UPilotPorts] 已清除参考端口登记：{_settingsPath}；工程配置和运行中的服务不变。");
                UPilotPortRegistration.Recovered("清除参考端口登记", _settingsPath);
            }
            catch (Exception ex) { UPilotPortRegistration.Report("清除参考端口登记", ex, _settingsPath); }
        }
    }

    internal static class UPilotPortRegistration
    {
        internal static string LastError { get; set; } = "";
        internal static string LastWarning { get; set; } = "";
        private const string ReadOperation = "读取参考端口登记";
        private static string _readWarningPath;
        private static string _readWarning;

        internal static void ReportReadFallback(Exception exception, string settingsPath)
        {
            UPilotUserSettings.ReportReadFallback(ReadOperation, settingsPath, "projectPorts", "空表", exception, out var error);
            _readWarningPath = settingsPath;
            _readWarning = error;
            LastWarning = error;
        }

        internal static void ReadRecovered(string settingsPath)
        {
            UPilotUserSettings.ReadFallbackRecovered(ReadOperation, settingsPath);
            if (!string.Equals(_readWarningPath, settingsPath, StringComparison.Ordinal)) return;
            if (LastWarning == _readWarning) LastWarning = "";
            _readWarningPath = null;
            _readWarning = null;
        }

        internal static void OnEndpointsConfirmed() => LastError = "";

        internal static bool TrySyncCurrent(bool requireAvailable = false)
        {
            try
            {
                UPilotPortRegistry.ValidateConfig(UPilotProjectConfig.ProjectRoot, requireAvailable: requireAvailable);
                UPilotProjectConfig.Reload();
                UPilotProjectConfig.ApplyEndpoints(UPilotBridge.Instance);
                OnEndpointsConfirmed();
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                Logger.ReportFailure("Ports", "[UPilotPorts] 工程端口校验失败：", ex);
                return false;
            }
            try { UPilotPortRegistry.ForUser().Sync(UPilotProjectConfig.ProjectRoot); }
            catch (Exception ex) { Report("同步参考端口登记", ex); }
            return true;
        }

        internal static void Report(string operation, Exception ex, string settingsPath = null)
        {
            settingsPath ??= UPilotUserSettings.ConfigPath;
            LastWarning = ex.Message;
            Logger.ReportFailure("Ports", $"[UPilotPorts] operation={operation}; project={UPilotProjectConfig.ProjectRoot}; " +
                $"registry={settingsPath}; 端口登记读写失败；工程配置保存与实际端口校验结果独立。", ex,
                scope: DiagnosticScope(operation, settingsPath));
        }

        internal static void Recovered(string operation, string settingsPath)
        {
            Logger.CloseDiagnostics(DiagnosticScope(operation, settingsPath));
            LastWarning = "";
        }

        private static string DiagnosticScope(string operation, string settingsPath) =>
            "ports|" + operation + "|" + settingsPath;
    }
}
