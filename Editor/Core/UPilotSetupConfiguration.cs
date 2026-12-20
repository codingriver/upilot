// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace CodingRiver.UPilot
{
    // These are read-only configuration facts, never service lifecycle states.
    internal enum UPilotSetupConfigurationKind
    {
        FirstSetup, IncompleteConfiguration, ExistingConfiguration, Completed, InvalidConfiguration, IntegrationBusy
    }

    internal sealed class UPilotSetupConfigurationAssessment
    {
        internal UPilotSetupConfigurationAssessment(UPilotSetupConfigurationKind kind, string message, IEnumerable<string> paths,
            int firstIncompleteStep = 0, UPilotSetupConfigurationSelection saved = null)
        {
            SuggestedClients = UPilotAgentSetup.DefaultSetupClients();
            Kind = kind;
            Message = message;
            EvidencePaths = Array.AsReadOnly(paths.Distinct().ToArray());
            FirstIncompleteStep = firstIncompleteStep;
            Saved = saved;
        }
        internal string[] SuggestedClients { get; }
        internal int FirstIncompleteStep { get; }
        internal UPilotSetupConfigurationSelection Saved { get; }
        internal UPilotSetupConfigurationKind Kind { get; }
        internal string Message { get; }
        internal IReadOnlyList<string> EvidencePaths { get; }
    }

    internal sealed class UPilotSetupConfigurationSelection
    {
        internal string ProjectRoot, PackageRoot, WsHost, RuntimeMode, RuntimePath, ServerVersion;
        internal int WsPort, HttpPort;
        internal bool SourcePackage;
        internal string PythonEntry;
        internal UPilotLocalPythonBinding PythonBinding;
        internal string[] EnabledAgentClients = Array.Empty<string>();
        internal bool? ProjectWriteAccessApproved;
        internal UPilotSetupConfigurationSelection Freeze() => new UPilotSetupConfigurationSelection {
            ProjectRoot = ProjectRoot, PackageRoot = PackageRoot, WsHost = WsHost, WsPort = WsPort, HttpPort = HttpPort,
            RuntimeMode = RuntimeMode, RuntimePath = RuntimePath, ServerVersion = ServerVersion,
            SourcePackage = SourcePackage, PythonEntry = PythonEntry, PythonBinding = PythonBinding,
            EnabledAgentClients = (string[])EnabledAgentClients?.Clone(),
            ProjectWriteAccessApproved = ProjectWriteAccessApproved
        };
    }

    internal static class UPilotSetupConfiguration
    {
        private const string BlockStart = "<!-- upilot:start -->", BlockEnd = "<!-- upilot:end -->";
        private static readonly string[] RulePaths = { "AGENTS.md", "CLAUDE.md", ".cursor/rules/upilot-unity-mcp.mdc" };

        internal static UPilotSetupConfigurationAssessment InspectAt(string projectRoot, bool completed, string packageRoot,
            bool sourcePackage = false, string pythonEntry = null, UPilotLocalPythonBinding pythonBinding = null)
        {
            var evidence = new List<string>();
            string inspectingPath = null;
            UPilotSetupConfigurationSelection saved = null;
            XElement config = null;
            try
            {
                var configPath = Path.Combine(projectRoot, ".upilot", "config.json");
                inspectingPath = configPath;
                if (ExistsStrict(configPath))
                {
                    evidence.Add(configPath);
                    config = UPilotUserSettings.ReadDocument(configPath, requireExisting: true);
                    ValidateExistingDocument(config);
                    saved = ReadDraft(config, projectRoot, packageRoot, sourcePackage, pythonEntry, pythonBinding);
                }
                foreach (var relative in RulePaths)
                {
                    var path = Path.Combine(projectRoot, relative);
                    inspectingPath = path;
                    if (!ExistsStrict(path)) continue;
                    var content = File.ReadAllText(path);
                    var start = content.Contains(BlockStart);
                    var end = content.Contains(BlockEnd);
                    if (start || end)
                    {
                        evidence.Add(path);
                        if (Regex.Matches(content, Regex.Escape(BlockStart)).Count != 1 ||
                            Regex.Matches(content, Regex.Escape(BlockEnd)).Count != 1 ||
                            content.IndexOf(BlockStart, StringComparison.Ordinal) > content.IndexOf(BlockEnd, StringComparison.Ordinal))
                            throw new InvalidDataException("UPilot 管理块标记不完整：" + path);
                    }
                }
                var integrationPaths = new[] { Path.Combine(projectRoot, ".upilot", "agent-integrations.json") }
                    .Concat(new[] { "Codex", "Claude Code" }.SelectMany(client =>
                        UPilotAgentSetup.GetAgentSkillInstallPaths(projectRoot, client, packageRoot, includeLegacy: true))
                        .Select(path => Path.Combine(path, "SKILL.md")));
                foreach (var path in integrationPaths)
                {
                    inspectingPath = path;
                    if (!ExistsStrict(path)) continue;
                    evidence.Add(path);
                    if (path.EndsWith(".json", StringComparison.Ordinal))
                        UPilotUserSettings.ReadDocument(path, requireExisting: true);
                    else File.ReadAllText(path);
                }
                if (saved == null)
                {
                    // A registration can identify an existing project, but cannot block core setup.
                    foreach (var status in UPilotAgentSetup.InspectRegistrations(projectRoot, UPilotBridge.DefaultHttpPort))
                        if (status.HasUPilotEntry) evidence.Add(status.ConfigPath);
                    if (evidence.Count == 0 && !completed)
                        return new UPilotSetupConfigurationAssessment(UPilotSetupConfigurationKind.FirstSetup, "当前项目尚无 UPilot 配置。", evidence);
                    throw new IncompleteSetup(0, "尚未配置端口，默认自动分配。", configPath);
                }
                inspectingPath = configPath;
                VerifyDocument(config, saved, saved, configPath);
                VerifyIntegrations(saved);
                return new UPilotSetupConfigurationAssessment(completed ? UPilotSetupConfigurationKind.Completed :
                    UPilotSetupConfigurationKind.ExistingConfiguration, "本机配置检查通过，可以采用已有配置。", evidence, saved: saved);
            }
            catch (IntegrationBusyException busy)
            {
                return new UPilotSetupConfigurationAssessment(UPilotSetupConfigurationKind.IntegrationBusy,
                    busy.Message, new[] { Path.Combine(projectRoot, ".upilot", "config.json") }, saved: saved);
            }
            catch (IncompleteSetup missing)
            {
                return new UPilotSetupConfigurationAssessment(UPilotSetupConfigurationKind.IncompleteConfiguration,
                    missing.Message + "\n" + missing.Path, evidence, missing.Step, saved);
            }
            catch (Exception ex)
            {
                // The caller emits the original exception once; a failed read is never absence.
                throw new UPilotSetupConfigurationException(evidence.Concat(inspectingPath == null ? Array.Empty<string>() : new[] { inspectingPath }).Distinct().ToArray(), ex);
            }
        }

        internal static void VerifyAt(UPilotSetupConfigurationSelection selection)
        {
            if (selection == null) throw new ArgumentNullException(nameof(selection));
            var path = Path.Combine(selection.ProjectRoot, ".upilot", "config.json");
            var root = UPilotUserSettings.ReadDocument(path, requireExisting: true);
            ValidateExistingDocument(root);
            var draft = ReadDraft(root, selection.ProjectRoot, selection.PackageRoot, selection.SourcePackage,
                selection.PythonEntry, selection.PythonBinding);
            VerifyDocument(root, draft, selection, path);
        }

        private sealed class IntegrationBusyException : IOException
        {
            internal IntegrationBusyException(string detail)
                : base("Agent 规则或 Skill 正在检查或同步。请稍后点击「重新检查配置」。\n" + detail) { }
        }

        private static void VerifyDocument(XElement root, UPilotSetupConfigurationSelection draft,
            UPilotSetupConfigurationSelection selection, string path)
        {
            if (string.IsNullOrEmpty(draft.WsHost) || draft.WsPort == 0 || draft.HttpPort == 0)
                throw new IncompleteSetup(0, "项目地址不完整，默认自动配置。", path);
            VerifyRuntime(draft, path);
            if (!draft.ProjectWriteAccessApproved.HasValue) throw new IncompleteSetup(2, "请检查首页的项目写入权限。", path);
            VerifySelectedDocument(root, selection);
            if (selection.ProjectWriteAccessApproved.HasValue)
                Equal(draft.ProjectWriteAccessApproved.Value, selection.ProjectWriteAccessApproved.Value, "safety.writeAccessApproved");
        }

        private static void VerifyRuntime(UPilotSetupConfigurationSelection draft, string configPath)
        {
            if (draft.RuntimeMode == null || draft.SourcePackage && draft.RuntimeMode != "python")
                throw new IncompleteSetup(1, "当前包需要配置服务运行环境，默认自动准备 Python。", configPath);
            var path = draft.RuntimePath;
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !CanReadRuntimeFile(path))
                throw new IncompleteSetup(1, "本机服务环境不可用，默认自动准备 Python。" + (string.IsNullOrWhiteSpace(path) ? "" : "\n原路径：" + path), configPath);
            if (draft.RuntimeMode == "python")
            {
                var entry = draft.PythonEntry ?? Path.Combine(draft.PackageRoot, "upilotserver~", "run_upilot_mcp.py");
                if (!CanReadRuntimeFile(entry)) throw new IncompleteSetup(1, "Python 服务入口缺失：" + entry, entry);
                return;
            }
            if (!UPilotServerRuntimeService.SupportsStandaloneOnCurrentPlatform)
                throw new IncompleteSetup(1, "当前平台没有匹配的独立服务，默认自动准备 Python。", path);
            try
            {
                var entry = UPilotServerBundle.ResolveExistingEntry(path, MonotonicProbeBudget.FromUtcDeadline(0, 30000));
                if (!ExistsStrict(entry)) throw new IncompleteSetup(1, "独立服务入口缺失：" + entry, entry);
            }
            catch (Exception ex) when (ex is FileNotFoundException || ex is DirectoryNotFoundException ||
                ex is InvalidDataException || ex is PlatformNotSupportedException ||
                ex is UPilotServerPreparationException preparation && !(preparation.InnerException is UnauthorizedAccessException))
            {
                throw new IncompleteSetup(1, "请检查当前平台的独立服务安装：" + ex.Message, path, ex);
            }
        }

        // Opening resolves a symlink and distinguishes a missing target from a denied read.
        private static bool CanReadRuntimeFile(string path)
        {
            try
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return true;
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }

        internal static void VerifyIntegrations(UPilotSetupConfigurationSelection selection)
        {
            if (string.IsNullOrEmpty(selection.PackageRoot)) throw new InvalidOperationException("无法确认已安装包模板来源。");
            var report = UPilotAgentSetup.SyncAgentIntegrationsAt(selection.ProjectRoot, selection.PackageRoot,
                selection.HttpPort, apply: false, scope: AgentIntegrationScope.All, trigger: "setup-verification");
            if (report.ok && report.status == "current" && report.targets.Count > 0 &&
                report.targets.All(target => target.status == "current")) return;
            var detail = "Agent 规则和 Skill 检查：" + report.status + "\n" + report.error + "\n" +
                string.Join("\n", report.targets.Where(t => t.status != "current").Select(t => t.path + " " + t.error));
            if (report.ok && report.status == "needs_sync") throw new IncompleteSetup(2, detail, selection.ProjectRoot);
            if (report.status == "busy") throw new IntegrationBusyException(report.error);
            throw new IOException(detail);
        }

        internal static void VerifyServiceSelectionAt(UPilotSetupConfigurationSelection selection)
        {
            if (selection == null) throw new ArgumentNullException(nameof(selection));
            var root = UPilotUserSettings.ReadDocument(Path.Combine(selection.ProjectRoot, ".upilot", "config.json"), requireExisting: true);
            VerifyServiceDocument(root, selection.PythonBinding);
            VerifySelectedDocument(root, selection);
        }

        private static void VerifySelectedDocument(XElement root, UPilotSetupConfigurationSelection selection)
        {
            Equal(Text(root, "mcp", "wsHost"), selection.WsHost, "mcp.wsHost");
            Equal(Number(root, "mcp", "wsPort"), selection.WsPort, "mcp.wsPort");
            Equal(Number(root, "mcp", "httpPort"), selection.HttpPort, "mcp.httpPort");
            UPilotPortRegistry.ValidatePorts(selection.WsPort, selection.HttpPort);
            Equal(Text(root, "runtime", "mode"), selection.RuntimeMode, "runtime.mode");
            var runtimeField = selection.RuntimeMode == "exe" ? "serverExePath" : selection.RuntimeMode == "python"
                ? "pythonPath" : throw new InvalidDataException("未知服务运行方式。");
            Equal(RuntimePath(root, selection.RuntimeMode, runtimeField, selection.PythonBinding),
                selection.RuntimePath, "runtime." + runtimeField);
            if (selection.RuntimePath.Length > 0 && !Path.IsPathRooted(selection.RuntimePath))
                throw new IOException("所选服务运行配置必须使用文件的绝对路径：" + selection.RuntimePath);
            if (selection.ServerVersion != null)
                Equal(Text(root, "runtime", "serverVersion"), selection.ServerVersion, "runtime.serverVersion");
        }

        internal static void VerifyServiceAt(string projectRoot, UPilotLocalPythonBinding binding = null)
        {
            var root = UPilotUserSettings.ReadDocument(Path.Combine(projectRoot, ".upilot", "config.json"), requireExisting: true);
            VerifyServiceDocument(root, binding);
        }

        private static string RuntimePath(XElement root, string mode, string field, UPilotLocalPythonBinding binding)
        {
            var group = UPilotUserSettings.FindProperty(root, "runtime");
            var value = group == null ? null : UPilotUserSettings.FindProperty(group, field);
            return UPilotPythonRuntimeSettings.ResolvePath(mode, value?.Value ?? "", binding);
        }

        private static void VerifyServiceDocument(XElement root, UPilotLocalPythonBinding binding)
        {
            ValidateExistingDocument(root);
            var host = Text(root, "mcp", "wsHost");
            if (Uri.CheckHostName(host) == UriHostNameType.Unknown) throw new InvalidDataException("mcp.wsHost 无效。");
            UPilotPortRegistry.ValidatePorts(checked((int)Number(root, "mcp", "wsPort")), checked((int)Number(root, "mcp", "httpPort")));
            var mode = Text(root, "runtime", "mode");
            if (mode != "exe" && mode != "python") throw new InvalidDataException("未知服务运行方式。");
            // Missing materialized bytes are repairable; the configured route itself must be explicit.
            var path = RuntimePath(root, mode, mode == "exe" ? "serverExePath" : "pythonPath", binding);
            if (path.Length > 0 && !Path.IsPathRooted(path)) throw new InvalidDataException("服务运行文件必须使用绝对路径。");
        }

        internal static async Task VerifyAndCommitAsync(UPilotSetupConfigurationSelection selection,
            Func<Task> verifyIntegrations, Action markCompleted)
        {
            selection = selection.Freeze();
            await Task.Run(() => VerifyAt(selection));
            await verifyIntegrations();
            // A concurrent edit during integration verification must not be blessed by this request.
            await Task.Run(() => VerifyAt(selection));
            markCompleted();
        }

        private static UPilotSetupConfigurationSelection ReadDraft(XElement root, string projectRoot, string packageRoot,
            bool sourcePackage, string pythonEntry, UPilotLocalPythonBinding pythonBinding)
        {
            XElement Field(string group, string key)
            {
                var parent = UPilotUserSettings.FindProperty(root, group);
                return parent == null ? null : UPilotUserSettings.FindProperty(parent, key);
            }
            int Port(string name) => Field("mcp", name) is XElement value ? checked((int)UPilotUserSettings.ReadInteger(value, name)) : 0;
            var mode = Field("runtime", "mode")?.Value;
            var approval = Field("safety", "writeAccessApproved");
            return new UPilotSetupConfigurationSelection {
                ProjectRoot = projectRoot, PackageRoot = packageRoot, SourcePackage = sourcePackage, PythonEntry = pythonEntry,
                WsHost = Field("mcp", "wsHost")?.Value, WsPort = Port("wsPort"), HttpPort = Port("httpPort"),
                RuntimeMode = mode, RuntimePath = RuntimePath(root, mode, mode == "exe" ? "serverExePath" : "pythonPath", pythonBinding),
                PythonBinding = pythonBinding,
                ServerVersion = Field("runtime", "serverVersion")?.Value,
                EnabledAgentClients = UPilotAgentSetup.DefaultSetupClients(),
                ProjectWriteAccessApproved = approval == null ? (bool?)null : Boolean(approval, "safety.writeAccessApproved")
            };
        }

        internal sealed class IncompleteSetup : IOException
        {
            internal IncompleteSetup(int step, string message, string path, Exception cause = null) : base(message, cause)
            { Step = step; Path = path; }
            internal int Step { get; }
            internal string Path { get; }
        }

        internal static string[] NormalizeClients(IEnumerable<string> clients) => UPilotAgentSetup.NormalizeAgentClientIds(clients);

        private static void ValidateExistingDocument(XElement root)
        {
            var schema = UPilotUserSettings.FindProperty(root, "schemaVersion");
            if (schema != null)
            {
                var version = UPilotUserSettings.ReadInteger(schema, "schemaVersion");
                if (version < 1 || version > 2) throw new InvalidDataException("不支持的项目配置 schemaVersion。");
            }
            // A partial document is existing configuration, but explicit malformed fields are errors.
            foreach (var section in new[] { "mcp", "runtime", "agents", "safety" })
            {
                var value = UPilotUserSettings.FindProperty(root, section);
                if (value != null && (string)value.Attribute("type") != "object")
                    throw new InvalidDataException("项目配置组必须是对象：" + section);
            }
            var mcp = UPilotUserSettings.FindProperty(root, "mcp");
            if (mcp != null)
            {
                foreach (var key in new[] { "wsHost", "httpHost" })
                {
                    var value = UPilotUserSettings.FindProperty(mcp, key);
                    if (value != null && Uri.CheckHostName(String(value, "mcp." + key)) == UriHostNameType.Unknown)
                        throw new InvalidDataException("主机地址无效：mcp." + key);
                }
                foreach (var key in new[] { "wsPort", "httpPort" })
                {
                    var value = UPilotUserSettings.FindProperty(mcp, key);
                    if (value != null)
                    {
                        var port = UPilotUserSettings.ReadInteger(value, "mcp." + key);
                        if (port < 1 || port > 65535) throw new InvalidDataException("端口无效：mcp." + key);
                    }
                }
                var ws = UPilotUserSettings.FindProperty(mcp, "wsPort");
                var http = UPilotUserSettings.FindProperty(mcp, "httpPort");
                if (ws != null && http != null && UPilotUserSettings.ReadInteger(ws, "wsPort") == UPilotUserSettings.ReadInteger(http, "httpPort"))
                    throw new InvalidDataException("HTTP/WS 必须使用不同端口。");
            }
            var runtime = UPilotUserSettings.FindProperty(root, "runtime");
            if (runtime != null)
                foreach (var name in new[] { "mode", "pythonPath", "serverExePath", "serverVersion" })
                {
                    var value = UPilotUserSettings.FindProperty(runtime, name);
                    if (value == null) continue;
                    var text = String(value, "runtime." + name);
                    if (name == "mode" && text != "python" && text != "exe") throw new InvalidDataException("未知服务运行方式。");
                }
            var agents = UPilotUserSettings.FindProperty(root, "agents");
            if (agents != null)
            {
                var initialized = UPilotUserSettings.FindProperty(agents, "selectionInitialized");
                if (initialized != null) Boolean(initialized, "agents.selectionInitialized");
                var clients = UPilotUserSettings.FindProperty(agents, "enabledClients");
                if (clients != null)
                {
                    if ((string)clients.Attribute("type") != "array") throw new InvalidDataException("agents.enabledClients 必须是数组。");
                    foreach (var client in clients.Elements()) String(client, "agents.enabledClients");
                }
            }
            var safety = UPilotUserSettings.FindProperty(root, "safety");
            var approval = safety == null ? null : UPilotUserSettings.FindProperty(safety, "writeAccessApproved");
            if (approval != null) Boolean(approval, "safety.writeAccessApproved");
        }

        internal static bool ExistsStrict(string path)
        {
            try
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.Directory) != 0) throw new IOException("期望文件，但实际为目录：" + path);
                return true;
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException)
            {
                var parent = Path.GetDirectoryName(Path.GetFullPath(path));
                while (!string.IsNullOrEmpty(parent))
                {
                    if (File.Exists(parent)) throw;
                    parent = Path.GetDirectoryName(parent);
                }
                return false;
            }
        }

        internal static string ClientPath(string projectRoot, string client)
        {
            switch (client)
            {
                case "codex": return Path.Combine(projectRoot, ".codex", "config.toml");
                case "claude-code": return Path.Combine(projectRoot, ".mcp.json");
                case "cursor": return Path.Combine(projectRoot, ".cursor", "mcp.json");
                case "opencode":
                    var json = Path.Combine(projectRoot, "opencode.json");
                    return ExistsStrict(json) || !ExistsStrict(Path.Combine(projectRoot, "opencode.jsonc"))
                        ? json : Path.Combine(projectRoot, "opencode.jsonc");
                default: throw new ArgumentException("未知 Agent 客户端：" + client);
            }
        }

        internal static AgentMcpConfigStatus ReadRegistration(string path, string id, string name, int httpPort)
        {
            if (!ExistsStrict(path)) return new AgentMcpConfigStatus(name, path, false, false, false);
            var missing = new AgentMcpConfigStatus(name, path, true, false, false);
            var expected = UPilotAgentSetup.GetMcpUrl(httpPort);
            string url;
            var issues = new List<string>();
            if (id == "codex")
            {
                var text = File.ReadAllText(path);
                var section = CodexSection(text, path);
                if (!section.Success) return missing;
                var keys = Regex.Matches(section.Value, @"(?m)^[ \t]*url\b");
                var urls = Regex.Matches(section.Value,
                    @"(?m)^[ \t]*url[ \t]*=[ \t]*(?:""([^""\r\n]*)""|'([^'\r\n]*)')[ \t]*(?:#.*)?\r?$");
                if (urls.Count > 1 || keys.Count != urls.Count)
                    throw new InvalidDataException("Codex UPilot URL 不完整或重复：" + path);
                url = urls.Count == 0 ? "" : urls[0].Groups[1].Success ? urls[0].Groups[1].Value : urls[0].Groups[2].Value;
            }
            else
            {
                var root = ReadClientDocument(path, id);
                var group = UPilotUserSettings.FindProperty(root, id == "opencode" ? "mcp" : "mcpServers");
                if (group == null) return missing;
                if ((string)group.Attribute("type") != "object") throw new InvalidDataException("MCP 配置必须是对象：" + path);
                var entry = UPilotUserSettings.FindProperty(group, "upilot");
                if (entry == null) return missing;
                if ((string)entry.Attribute("type") != "object") throw new InvalidDataException("UPilot 配置必须是对象：" + path);
                XElement Field(string key) => UPilotUserSettings.FindProperty(entry, key);
                string Value(string key) => Field(key) is XElement field ? String(field, "upilot." + key) : "";
                url = Value("url");
                if (id == "claude-code" && Value("type") != "http") issues.Add("连接类型需设为 http");
                if (id == "opencode")
                {
                    if (Value("type") != "remote") issues.Add("连接类型需设为 remote");
                    if (Field("enabled") == null || !Boolean(Field("enabled"), "upilot.enabled")) issues.Add("需开启 UPilot 连接");
                    if (Field("timeout") == null || UPilotUserSettings.ReadInteger(Field("timeout"), "upilot.timeout") < UPilotAgentSetup.SetupOpenCodeTimeoutMs)
                        issues.Add($"工具发现超时需至少为 {UPilotAgentSetup.SetupOpenCodeTimeoutMs} ms");
                }
            }
            return new AgentMcpConfigStatus(name, path, true, true, url == expected,
                configuredUrl: url, configurationIssue: string.Join("；", issues));
        }

        internal static Match CodexSection(string text, string path)
        {
            // Use the same boundaries for inspection and replacement. Never append a second
            // registration when the existing header cannot be parsed safely.
            var headers = Regex.Matches(text, @"(?m)^[ \t]*\[[ \t]*mcp_servers\.upilot(?![\w.-])");
            var section = Regex.Match(text,
                @"(?ms)^[ \t]*\[[ \t]*mcp_servers\.upilot[ \t]*\][ \t]*(?:#[^\r\n]*)?\r?(?:\n|\z).*?(?=^[ \t]*\[|\z)");
            if (headers.Count != (section.Success ? 1 : 0))
                throw new InvalidDataException("Codex UPilot 配置节不完整或重复：" + path);
            return section;
        }

        private static XElement ReadClientDocument(string path, string client)
        {
            if (client != "opencode" || !path.EndsWith(".jsonc", StringComparison.OrdinalIgnoreCase))
                return UPilotUserSettings.ReadDocument(path, requireExisting: true);
            // Reuse the package's JSONC scanner; it preserves string contents and removes only comments.
            return UPilotAgentSetup.ReadSetupJsoncDocument(path);
        }

        private static XElement Required(XElement parent, string name) =>
            UPilotUserSettings.FindProperty(parent, name) ?? throw new InvalidDataException("配置缺少字段：" + name);
        private static XElement Object(XElement parent, string name)
        { var value = Required(parent, name); if ((string)value.Attribute("type") != "object") throw new InvalidDataException("配置组类型错误：" + name); return value; }
        private static string String(XElement item, string name)
        { if ((string)item.Attribute("type") != "string") throw new InvalidDataException("配置字段必须是字符串：" + name); return item.Value; }
        private static bool Boolean(XElement item, string name)
        { if ((string)item.Attribute("type") != "boolean" || !bool.TryParse(item.Value, out var value)) throw new InvalidDataException("配置字段必须是布尔值：" + name); return value; }
        private static string Text(XElement root, string group, string field) => String(Required(Object(root, group), field), group + "." + field);
        private static long Number(XElement root, string group, string field) => UPilotUserSettings.ReadInteger(Required(Object(root, group), field), group + "." + field);
        private static void Equal<T>(T actual, T expected, string field)
        { if (!EqualityComparer<T>.Default.Equals(actual, expected)) throw new IOException("项目设置回读不匹配：" + field); }
    }

    internal sealed class UPilotSetupConfigurationException : IOException
    {
        internal UPilotSetupConfigurationException(string[] paths, Exception cause)
            : base("无法确认当前项目已有配置；请先检查配置文件。", cause) { EvidencePaths = paths; }
        internal string[] EvidencePaths { get; }
    }

    public static partial class UPilotAgentSetup
    {
        internal static int SetupOpenCodeTimeoutMs => OpenCodeMcpTimeoutMs;
        internal static XElement ReadSetupJsoncDocument(string path)
        {
            var json = MaskJsonComments(File.ReadAllText(path));
            using var reader = System.Runtime.Serialization.Json.JsonReaderWriterFactory.CreateJsonReader(
                System.Text.Encoding.UTF8.GetBytes(json), System.Xml.XmlDictionaryReaderQuotas.Max);
            var document = XElement.Load(reader);
            while (reader.Read())
                if (reader.NodeType != System.Xml.XmlNodeType.Whitespace && reader.NodeType != System.Xml.XmlNodeType.SignificantWhitespace)
                    throw new InvalidDataException("配置必须只有一个 JSON 对象：" + path);
            if ((string)document.Attribute("type") != "object") throw new InvalidDataException("配置必须是 JSON 对象：" + path);
            return document;
        }
    }
}
