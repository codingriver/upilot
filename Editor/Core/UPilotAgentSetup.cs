// -----------------------------------------------------------------------
// upilot Editor — Agent discovery and MCP client setup helpers.
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    public readonly struct AgentMcpConfigStatus
    {
        public AgentMcpConfigStatus(
            string clientName,
            string configPath,
            bool fileExists,
            bool hasUPilotEntry,
            bool usesCurrentUrl,
            string errorMessage = "",
            string configuredUrl = "",
            string configurationIssue = "",
            bool isEnabled = true,
            bool selectionInitialized = true)
        {
            ClientName = clientName;
            ConfigPath = configPath;
            FileExists = fileExists;
            HasUPilotEntry = hasUPilotEntry;
            UsesCurrentUrl = usesCurrentUrl;
            ErrorMessage = errorMessage ?? "";
            ConfiguredUrl = configuredUrl ?? "";
            ConfigurationIssue = configurationIssue ?? "";
            // Retain the public constructor for callers from earlier packages.
            IsEnabled = true;
            SelectionInitialized = selectionInitialized;
        }

        public string ClientName { get; }
        public string ConfigPath { get; }
        public bool FileExists { get; }
        public bool HasUPilotEntry { get; }
        public bool UsesCurrentUrl { get; }
        public string ErrorMessage { get; }
        public string ConfiguredUrl { get; }
        public string ConfigurationIssue { get; }
        public bool IsEnabled { get; }
        public bool SelectionInitialized { get; }
        public bool IsConfigured => FileExists && HasUPilotEntry && UsesCurrentUrl &&
                                    string.IsNullOrEmpty(ErrorMessage) &&
                                    string.IsNullOrEmpty(ConfigurationIssue);
        public bool IsSatisfied => IsConfigured;
        public string StateText => !string.IsNullOrEmpty(ErrorMessage) ? "配置失败" : IsConfigured ? "已配置" : "待更新";
    }

    public enum AgentRuleConfigState
    {
        Missing,
        Current,
        UpdateAvailable,
        Customized,
        Error,
    }

    public readonly struct AgentRuleConfigStatus
    {
        public AgentRuleConfigStatus(
            string clientName,
            string configPath,
            AgentRuleConfigState state,
            string errorMessage = "",
            string[] configPaths = null,
            int installedVersion = 0,
            int targetVersion = 0,
            string sourcePath = "",
            string contentHash = "",
            string expectedHash = "",
            string[] issuePaths = null)
        {
            ClientName = clientName;
            ConfigPath = configPath;
            State = state;
            ErrorMessage = errorMessage ?? "";
            ConfigPaths = configPaths ?? (string.IsNullOrEmpty(configPath) ? Array.Empty<string>() : new[] { configPath });
            InstalledVersion = installedVersion;
            TargetVersion = targetVersion;
            SourcePath = sourcePath ?? "";
            ContentHash = contentHash ?? "";
            ExpectedHash = expectedHash ?? "";
            IssuePaths = issuePaths ??
                         (state == AgentRuleConfigState.Current
                             ? Array.Empty<string>()
                             : ConfigPaths);
        }

        public string ClientName { get; }
        public string ConfigPath { get; }
        public AgentRuleConfigState State { get; }
        public string ErrorMessage { get; }
        public string[] ConfigPaths { get; }
        public int InstalledVersion { get; }
        public int TargetVersion { get; }
        public string SourcePath { get; }
        public string ContentHash { get; }
        public string ExpectedHash { get; }
        public string[] IssuePaths { get; }
        public bool IsCurrent => State == AgentRuleConfigState.Current;
        public bool HasLocalCustomization => State == AgentRuleConfigState.Customized;

        public string StateText
        {
            get
            {
                if (State == AgentRuleConfigState.Error) return "读取失败";
                if (State == AgentRuleConfigState.Missing)
                    return "未同步";
                if (State == AgentRuleConfigState.UpdateAvailable) return "有新版本";
                if (State == AgentRuleConfigState.Customized)
                    return "检测到本地修改";
                return "已同步";
            }
        }
    }

    public enum AgentSkillConfigState
    {
        NotProvided,
        Missing,
        Current,
        UpdateAvailable,
        Customized,
        Conflict,
        Error,
    }

    public readonly struct AgentSkillConfigStatus
    {
        public AgentSkillConfigStatus(
            string clientName,
            string configPath,
            AgentSkillConfigState state,
            string errorMessage = "",
            string sourcePath = "",
            int installedVersion = 0,
            int targetVersion = 0,
            string recordedHash = "",
            string contentHash = "",
            string applicabilityExplanation = "",
            string skillRootPath = "",
            int installedSkillCount = 0,
            string[] installedSkillNames = null,
            int upilotSkillCount = 0,
            string[] capabilityLabels = null,
            int associatedToolCount = 0,
            string[] primaryToolNames = null,
            string[] skillRootPaths = null,
            string[] duplicateSkillPaths = null,
            string skillConflictSummary = "")
        {
            ClientName = clientName;
            ConfigPath = configPath ?? "";
            State = state;
            ErrorMessage = errorMessage ?? "";
            SourcePath = sourcePath ?? "";
            InstalledVersion = installedVersion;
            TargetVersion = targetVersion;
            RecordedHash = recordedHash ?? "";
            ContentHash = contentHash ?? "";
            ApplicabilityExplanation = applicabilityExplanation ?? "";
            SkillRootPath = skillRootPath ?? "";
            InstalledSkillCount = installedSkillCount;
            InstalledSkillNames = installedSkillNames ?? Array.Empty<string>();
            UpilotSkillCount = upilotSkillCount;
            CapabilityLabels = capabilityLabels ?? Array.Empty<string>();
            AssociatedToolCount = associatedToolCount;
            PrimaryToolNames = primaryToolNames ?? Array.Empty<string>();
            SkillRootPaths = skillRootPaths ??
                             (string.IsNullOrEmpty(SkillRootPath)
                                 ? Array.Empty<string>()
                                 : new[] { SkillRootPath });
            DuplicateSkillPaths = duplicateSkillPaths ?? Array.Empty<string>();
            SkillConflictSummary = skillConflictSummary ?? "";
        }

        public string ClientName { get; }
        public string ConfigPath { get; }
        public AgentSkillConfigState State { get; }
        public string ErrorMessage { get; }
        public string SourcePath { get; }
        public int InstalledVersion { get; }
        public int TargetVersion { get; }
        public string RecordedHash { get; }
        public string ContentHash { get; }
        public string ApplicabilityExplanation { get; }
        public string SkillRootPath { get; }
        public string[] SkillRootPaths { get; }
        public int InstalledSkillCount { get; }
        public string[] InstalledSkillNames { get; }
        public int UpilotSkillCount { get; }
        public string[] CapabilityLabels { get; }
        public int AssociatedToolCount { get; }
        public string[] PrimaryToolNames { get; }
        public string[] DuplicateSkillPaths { get; }
        public string SkillConflictSummary { get; }
        public bool HasSkillConflict => State == AgentSkillConfigState.Conflict;
        public bool IsApplicable => State != AgentSkillConfigState.NotProvided;
        public bool IsCurrent => State == AgentSkillConfigState.Current;
        public bool IsSatisfied => State == AgentSkillConfigState.Current || State == AgentSkillConfigState.NotProvided;
        public bool HasLocalCustomization => State == AgentSkillConfigState.Customized ||
                                             State == AgentSkillConfigState.Conflict;

        public string StateText
        {
            get
            {
                if (State == AgentSkillConfigState.NotProvided) return "当前未提供";
                if (State == AgentSkillConfigState.Error) return "读取失败";
                if (State == AgentSkillConfigState.Missing) return "未安装";
                if (State == AgentSkillConfigState.UpdateAvailable) return "有新版本";
                if (State == AgentSkillConfigState.Customized) return "检测到本地修改";
                if (State == AgentSkillConfigState.Conflict) return "发现冲突";
                return "已安装";
            }
        }
    }

    public static partial class UPilotAgentSetup
    {
        private const string PackageName = "io.github.codingriver.upilot";
        private const string SkillName = "upilot-mcp";
        private const string TemplateManifestFileName = "template-manifest.json";
        private const string AutoSetupKeyPrefix = "CodingRiver.UPilot.AgentSetup.AutoRulesWritten.";
        private const int OpenCodeMcpTimeoutMs = 30000;
        private const string SkillInstallMetadataFileName = ".upilot-install.json";
        private const string AgentIntegrationBackupDirectory = "agent-integrations";
        private const string ManagedBlockStart = "<!-- upilot:start -->";
        private const string ManagedBlockEnd = "<!-- upilot:end -->";
        private static readonly Regex TemplateTokenPattern = new Regex(
            "\\{\\{\\s*([A-Za-z][A-Za-z0-9]*)\\s*\\}\\}",
            RegexOptions.Compiled);
        private static readonly HashSet<string> AllowedTemplateTokens = new HashSet<string>(StringComparer.Ordinal)
        {
            "rulesVersion",
            "skillPackVersion",
            "upilotPackageVersion",
            "projectPath",
            "parentAgentRulesPath",
            "mcpUrl",
            "healthUrl",
            "generatedAt",
        };

        [Serializable]
        private sealed class TemplateManifestFiles
        {
            public string agentRules;
            public string skill;
            public string openai;
        }

        [Serializable]
        private sealed class TemplateManifest
        {
            public int schemaVersion;
            public int agentRulesVersion;
            public int skillPackVersion;
            public int defaultHttpPort;
            public TemplateManifestFiles templates;
            public SkillManifestEntry[] skills;
            public string[] legacySkillNames;
        }

        [Serializable]
        private sealed class SkillManifestEntry
        {
            public string name, directory;
            public SharedSkillFile[] sharedFiles;
        }

        [Serializable]
        private sealed class SharedSkillFile
        {
            public string source, target;
        }

        [Serializable]
        private sealed class SkillInstallRenderContext
        {
            public string projectPath;
            public string mcpUrl;
            public string healthUrl;
            public string upilotPackageVersion;
        }

        [Serializable]
        private sealed class SkillInstallMetadata
        {
            public int schemaVersion;
            public int templateVersion;
            public string skillName;
            public string templateSha256;
            public string contentSha256;
            public SkillInstallRenderContext renderContext;
            public string renderedAt;
        }

        [Serializable]
        private sealed class AgentIntegrationBackupManifest
        {
            public int schemaVersion = 1;
            public string trigger;
            public string reason;
            public string originalTargetPath;
            public string originalContentSha256;
            public int agentRulesVersion;
            public int skillPackVersion;
            public string backedUpAt;
            public int fileCount;
            public long totalBytes;
        }

        private static int AgentRulesTemplateVersion => LoadTemplateManifest().agentRulesVersion;
        private static int SkillInstallTemplateVersion => LoadTemplateManifest().skillPackVersion;
        private static readonly string[] SupportedAgentClientIds =
        {
            "codex",
            "claude-code",
            "cursor",
            "opencode",
        };

        internal static string[] DefaultSetupClients() => (string[])SupportedAgentClientIds.Clone();

        public static string McpUrl => GetMcpUrl(UPilotBridge.Instance.HttpPort);
        public static string HealthUrl => GetHealthUrl(UPilotBridge.Instance.HttpPort);

        public static string GetMcpUrl(int httpPort) => $"http://127.0.0.1:{httpPort}/mcp";
        public static string GetHealthUrl(int httpPort) => $"http://127.0.0.1:{httpPort}/health";

        public static AgentMcpConfigStatus[] GetMcpConfigStatuses() =>
            InspectRegistrations(GetProjectRoot(), UPilotBridge.Instance.HttpPort);

        internal static AgentMcpConfigStatus[] InspectRegistrations(string root, int port) =>
            SupportedAgentClientIds.Select(id => ProcessRegistration(root, port, id, false, null)).ToArray();

        internal static AgentMcpConfigStatus[] SyncSetupClients(UPilotSetupConfigurationSelection selection)
        {
            if (selection.HttpPort != UPilotBridge.Instance.HttpPort)
                throw new IOException("项目 MCP 地址已变化，请重新检查配置。");
            return SyncRegistrations(selection.ProjectRoot, selection.HttpPort);
        }

        internal static AgentMcpConfigStatus[] SyncProjectClients() =>
            SyncRegistrations(GetProjectRoot(), UPilotBridge.Instance.HttpPort);

        private static AgentMcpConfigStatus[] SyncRegistrations(string root, int port, StringBuilder changes = null)
        {
            var details = changes ?? new StringBuilder();
            var before = details.Length;
            var statuses = SupportedAgentClientIds.Select(id => ProcessRegistration(root, port, id, true, details)).ToArray();
            if (details.Length != before) PublishAgentIntegrationsChanged(root);
            return statuses;
        }

        internal static string RegistrationSummary(AgentMcpConfigStatus[] statuses)
        {
            var count = statuses.Count(status => status.IsConfigured);
            if (count == SupportedAgentClientIds.Length) return "全部 Agent 配置已完成";
            var failed = statuses.Where(status => !string.IsNullOrEmpty(status.ErrorMessage)).Select(status => status.ClientName).ToArray();
            return $"Agent 配置完成 {count}/{SupportedAgentClientIds.Length}" +
                (failed.Length == 0 ? "" : "，配置失败：" + string.Join("、", failed));
        }

        // Path selection, strict parsing, publication and readback all belong to one client.
        private static AgentMcpConfigStatus ProcessRegistration(string root, int port, string id, bool apply, StringBuilder details)
        {
            var name = id switch {
                "codex" => "Codex", "claude-code" => "Claude Code", "cursor" => "Cursor", "opencode" => "OpenCode",
                _ => throw new ArgumentException("未知 Agent 客户端：" + id)
            };
            var path = root;
            try
            {
                path = UPilotSetupConfiguration.ClientPath(root, id);
                ValidateIntegrationPath(root, path);
                var status = UPilotSetupConfiguration.ReadRegistration(path, id, name, port);
                if (!apply || status.IsConfigured) return status;

                var written = WriteAgentMcpConfigAt(name, path);
                var saved = UPilotSetupConfiguration.ReadRegistration(path, id, name, port);
                if (!saved.IsConfigured)
                    throw new IOException("MCP 配置写入后验证失败。" + saved.ConfigurationIssue);
                AppendRefreshResult(details, name + " MCP 配置：" + written);
                return saved;
            }
            catch (Exception ex)
            {
                var message = $"{name} MCP 配置失败：{path}";
                Logger.ReportFailure("AGENTS", "[UPilot] " + message, ex);
                if (apply) AppendRefreshResult(details, message);
                return new AgentMcpConfigStatus(name, path, File.Exists(path), false, false, ex.Message);
            }
        }

        internal static string[] NormalizeAgentClientIds(IEnumerable<string> clientNamesOrIds)
        {
            var selected = new HashSet<string>(StringComparer.Ordinal);
            foreach (var value in clientNamesOrIds ?? Array.Empty<string>())
            {
                var id = GetAgentClientId(value);
                if (!string.IsNullOrEmpty(id))
                    selected.Add(id);
            }

            return SupportedAgentClientIds.Where(selected.Contains).ToArray();
        }

        public static void SetEnabledAgentClients(IEnumerable<string> clientNamesOrIds)
        {
            UPilotProjectConfig.RequireValid();
            var config = UPilotProjectConfig.Current;
            if (config.agents?.selectionInitialized == true && config.agents.enabledClients != null &&
                config.agents.enabledClients.SequenceEqual(SupportedAgentClientIds)) return;
            config.agents ??= new UPilotAgentsConfig();
            config.agents.selectionInitialized = true;
            config.agents.enabledClients = DefaultSetupClients();
            UPilotProjectConfig.Save(config);
        }

        public static void SetAgentEnabled(string clientNameOrId, bool enabled)
        {
            var id = GetAgentClientId(clientNameOrId);
            if (string.IsNullOrEmpty(id))
                throw new ArgumentException($"Unsupported Agent client: {clientNameOrId}", nameof(clientNameOrId));

            // Compatibility entry point. Legacy choices no longer restrict project registrations.
            SetEnabledAgentClients(DefaultSetupClients());
        }

        public static string GetAgentClientId(string clientNameOrId)
        {
            switch ((clientNameOrId ?? "").Trim().ToLowerInvariant())
            {
                case "codex": return "codex";
                case "claude":
                case "claude code":
                case "claude-code": return "claude-code";
                case "cursor": return "cursor";
                case "opencode":
                case "open code": return "opencode";
                default: return "";
            }
        }

        public static AgentRuleConfigStatus[] GetRuleConfigStatuses()
            => new ConfigurationInspection(CaptureConfigurationInspectionInput()).InspectRules();

        public static AgentSkillConfigStatus[] GetSkillConfigStatuses()
        {
            var inspection = new ConfigurationInspection(CaptureConfigurationInspectionInput());
            return new[]
            {
                InspectSkillConfig(inspection, "Codex"),
                InspectSkillConfig(inspection, "Claude Code"),
                InspectSkillConfig(inspection, "Cursor"),
                InspectSkillConfig(inspection, "OpenCode"),
            };
        }

        public static void MenuWriteAgentRules()
        {
            var result = WriteAgentRules(overwriteExisting: false);
            ReportResult("Agent rules", result);
        }

        public static void MenuWriteCodexMcpConfig()
        {
            var result = WriteCodexMcpConfig();
            Logger.Log("AGENTS", "[UPilot] Codex MCP config:\n" + result);
        }

        public static void MenuWriteClaudeCodeMcpConfig()
        {
            var result = WriteClaudeCodeMcpConfig();
            Logger.Log("AGENTS", "[UPilot] Claude Code MCP config:\n" + result);
        }

        public static void MenuWriteCursorMcpConfig()
        {
            var result = WriteCursorMcpConfig();
            Logger.Log("AGENTS", "[UPilot] Cursor MCP config:\n" + result);
        }

        public static void MenuWriteOpenCodeMcpConfig()
        {
            var result = WriteOpenCodeMcpConfig();
            Logger.Log("AGENTS", "[UPilot] OpenCode MCP config:\n" + result);
        }

        public static string WriteAgentRules(bool overwriteExisting)
        {
            return IntegrationSummary(SyncAgentIntegrations(true, AgentIntegrationScope.All, "setup"));
        }

        public static string WriteCodexMcpConfig() => WriteAgentMcpConfig("Codex");
        public static string WriteClaudeCodeMcpConfig() => WriteAgentMcpConfig("Claude Code");
        public static string WriteCursorMcpConfig() => WriteAgentMcpConfig("Cursor");
        public static string WriteOpenCodeMcpConfig() => WriteAgentMcpConfig("OpenCode");

        private static string WriteAgentMcpConfigAt(string clientName, string path)
            => clientName switch
            {
                "Codex" => WriteTomlMcpConfig(path),
                "Claude Code" => WriteJsonMcpConfig(path, includeType: true),
                "Cursor" => WriteJsonMcpConfig(path, includeType: false),
                "OpenCode" => WriteOpenCodeJsonMcpConfig(path),
                _ => throw new ArgumentException("Unsupported Agent: " + clientName, nameof(clientName)),
            };

        public static string WriteAgentMcpConfig(string clientName) => WriteRegistration(GetProjectRoot(), clientName);

        internal static string WriteRegistration(string root, string clientName)
        {
            var id = GetAgentClientId(clientName);
            if (id.Length == 0) return "Unsupported Agent: " + clientName;
            var details = new StringBuilder();
            var status = ProcessRegistration(root, UPilotBridge.Instance.HttpPort, id, true, details);
            if (details.Length > 0) PublishAgentIntegrationsChanged(root);
            if (!status.IsConfigured) throw new IOException(details + " " + status.ErrorMessage);
            return details.Length == 0 ? "No changes needed." : details.ToString();
        }

        public static string UpdateAgentRules(string clientName)
        {
            if (!SupportedAgentClientIds.Contains(GetAgentClientId(clientName)))
                return "Unsupported Agent: " + clientName;

            return UpdateAllAgentRules();
        }

        public static string UpdateAgentRules(string clientName, bool forceSkillOverwrite)
        {
            if (!SupportedAgentClientIds.Contains(GetAgentClientId(clientName)))
                return "Unsupported Agent: " + clientName;
            return IntegrationSummary(SyncAgentIntegrations(true, AgentIntegrationScope.All, "update-client"));
        }

        public static string UpdateAgentSkill(string clientName, bool forceOverwrite)
        {
            if (!SupportedAgentClientIds.Contains(GetAgentClientId(clientName)))
                return "Unsupported Agent: " + clientName;

            var result = IntegrationSummary(SyncAgentIntegrations(true, AgentIntegrationScope.Skills, "update-skills"));
            MarkAgentRulesHandledForCurrentProject();
            return result;
        }

        public static string UpdateAllAgentRules()
        {
            var result = IntegrationSummary(SyncAgentIntegrations(true, AgentIntegrationScope.Rules, "update-rules"));
            MarkAgentRulesHandledForCurrentProject();
            return result;
        }

        public static string UpdateAllAgentRules(bool forceCodexSkillOverwrite)
        {
            return IntegrationSummary(SyncAgentIntegrations(true, AgentIntegrationScope.All, "update-all"));
        }

        public static string UpdateAllAgentSkills(bool forceCustomizedSkillOverwrite)
        {
            var result = IntegrationSummary(SyncAgentIntegrations(true, AgentIntegrationScope.Skills, "update-skills"));
            MarkAgentRulesHandledForCurrentProject();
            return result;
        }

        internal static string RefreshManagedConfigurationAfterPackageUpdate()
            => SyncManagedAgentConfiguration("package-update");

        private static string SyncManagedAgentConfiguration(string trigger)
        {
            UPilotProjectConfig.RequireValid();
            var result = new StringBuilder();
            try
            {
                var integrations = SyncAgentIntegrations(true, AgentIntegrationScope.All, trigger);
                if (!integrations.ok || integrations.changed)
                    AppendRefreshResult(result, IntegrationSummary(integrations));
            }
            catch (Exception ex)
            {
                Logger.ReportFailure("AGENTS", "[UPilot] 自动刷新 Agent 规则和 Skill 失败。", ex);
                result.Append("刷新 Agent 规则和 Skill 失败：").Append(ex.Message);
            }

            SyncRegistrations(GetProjectRoot(), UPilotBridge.Instance.HttpPort, result);
            MarkAgentRulesHandledForCurrentProject();
            return result.Length == 0 ? "No changes needed." : result.ToString();
        }

        public static void MarkAgentRulesHandledForCurrentProject()
        {
            EditorPrefs.SetBool(GetAgentRulesSetupKey(), true);
        }

        private static void AppendRefreshResult(StringBuilder target, string value)
        {
            if (string.IsNullOrWhiteSpace(value) ||
                string.Equals(value, "No changes needed.", StringComparison.Ordinal))
                return;
            if (target.Length > 0)
                target.AppendLine();
            target.Append(value.Trim());
        }

        private static AgentRuleConfigStatus CreateRuleStatus(
            string clientName,
            string[] paths,
            AgentRuleConfigState[] states,
            string versionPath,
            string[] expectedContents,
            int targetVersion,
            string sourcePath)
        {
            var state = AgentRuleConfigState.Current;
            var issuePaths = new List<string>();
            for (var i = 0; i < states.Length; i++)
            {
                var candidate = states[i];
                if (candidate != AgentRuleConfigState.Current && i < paths.Length)
                    issuePaths.Add(paths[i]);
                if (candidate == AgentRuleConfigState.Missing)
                {
                    state = AgentRuleConfigState.Missing;
                    continue;
                }

                if (candidate != AgentRuleConfigState.Current && state != AgentRuleConfigState.Missing)
                    state = AgentRuleConfigState.UpdateAvailable;
            }

            return new AgentRuleConfigStatus(
                clientName,
                paths.Length > 0 ? paths[0] : "",
                state,
                configPaths: paths,
                installedVersion: ReadManagedRuleVersion(versionPath),
                targetVersion: targetVersion,
                sourcePath: sourcePath,
                contentHash: ComputeFilesHash(paths),
                expectedHash: ComputeTextHash(BuildExpectedManagedContent(expectedContents)),
                issuePaths: issuePaths.ToArray());
        }

        private static AgentSkillConfigStatus InspectSkillConfig(ConfigurationInspection inspection, string clientName)
        {
            var projectRoot = inspection.Input.ProjectRoot;
            var target = GetAgentSkillInstallPath(projectRoot, clientName);
            var roots = GetAgentSkillDiscoveryRoots(projectRoot, clientName);
            var source = inspection.Source;
            var explanation = GetAgentSkillApplicabilityExplanation(clientName);

            try
            {
                var manifest = inspection.Manifest;
                var inventory = InspectSkillInventory(roots, target, manifest, inspection);
                var expectedTemplateHash = inspection.TemplateHash;
                var state = AgentSkillConfigState.Current;
                var installedVersions = new List<int>();
                var contentHashes = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                var recordedHashes = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                foreach (var entry in manifest.skills)
                {
                    var path = Path.Combine(GetPrimaryAgentSkillRoot(projectRoot, clientName), entry.name);
                    ValidateIntegrationPath(projectRoot, path);
                    inspection.ValidateTree(path);
                    if (!Directory.Exists(path))
                    { state = AgentSkillConfigState.Missing; continue; }
                    var actual = inspection.InstallHash(path);
                    contentHashes[entry.name] = Encoding.UTF8.GetBytes(actual);
                    if (!TryLoadSkillInstallMetadata(path, out var metadata) ||
                        !string.Equals(metadata.contentSha256, actual, StringComparison.OrdinalIgnoreCase))
                    {
                        if (state != AgentSkillConfigState.Missing) state = AgentSkillConfigState.Customized;
                        continue;
                    }
                    installedVersions.Add(metadata.templateVersion);
                    recordedHashes[entry.name] = Encoding.UTF8.GetBytes(metadata.contentSha256);
                    var expected = inspection.ExpectedHash(entry);
                    if ((metadata.skillName != entry.name || !IsCurrentSkillInstall(metadata, expected, expectedTemplateHash, inspection)) &&
                        state == AgentSkillConfigState.Current)
                        state = AgentSkillConfigState.UpdateAvailable;
                }
                if (state == AgentSkillConfigState.Current && manifest.legacySkillNames.Any(name =>
                    Directory.Exists(Path.Combine(GetPrimaryAgentSkillRoot(projectRoot, clientName), name))))
                    state = AgentSkillConfigState.UpdateAvailable;
                if (inventory.HasUpilotSkillConflict)
                    state = AgentSkillConfigState.Conflict;
                Logger.CloseDiagnostics("skill-inspection|" + projectRoot + "|" + clientName);
                return CreateSkillStatus(
                    clientName,
                    target,
                    state,
                    inventory,
                    sourcePath: source,
                    installedVersion: installedVersions.Count == manifest.skills.Length ? installedVersions.Min() : 0,
                    targetVersion: manifest.skillPackVersion,
                    recordedHash: HashIntegrationFiles(recordedHashes),
                    contentHash: HashIntegrationFiles(contentHashes),
                    applicabilityExplanation: explanation);
            }
            catch (Exception ex)
            {
                Logger.ReportFailure("AGENTS", "Skill installation inspection failed: project=" + projectRoot +
                    "; client=" + clientName + "; source=" + source, ex,
                    scope: "skill-inspection|" + projectRoot + "|" + clientName);
                var emptyInventory = new SkillInventory(
                    roots,
                    Array.Empty<string>(),
                    0,
                    Array.Empty<string>(),
                    0,
                    Array.Empty<string>(),
                    Array.Empty<string>(),
                    "");
                return CreateSkillStatus(
                    clientName,
                    target,
                    AgentSkillConfigState.Error,
                    emptyInventory,
                    errorMessage: ex.Message,
                    sourcePath: source,
                    targetVersion: inspection.Manifest.skillPackVersion,
                    applicabilityExplanation: explanation);
            }
        }

        private static string GetAgentSkillApplicabilityExplanation(string clientName)
        {
            if (clientName == "Claude Code")
                return "Claude Code 使用项目级 .claude/skills 目录加载 UPilot Skill。";
            if (clientName == "Cursor")
                return "Cursor 使用官方支持的 .agents/skills 目录，与 Codex 共享同一受管 UPilot Skill；项目 Skill 数量按 Cursor 可发现目录去重统计。";
            if (clientName == "OpenCode")
                return "OpenCode 使用官方支持的 .agents/skills 目录，与 Codex、Cursor 共享同一受管 UPilot Skill；同时检查 .claude/skills 与 .opencode/skills 中的同名 Skill 冲突。";
            return "Codex 使用项目级 .agents/skills 目录加载 UPilot Skill。";
        }

        private readonly struct SkillInventory
        {
            public SkillInventory(
                string[] rootPaths,
                string[] names,
                int upilotSkillCount,
                string[] capabilityLabels,
                int associatedToolCount,
                string[] primaryToolNames,
                string[] duplicateSkillPaths,
                string skillConflictSummary)
            {
                RootPaths = rootPaths ?? Array.Empty<string>();
                RootPath = RootPaths.Length > 0 ? RootPaths[0] : "";
                Names = names ?? Array.Empty<string>();
                UpilotSkillCount = upilotSkillCount;
                CapabilityLabels = capabilityLabels ?? Array.Empty<string>();
                AssociatedToolCount = associatedToolCount;
                PrimaryToolNames = primaryToolNames ?? Array.Empty<string>();
                DuplicateSkillPaths = duplicateSkillPaths ?? Array.Empty<string>();
                SkillConflictSummary = skillConflictSummary ?? "";
            }

            public string RootPath { get; }
            public string[] RootPaths { get; }
            public string[] Names { get; }
            public int UpilotSkillCount { get; }
            public string[] CapabilityLabels { get; }
            public int AssociatedToolCount { get; }
            public string[] PrimaryToolNames { get; }
            public string[] DuplicateSkillPaths { get; }
            public string SkillConflictSummary { get; }
            public bool HasUpilotSkillConflict => !string.IsNullOrEmpty(SkillConflictSummary);
        }

        private static AgentSkillConfigStatus CreateSkillStatus(
            string clientName,
            string configPath,
            AgentSkillConfigState state,
            SkillInventory inventory,
            string errorMessage = "",
            string sourcePath = "",
            int installedVersion = 0,
            int targetVersion = 0,
            string recordedHash = "",
            string contentHash = "",
            string applicabilityExplanation = "")
        {
            return new AgentSkillConfigStatus(
                clientName,
                configPath,
                state,
                errorMessage,
                sourcePath,
                installedVersion,
                targetVersion,
                recordedHash,
                contentHash,
                applicabilityExplanation,
                inventory.RootPath,
                inventory.Names.Length,
                inventory.Names,
                inventory.UpilotSkillCount,
                inventory.CapabilityLabels,
                inventory.AssociatedToolCount,
                inventory.PrimaryToolNames,
                inventory.RootPaths,
                inventory.DuplicateSkillPaths,
                inventory.SkillConflictSummary);
        }

        internal static string GetAgentSkillInstallPath(string projectRoot, string clientName)
        {
            var root = GetPrimaryAgentSkillRoot(projectRoot, clientName);
            return string.IsNullOrEmpty(root) ? "" : Path.Combine(root, SkillName);
        }

        internal static string[] GetAgentSkillInstallPaths(string projectRoot, string clientName, string packageRoot,
            bool includeLegacy = false)
        {
            var root = GetPrimaryAgentSkillRoot(projectRoot, clientName);
            if (string.IsNullOrEmpty(root)) return Array.Empty<string>();
            if (string.IsNullOrWhiteSpace(packageRoot) || !Path.IsPathRooted(packageRoot))
                throw new InvalidDataException("Cannot inspect installed Skills without a captured absolute package root.");
            var manifest = LoadTemplateManifest(Path.Combine(packageRoot, "skills", SkillName));
            var names = manifest.skills.Select(entry => entry.name);
            if (includeLegacy) names = names.Concat(manifest.legacySkillNames);
            return names.Select(name => Path.Combine(root, name)).ToArray();
        }

        private static string GetPrimaryAgentSkillRoot(string projectRoot, string clientName)
        {
            if (clientName == "Codex" || clientName == "Cursor" || clientName == "OpenCode")
                return Path.Combine(projectRoot, ".agents", "skills");
            if (clientName == "Claude Code")
                return Path.Combine(projectRoot, ".claude", "skills");
            return "";
        }

        internal static string[] GetAgentSkillDiscoveryRoots(string projectRoot, string clientName)
        {
            if (clientName == "Codex")
                return new[] { Path.Combine(projectRoot, ".agents", "skills") };
            if (clientName == "Claude Code")
                return new[] { Path.Combine(projectRoot, ".claude", "skills") };
            if (clientName == "Cursor")
            {
                return new[]
                {
                    Path.Combine(projectRoot, ".agents", "skills"),
                    Path.Combine(projectRoot, ".cursor", "skills"),
                    Path.Combine(projectRoot, ".claude", "skills"),
                    Path.Combine(projectRoot, ".codex", "skills"),
                };
            }
            if (clientName == "OpenCode")
            {
                return new[]
                {
                    Path.Combine(projectRoot, ".agents", "skills"),
                    Path.Combine(projectRoot, ".claude", "skills"),
                    Path.Combine(projectRoot, ".opencode", "skills"),
                };
            }
            return Array.Empty<string>();
        }

        private static SkillInventory InspectSkillInventory(string[] skillRoots, string upilotSkillPath, TemplateManifest manifest,
            ConfigurationInspection inspection)
        {
            var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            var visibleRoots = new List<string>();
            var upilotPaths = new List<string>();
            var managedNames = new HashSet<string>(manifest.skills.Select(entry => entry.name)
                .Concat(manifest.legacySkillNames), StringComparer.OrdinalIgnoreCase);
            var hashesByName = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            var tools = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var skillRoot in skillRoots ?? Array.Empty<string>())
            {
                if (string.IsNullOrEmpty(skillRoot) || !Directory.Exists(skillRoot))
                    continue;
                visibleRoots.Add(skillRoot);

                var skillFiles = inspection.SkillFiles(skillRoot);
                foreach (var skillFile in skillFiles)
                {
                    var directory = Path.GetDirectoryName(skillFile) ?? "";
                    var name = inspection.SkillFileName(skillFile, Path.GetFileName(directory));
                    names.Add(name);
                    if (!managedNames.Contains(name))
                        continue;
                    upilotPaths.Add(directory);
                    if (!hashesByName.TryGetValue(name, out var hashes))
                        hashesByName[name] = hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    hashes.Add(inspection.InstallHash(directory));
                    foreach (var tool in inspection.ToolNames(directory)) tools.Add(tool);
                }
            }

            var primaryRoot = string.IsNullOrEmpty(upilotSkillPath)
                ? ""
                : Path.GetDirectoryName(upilotSkillPath) ?? "";
            if (!string.IsNullOrEmpty(primaryRoot) &&
                !visibleRoots.Exists(path => string.Equals(path, primaryRoot, StringComparison.OrdinalIgnoreCase)))
            {
                visibleRoots.Insert(0, primaryRoot);
            }

            var installedNames = new List<string>(names).ToArray();
            var conflictSummary = hashesByName.Values.Any(hashes => hashes.Count > 1)
                ? $"发现 {upilotPaths.Count} 个同名 UPilot Skill，且内容 SHA256 不一致。请同步或移除冲突副本。"
                : "";
            return new SkillInventory(
                visibleRoots.ToArray(),
                installedNames,
                installedNames.Count(name => managedNames.Contains(name)),
                InferSkillCapabilities(tools.ToArray()),
                tools.Count,
                TakeFirst(tools.ToArray(), 10),
                upilotPaths.ToArray(),
                conflictSummary);
        }

        private static string ReadSkillName(string skillFile, string fallback)
        {
            try
            {
                var text = File.ReadAllText(skillFile, Encoding.UTF8);
                var match = Regex.Match(text, "(?m)^name:\\s*([^\\r\\n]+)\\s*$");
                if (match.Success)
                    return match.Groups[1].Value.Trim().Trim('\'', '"');
            }
            catch
            {
            }
            return fallback ?? "(unnamed)";
        }

        private static string[] CollectSkillToolNames(string skillPath)
        {
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var files = Directory.GetFiles(skillPath, "*.md", SearchOption.AllDirectories);
            Array.Sort(files, (left, right) =>
            {
                var leftPrimary = string.Equals(Path.GetFileName(left), "SKILL.md", StringComparison.OrdinalIgnoreCase);
                var rightPrimary = string.Equals(Path.GetFileName(right), "SKILL.md", StringComparison.OrdinalIgnoreCase);
                if (leftPrimary != rightPrimary)
                    return leftPrimary ? -1 : 1;
                return StringComparer.OrdinalIgnoreCase.Compare(left, right);
            });

            foreach (var file in files)
            {
                var text = File.ReadAllText(file, Encoding.UTF8);
                var matches = Regex.Matches(text, "(?<![A-Za-z0-9_])(unity_[a-z0-9_]+)(?![A-Za-z0-9_])");
                foreach (Match match in matches)
                {
                    var name = match.Groups[1].Value;
                    if (seen.Add(name))
                        result.Add(name);
                }
            }
            return result.ToArray();
        }

        private static string[] InferSkillCapabilities(string[] tools)
        {
            var result = new List<string>();
            AddCapabilityIfAny(result, tools, "连接与工具发现", "mcp", "ensure", "capabilities", "tools_find", "type_exists");
            AddCapabilityIfAny(result, tools, "脚本与编译", "script", "compile", "sync_after_disk_write");
            AddCapabilityIfAny(result, tools, "测试、构建与长任务", "test", "build", "operation", "task");
            AddCapabilityIfAny(result, tools, "场景与对象", "scene", "gameobject", "component", "prefab", "selection");
            AddCapabilityIfAny(result, tools, "资源与渲染", "asset", "material", "shader", "texture", "package");
            AddCapabilityIfAny(result, tools, "截图与窗口验收", "screenshot", "editor_window", "verify_window");
            AddCapabilityIfAny(result, tools, "诊断与故障恢复", "console", "hang", "profiler", "navmesh", "monohook");
            return result.ToArray();
        }

        private static void AddCapabilityIfAny(
            List<string> result,
            string[] tools,
            string label,
            params string[] markers)
        {
            foreach (var tool in tools ?? Array.Empty<string>())
            {
                foreach (var marker in markers)
                {
                    if (tool.IndexOf(marker, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;
                    result.Add(label);
                    return;
                }
            }
        }

        private static string[] TakeFirst(string[] values, int count)
        {
            if (values == null || values.Length == 0 || count <= 0)
                return Array.Empty<string>();
            var length = Math.Min(values.Length, count);
            var result = new string[length];
            Array.Copy(values, result, length);
            return result;
        }

        private static AgentRuleConfigState InspectManagedRuleFile(string path, string content)
        {
            if (!File.Exists(path))
                return AgentRuleConfigState.Missing;

            var original = File.ReadAllText(path, Encoding.UTF8);
            var pattern = Regex.Escape(ManagedBlockStart) + ".*?" + Regex.Escape(ManagedBlockEnd);
            var match = Regex.Match(original, pattern, RegexOptions.Singleline);
            if (!match.Success)
                return AgentRuleConfigState.Missing;

            var expected = WrapManagedBlock(content).TrimEnd();
            var actual = match.Value.TrimEnd();
            return string.Equals(
                NormalizeRuleForComparison(actual),
                NormalizeRuleForComparison(expected),
                StringComparison.Ordinal)
                ? AgentRuleConfigState.Current
                : AgentRuleConfigState.UpdateAvailable;
        }

        private static string NormalizeRuleForComparison(string value)
        {
            var normalized = NormalizeLineEndings(value);
            return Regex.Replace(normalized, "(?m)^generatedAt: .*$", "generatedAt: <ignored>");
        }

        private static string NormalizeLineEndings(string value)
        {
            return (value ?? "").Replace("\r\n", "\n").Replace('\r', '\n');
        }

        private static int ReadManagedRuleVersion(string path)
        {
            if (!File.Exists(path))
                return 0;

            var text = File.ReadAllText(path, Encoding.UTF8);
            var pattern = Regex.Escape(ManagedBlockStart) + ".*?" + Regex.Escape(ManagedBlockEnd);
            var managedBlock = Regex.Match(text, pattern, RegexOptions.Singleline);
            if (!managedBlock.Success)
                return 0;

            var version = Regex.Match(managedBlock.Value, "(?m)^rulesVersion:\\s*(\\d+)\\s*$");
            return version.Success && int.TryParse(version.Groups[1].Value, out var parsed)
                ? parsed
                : 0;
        }

        private static string ComputeFilesHash(string[] paths)
        {
            var content = new StringBuilder();
            foreach (var path in paths ?? Array.Empty<string>())
            {
                if (File.Exists(path))
                {
                    var text = File.ReadAllText(path, Encoding.UTF8);
                    var pattern = Regex.Escape(ManagedBlockStart) + ".*?" + Regex.Escape(ManagedBlockEnd);
                    var managedBlock = Regex.Match(text, pattern, RegexOptions.Singleline);
                    if (managedBlock.Success)
                        content.Append(managedBlock.Value);
                }
                content.Append("\n---\n");
            }

            return ComputeTextHash(content.ToString());
        }

        private static string BuildExpectedManagedContent(string[] expectedContents)
        {
            var content = new StringBuilder();
            foreach (var expected in expectedContents ?? Array.Empty<string>())
                content.Append(WrapManagedBlock(expected)).Append("\n---\n");
            return content.ToString();
        }

        private static string ComputeTextHash(string content)
        {
            using var sha256 = SHA256.Create();
            var bytes = Encoding.UTF8.GetBytes(NormalizeRuleForComparison(content ?? ""));
            var hash = sha256.ComputeHash(bytes);
            var result = new StringBuilder(hash.Length * 2);
            foreach (var b in hash)
                result.Append(b.ToString("x2"));
            return result.ToString();
        }

        private static string GetAgentRulesTemplatePath()
        {
            var skillRoot = Path.Combine(ResolvePackageRoot(), "skills", SkillName);
            var manifest = LoadTemplateManifest(skillRoot);
            return ResolveTemplatePath(skillRoot, manifest.templates.agentRules, "agentRules");
        }

        private static string CombineResults(string first, string second)
        {
            var firstHasChanges = !string.IsNullOrWhiteSpace(first) &&
                                  !string.Equals(first, "No changes needed.", StringComparison.Ordinal);
            var secondHasChanges = !string.IsNullOrWhiteSpace(second) &&
                                   !string.Equals(second, "No changes needed.", StringComparison.Ordinal);
            if (!firstHasChanges && !secondHasChanges)
                return "No changes needed.";
            if (!firstHasChanges)
                return second;
            if (!secondHasChanges)
                return first;
            return first.TrimEnd() + "\n" + second.TrimEnd();
        }

        internal static void SyncOnceAfterEditorLoad()
        {
            EditorApplication.update -= SyncOnceAfterEditorLoad;
            try
            {
                if (!UPilotSetupState.IsCompleted)
                    return;

                var result = SyncManagedAgentConfiguration("editor-load");
                if (!string.Equals(result, "No changes needed.", StringComparison.Ordinal))
                    Logger.Log("AGENTS", "[UPilot] Agent 自动同步：\n" + result);
            }
            catch (Exception ex)
            {
                Logger.ReportFailure("AGENTS", "[UPilot] Agent discovery setup failed: ", ex);
            }
        }

        internal static string[] GetAgentRulesPreferenceKeysForCurrentProject() => new[] { GetAgentRulesSetupKey() };

        private static string GetAgentRulesSetupKey()
        {
            return BuildAgentRulesSetupKey(
                StableHash(GetProjectRoot()),
                AgentRulesTemplateVersion,
                SkillInstallTemplateVersion);
        }

        private static string BuildAgentRulesSetupKey(string projectHash, int rulesVersion, int skillVersion)
        {
            return AutoSetupKeyPrefix + projectHash + ".rules.v" + rulesVersion + ".skill.v" + skillVersion;
        }

        private static string WriteJsonMcpConfig(string path, bool includeType)
        {
            var content = BuildMcpJson(includeType);
            if (!File.Exists(path))
            {
                PublishMcpConfig(path, content);
                return "Wrote " + NormalizePathForLog(path);
            }

            var original = File.ReadAllText(path, Encoding.UTF8);
            var updated = UpsertJsonMcpServer(original, includeType);
            PublishMcpConfig(path, updated);
            return "Updated UPilot entry in " + NormalizePathForLog(path);
        }

        private static string WriteOpenCodeJsonMcpConfig(string path)
        {
            if (!File.Exists(path))
            {
                PublishMcpConfig(path, BuildOpenCodeMcpJson());
                return "Wrote " + NormalizePathForLog(path);
            }

            var original = File.ReadAllText(path, Encoding.UTF8);
            if (!TryUpsertOpenCodeMcpServer(original, out var updated, out var error))
                throw new InvalidDataException("OpenCode 配置未更新：" + error);
            if (string.Equals(original, updated, StringComparison.Ordinal))
                return "Kept existing " + NormalizePathForLog(path);

            PublishMcpConfig(path, updated);
            return "Updated UPilot entry in " + NormalizePathForLog(path);
        }

        private static string WriteTomlMcpConfig(string path)
        {
            var content = BuildCodexConfig();
            if (!File.Exists(path))
            {
                PublishMcpConfig(path, content);
                return "Wrote " + NormalizePathForLog(path);
            }

            var original = File.ReadAllText(path, Encoding.UTF8);
            var updated = UpsertTomlSection(original, path, content);
            PublishMcpConfig(path, updated);
            return "Updated UPilot section in " + NormalizePathForLog(path);
        }

        private static void PublishMcpConfig(string path, string content)
        {
            EnsureParentDirectory(path);
            var staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(staging, content, new UTF8Encoding(false));
                UStatusSnapshotFile.Publish(staging, path);
            }
            finally
            {
                if (File.Exists(staging)) File.Delete(staging);
            }
        }

        private static string GetBackupRelativeTargetPath(string projectRoot, string target)
        {
            var root = Path.GetFullPath(projectRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var fullTarget = Path.GetFullPath(target);
            var prefix = root + Path.DirectorySeparatorChar;
            if (fullTarget.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return fullTarget.Substring(prefix.Length);

            var external = fullTarget.Replace(':', '_')
                .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return Path.Combine("external", external);
        }

        private static void CopyDirectoryExact(string source, string target)
        {
            Directory.CreateDirectory(target);
            foreach (var file in Directory.GetFiles(source))
                File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: false);
            foreach (var directory in Directory.GetDirectories(source))
                CopyDirectoryExact(directory, Path.Combine(target, Path.GetFileName(directory)));
        }

        private static string ComputeBackupTargetHash(string target, out int fileCount, out long totalBytes)
        {
            if (File.Exists(target))
            {
                fileCount = 1;
                totalBytes = new FileInfo(target).Length;
                using var fileSha = SHA256.Create();
                return string.Concat(fileSha.ComputeHash(File.ReadAllBytes(target)).Select(value => value.ToString("x2")));
            }

            if (!Directory.Exists(target))
                throw new FileNotFoundException("Hash target does not exist.", target);

            var files = Directory.GetFiles(target, "*", SearchOption.AllDirectories);
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            fileCount = files.Length;
            totalBytes = 0;
            using var sha256 = SHA256.Create();
            foreach (var file in files)
            {
                var relative = file.Substring(target.Length)
                    .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    .Replace('\\', '/');
                var relativeBytes = Encoding.UTF8.GetBytes(relative);
                sha256.TransformBlock(relativeBytes, 0, relativeBytes.Length, relativeBytes, 0);
                var separator = new byte[] { 0 };
                sha256.TransformBlock(separator, 0, separator.Length, separator, 0);
                var bytes = File.ReadAllBytes(file);
                totalBytes += bytes.LongLength;
                sha256.TransformBlock(bytes, 0, bytes.Length, bytes, 0);
                sha256.TransformBlock(separator, 0, separator.Length, separator, 0);
            }
            sha256.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return string.Concat(sha256.Hash.Select(value => value.ToString("x2")));
        }

        private static bool IsCurrentSkillInstall(
            SkillInstallMetadata metadata,
            string expectedContentHash,
            string expectedTemplateHash,
            ConfigurationInspection inspection)
        {
            if (metadata == null || metadata.schemaVersion != 2 ||
                metadata.templateVersion != inspection.Manifest.skillPackVersion ||
                !string.Equals(metadata.contentSha256, expectedContentHash, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(metadata.templateSha256, expectedTemplateHash, StringComparison.OrdinalIgnoreCase))
                return false;

            var input = inspection.Input;
            return metadata.renderContext != null &&
                   string.Equals(metadata.renderContext.projectPath, input.ProjectRoot, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(metadata.renderContext.mcpUrl, input.McpAddress, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(metadata.renderContext.healthUrl, input.HealthAddress, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(metadata.renderContext.upilotPackageVersion, input.PackageVersion, StringComparison.Ordinal);
        }

        internal static bool IsManagedSkillInstallUpdateAvailable(
            int installedTemplateVersion,
            string installedContentHash,
            string sourceContentHash,
            string installedTemplateHash = "",
            string sourceTemplateHash = "")
        {
            if (string.IsNullOrWhiteSpace(sourceContentHash))
                return false;

            return installedTemplateVersion < SkillInstallTemplateVersion ||
                   !string.Equals(installedContentHash, sourceContentHash, StringComparison.OrdinalIgnoreCase) ||
                   (!string.IsNullOrWhiteSpace(sourceTemplateHash) &&
                    !string.Equals(installedTemplateHash, sourceTemplateHash, StringComparison.OrdinalIgnoreCase));
        }

        private static bool TryReadSkillInstallMetadata(
            string target,
            out int templateVersion,
            out string contentHash)
        {
            return TryReadSkillInstallMetadata(target, out templateVersion, out contentHash, out _);
        }

        private static bool TryReadSkillInstallMetadata(
            string target,
            out int templateVersion,
            out string contentHash,
            out string templateHash)
        {
            templateVersion = 0;
            contentHash = "";
            templateHash = "";
            if (!TryLoadSkillInstallMetadata(target, out var metadata))
                return false;

            templateVersion = metadata.templateVersion;
            contentHash = metadata.contentSha256;
            templateHash = metadata.templateSha256 ?? "";
            return true;
        }

        private static bool TryLoadSkillInstallMetadata(string target, out SkillInstallMetadata metadata)
        {
            metadata = null;
            var metadataPath = Path.Combine(target, SkillInstallMetadataFileName);
            if (!File.Exists(metadataPath))
                return false;

            try
            {
                var json = File.ReadAllText(metadataPath, Encoding.UTF8);
                using var reader = System.Runtime.Serialization.Json.JsonReaderWriterFactory.CreateJsonReader(
                    Encoding.UTF8.GetBytes(json), System.Xml.XmlDictionaryReaderQuotas.Max);
                var document = System.Xml.Linq.XElement.Load(reader);
                var schema = UPilotUserSettings.FindProperty(document, "schemaVersion");
                if ((string)document.Attribute("type") != "object" || schema == null ||
                    UPilotUserSettings.ReadInteger(schema, "schemaVersion") != 2) return false;
                var identity = UPilotUserSettings.FindProperty(document, "skillName");
                if (identity != null && ((string)identity.Attribute("type") != "string" || !IsSkillIdentifier(identity.Value)))
                    return false;
                metadata = JsonUtility.FromJson<SkillInstallMetadata>(json);
                if (metadata == null || metadata.templateVersion <= 0 ||
                    !IsSha256(metadata.contentSha256) ||
                    metadata.schemaVersion != 2 ||
                    !IsSha256(metadata.templateSha256) ||
                    metadata.renderContext == null ||
                    string.IsNullOrWhiteSpace(metadata.renderContext.projectPath) ||
                    string.IsNullOrWhiteSpace(metadata.renderContext.mcpUrl) ||
                    string.IsNullOrWhiteSpace(metadata.renderContext.healthUrl) ||
                    string.IsNullOrWhiteSpace(metadata.renderContext.upilotPackageVersion) ||
                    string.IsNullOrWhiteSpace(metadata.renderedAt))
                    return false;

                return true;
            }
            catch
            {
                metadata = null;
                return false;
            }
        }

        private static bool IsSha256(string value)
        {
            return !string.IsNullOrWhiteSpace(value) && Regex.IsMatch(value, "^[0-9a-fA-F]{64}$");
        }

        private static string ComputeSkillInstallHash(string target)
        {
            return HashIntegrationFiles(ReadIntegrationFiles(target));
        }

        private static string ComputeSkillTemplateHash(string skillRoot, TemplateManifest manifest = null)
        {
            manifest ??= LoadTemplateManifest(skillRoot);
            var parent = Directory.GetParent(Path.GetFullPath(skillRoot)).FullName;
            var files = new List<string> {
                Path.Combine(skillRoot, TemplateManifestFileName),
                ResolveTemplatePath(skillRoot, manifest.templates.agentRules, "agentRules") };
            foreach (var entry in manifest.skills)
            {
                var source = ResolveSkillSourceRoot(skillRoot, entry);
                files.Add(ResolveTemplatePath(source, "SKILL.md.template", "skill"));
                files.Add(ResolveTemplatePath(source, "agents/openai.yaml.template", "openai"));
            }
            using var sha256 = SHA256.Create();
            foreach (var file in files.OrderBy(path => path.Substring(parent.Length).TrimStart('\\', '/').Replace('\\', '/'), StringComparer.Ordinal))
            {
                var relativePath = file.Substring(parent.Length)
                    .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    .Replace('\\', '/');
                var pathBytes = Encoding.UTF8.GetBytes(relativePath);
                sha256.TransformBlock(pathBytes, 0, pathBytes.Length, pathBytes, 0);
                var separator = new byte[] { 0 };
                sha256.TransformBlock(separator, 0, separator.Length, separator, 0);
                var content = File.ReadAllBytes(file);
                sha256.TransformBlock(content, 0, content.Length, content, 0);
                sha256.TransformBlock(separator, 0, separator.Length, separator, 0);
            }
            sha256.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return string.Concat(sha256.Hash.Select(value => value.ToString("x2")));
        }

        private static void CopyDirectoryWithoutMeta(string source, string target)
        {
            Directory.CreateDirectory(target);
            foreach (var file in Directory.GetFiles(source))
            {
                if (ShouldSkipSkillInstallPath(file))
                    continue;

                var dest = Path.Combine(target, Path.GetFileName(file));
                File.Copy(file, dest, overwrite: true);
                LogAgentRulesFileProcessing("Copied Skill file", dest, file);
            }

            foreach (var dir in Directory.GetDirectories(source))
            {
                if (ShouldSkipSkillInstallPath(dir))
                    continue;

                var dest = Path.Combine(target, Path.GetFileName(dir));
                CopyDirectoryWithoutMeta(dir, dest);
            }
        }

        private static bool ShouldSkipSkillInstallPath(string path)
        {
            var name = Path.GetFileName(path);
            return string.Equals(name, "__pycache__", StringComparison.OrdinalIgnoreCase) ||
                   path.EndsWith(".meta", StringComparison.OrdinalIgnoreCase) ||
                   path.EndsWith(".pyc", StringComparison.OrdinalIgnoreCase) ||
                   path.EndsWith(".pyo", StringComparison.OrdinalIgnoreCase);
        }

        private static TemplateManifest LoadTemplateManifest(string skillRoot = "")
        {
            if (string.IsNullOrWhiteSpace(skillRoot))
                skillRoot = Path.Combine(ResolvePackageRoot(), "skills", SkillName);
            var manifestPath = Path.Combine(skillRoot, TemplateManifestFileName);
            if (!File.Exists(manifestPath))
                throw new FileNotFoundException("UPilot template manifest is missing.", manifestPath);

            TemplateManifest manifest;
            try
            {
                var json = File.ReadAllText(manifestPath, Encoding.UTF8);
                using var reader = System.Runtime.Serialization.Json.JsonReaderWriterFactory.CreateJsonReader(
                    Encoding.UTF8.GetBytes(json), System.Xml.XmlDictionaryReaderQuotas.Max);
                var document = System.Xml.Linq.XElement.Load(reader);
                RequireManifestFields(document, "schemaVersion", "agentRulesVersion", "skillPackVersion",
                    "defaultHttpPort", "templates", "skills", "legacySkillNames");
                RequireManifestFields(UPilotUserSettings.FindProperty(document, "templates"), "agentRules", "skill", "openai");
                if (UPilotUserSettings.FindProperty(document, "templates").Elements().Any(value =>
                    (string)value.Attribute("type") != "string"))
                    throw new InvalidDataException("Template paths must be strings.");
                foreach (var key in new[] { "schemaVersion", "agentRulesVersion", "skillPackVersion", "defaultHttpPort" })
                {
                    var value = UPilotUserSettings.FindProperty(document, key);
                    if ((string)value.Attribute("type") != "number" || !int.TryParse(value.Value, System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture, out _))
                        throw new InvalidDataException("Manifest version and port fields must be integer numbers.");
                }
                var entries = UPilotUserSettings.FindProperty(document, "skills");
                if ((string)entries?.Attribute("type") != "array") throw new InvalidDataException("skills must be an array.");
                foreach (var entry in entries.Elements())
                {
                    RequireManifestFields(entry, "name", "directory", "sharedFiles");
                    if (new[] { "name", "directory" }.Any(key => (string)UPilotUserSettings.FindProperty(entry, key)?.Attribute("type") != "string"))
                        throw new InvalidDataException("Skill names and directories must be strings.");
                    var shared = UPilotUserSettings.FindProperty(entry, "sharedFiles");
                    if ((string)shared?.Attribute("type") != "array") throw new InvalidDataException("sharedFiles must be an array.");
                    foreach (var file in shared.Elements())
                    {
                        RequireManifestFields(file, "source", "target");
                        if (file.Elements().Any(value => (string)value.Attribute("type") != "string"))
                            throw new InvalidDataException("Shared file paths must be strings.");
                    }
                }
                var legacy = UPilotUserSettings.FindProperty(document, "legacySkillNames");
                if ((string)legacy?.Attribute("type") != "array" || legacy.Elements().Any(v => (string)v.Attribute("type") != "string"))
                    throw new InvalidDataException("legacySkillNames must be a string array.");
                manifest = JsonUtility.FromJson<TemplateManifest>(json);
            }
            catch (Exception ex)
            {
                throw new InvalidDataException("UPilot template manifest is invalid: " + ex.Message, ex);
            }

            if (manifest == null || manifest.schemaVersion != 2 ||
                manifest.agentRulesVersion <= 0 || manifest.skillPackVersion <= 0 ||
                manifest.defaultHttpPort < 1 || manifest.defaultHttpPort > 65535 ||
                manifest.templates == null || manifest.skills == null || manifest.skills.Length == 0 || manifest.legacySkillNames == null)
            {
                throw new InvalidDataException("UPilot template manifest has invalid required fields.");
            }
            if (manifest.templates.skill != "SKILL.md.template" || manifest.templates.openai != "agents/openai.yaml.template")
                throw new InvalidDataException("Skill and OpenAI templates must use the standard filenames.");

            var paths = new[]
            {
                ResolveTemplatePath(skillRoot, manifest.templates.agentRules, "agentRules"),
                ResolveTemplatePath(skillRoot, manifest.templates.skill, "skill"),
                ResolveTemplatePath(skillRoot, manifest.templates.openai, "openai"),
            };
            if (paths.Distinct(StringComparer.OrdinalIgnoreCase).Count() != paths.Length)
                throw new InvalidDataException("UPilot template manifest paths must be unique.");
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var sharedOutputs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in manifest.skills)
            {
                if (entry == null || !IsSkillIdentifier(entry.name) || entry.directory != entry.name || !names.Add(entry.name) || entry.sharedFiles == null)
                    throw new InvalidDataException("Skill entries require unique safe names, matching directory names and sharedFiles.");
                var root = ResolveSkillSourceRoot(skillRoot, entry);
                ResolveTemplatePath(root, "SKILL.md.template", "skill");
                ResolveTemplatePath(root, "agents/openai.yaml.template", "openai");
                var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var file in entry.sharedFiles)
                {
                    if (file == null || !IsSafeSkillRelativePath(file.source) || !IsSafeSkillRelativePath(file.target) || !targets.Add(file.target))
                        throw new InvalidDataException("Shared files require unique contained relative paths.");
                    if (!(file.target.StartsWith("references/", StringComparison.Ordinal) || file.target.StartsWith("assets/", StringComparison.Ordinal)))
                        throw new InvalidDataException("Shared file targets must be under references or assets.");
                    if (file.target == "SKILL.md" || file.target == "agents/openai.yaml" || file.target == SkillInstallMetadataFileName ||
                        file.target.EndsWith(".template", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Shared resources cannot replace generated entrypoints, metadata or templates.");
                    var sharedSource = ResolveSharedSkillSource(skillRoot, file.source);
                    var target = Path.GetFullPath(Path.Combine(root, file.target));
                    ValidateIntegrationPath(root, target);
                    if (string.Equals(sharedSource, target, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Shared source cannot be its own generated target.");
                    sharedOutputs.Add(target);
                }
            }
            if (manifest.skills[0].name != SkillName || manifest.legacySkillNames.Any(name => !IsSkillIdentifier(name) || names.Contains(name)) ||
                manifest.legacySkillNames.Distinct(StringComparer.OrdinalIgnoreCase).Count() != manifest.legacySkillNames.Length)
                throw new InvalidDataException("Manifest requires the core Skill first and distinct retired Skill names.");
            foreach (var entry in manifest.skills)
                foreach (var shared in entry.sharedFiles)
                    if (!names.Contains(shared.source.Split('/')[0]) || sharedOutputs.Contains(ResolveSharedSkillSource(skillRoot, shared.source)))
                        throw new InvalidDataException("Shared resources must refer to authoritative files, not another generated copy.");
            return manifest;
        }

        private static void RequireManifestFields(System.Xml.Linq.XElement value, params string[] required)
        {
            var actual = value?.Elements().Select(item => item.Name.LocalName).ToArray() ?? Array.Empty<string>();
            if ((string)value?.Attribute("type") != "object" || actual.Length != required.Length ||
                required.Any(key => actual.Count(name => name == key) != 1))
                throw new InvalidDataException("Template manifest contains missing, duplicate or unknown fields.");
        }

        private static bool IsSkillIdentifier(string value) => value != null && value.Length <= 64 &&
            Regex.IsMatch(value, "^[a-z0-9]+(?:-[a-z0-9]+)*$");

        private static bool IsSafeSkillRelativePath(string value) => !string.IsNullOrWhiteSpace(value) &&
            !Path.IsPathRooted(value) && !value.Contains('\\') && !value.Contains(':') &&
            value.Split('/').All(part => part.Length > 0 && part != "." && part != "..");

        private static string ResolveSkillSourceRoot(string coreRoot, SkillManifestEntry entry)
        {
            var parent = Directory.GetParent(Path.GetFullPath(coreRoot)).FullName;
            var source = Path.GetFullPath(Path.Combine(parent, entry.directory));
            ValidateIntegrationPath(parent, source);
            ValidateIntegrationTree(source);
            if (!Directory.Exists(source)) throw new DirectoryNotFoundException("Skill source is missing: " + source);
            return source;
        }

        private static string ResolveSharedSkillSource(string coreRoot, string relative)
        {
            if (!IsSafeSkillRelativePath(relative)) throw new InvalidDataException("Shared resource path must be contained.");
            var parent = Directory.GetParent(Path.GetFullPath(coreRoot)).FullName;
            var source = Path.GetFullPath(Path.Combine(parent, relative));
            ValidateIntegrationPath(parent, source);
            if (!File.Exists(source)) throw new FileNotFoundException("Shared resource is missing.", source);
            return source;
        }

        private static string ResolveTemplatePath(string skillRoot, string relativePath, string label)
        {
            if (!IsSafeSkillRelativePath(relativePath))
                throw new InvalidDataException($"UPilot {label} template path must be relative.");
            var root = Path.GetFullPath(skillRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var path = Path.GetFullPath(Path.Combine(root, relativePath));
            ValidateIntegrationPath(root, path);
            if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
                throw new FileNotFoundException($"UPilot {label} template is missing or outside the Skill root.", path);
            return path;
        }

        private static Dictionary<string, string> BuildTemplateContext(
            string projectRoot,
            string packageVersion,
            string generatedAt,
            string parentAgentRulesPath)
        {
            return BuildTemplateContext(
                LoadTemplateManifest(),
                projectRoot,
                packageVersion,
                generatedAt,
                parentAgentRulesPath);
        }

        private static Dictionary<string, string> BuildTemplateContext(
            TemplateManifest manifest,
            string projectRoot,
            string packageVersion,
            string generatedAt,
            string parentAgentRulesPath,
            string mcpAddress = null,
            string healthAddress = null)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["rulesVersion"] = manifest.agentRulesVersion.ToString(),
                ["skillPackVersion"] = manifest.skillPackVersion.ToString(),
                ["upilotPackageVersion"] = packageVersion ?? "unknown",
                ["projectPath"] = projectRoot ?? "",
                ["parentAgentRulesPath"] = parentAgentRulesPath ?? "(none)",
                ["mcpUrl"] = mcpAddress ?? McpUrl,
                ["healthUrl"] = healthAddress ?? HealthUrl,
                ["generatedAt"] = generatedAt ?? "",
            };
        }

        private static string RenderTemplateStrict(
            string template,
            IReadOnlyDictionary<string, string> context,
            string label)
        {
            foreach (Match match in TemplateTokenPattern.Matches(template ?? ""))
            {
                var token = match.Groups[1].Value;
                if (!AllowedTemplateTokens.Contains(token))
                    throw new InvalidDataException($"{label} contains unknown template token: {token}");
                if (!context.ContainsKey(token))
                    throw new InvalidDataException($"{label} is missing template value: {token}");
            }

            var rendered = TemplateTokenPattern.Replace(template ?? "", match => context[match.Groups[1].Value]);
            if (rendered.Contains("{{") || rendered.Contains("}}"))
                throw new InvalidDataException(label + " contains an unresolved or malformed template token.");
            return rendered.Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd() + "\n";
        }

        private static string ResolvePackageRoot()
        {
            var packageInfo = UnityEditor.PackageManager.PackageInfo.FindForAssetPath("Packages/" + PackageName + "/package.json");
            if (packageInfo != null && !string.IsNullOrEmpty(packageInfo.resolvedPath))
                return packageInfo.resolvedPath;

            var projectRoot = GetProjectRoot();
            var embedded = Path.Combine(projectRoot, "Packages", PackageName);
            if (Directory.Exists(embedded))
                return embedded;

            var cacheRoot = Path.Combine(projectRoot, "Library", "PackageCache");
            if (Directory.Exists(cacheRoot))
            {
                foreach (var dir in Directory.GetDirectories(cacheRoot, PackageName + "*"))
                    return dir;
            }

            return projectRoot;
        }

        private static string BuildAgentsMd()
        {
            return BuildAgentsMd(targetPath: "", logRender: false);
        }

        private static string BuildAgentsMd(string targetPath, bool logRender)
        {
            var projectRoot = GetProjectRoot();
            var packageVersion = string.IsNullOrEmpty(UPilotServerRuntimeService.UpmVersion)
                ? "unknown"
                : UPilotServerRuntimeService.UpmVersion;
            var template = LoadAgentRulesTemplate(out var templatePath);
            var generatedAt = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
            var parentAgentRulesPath = FindParentAgentRulesRelativePath(projectRoot);
            if (logRender)
                LogAgentRulesTemplateRender(templatePath, targetPath, projectRoot, packageVersion, generatedAt, parentAgentRulesPath);
            return RenderAgentRulesTemplate(
                template,
                projectRoot,
                packageVersion,
                generatedAt,
                parentAgentRulesPath);
        }

        private static string LoadAgentRulesTemplate(out string templatePath)
        {
            var skillRoot = Path.Combine(ResolvePackageRoot(), "skills", SkillName);
            var manifest = LoadTemplateManifest(skillRoot);
            templatePath = ResolveTemplatePath(skillRoot, manifest.templates.agentRules, "agentRules");
            return File.ReadAllText(templatePath, Encoding.UTF8);
        }

        private static string RenderAgentRulesTemplate(
            string template,
            string projectRoot,
            string packageVersion,
            string generatedAt,
            string parentAgentRulesPath)
        {
            return RenderTemplateStrict(
                template,
                BuildTemplateContext(projectRoot, packageVersion, generatedAt, parentAgentRulesPath),
                "AGENTS.md.template");
        }

        private static void LogAgentRulesTemplateRender(
            string templatePath,
            string targetPath,
            string projectRoot,
            string packageVersion,
            string generatedAt,
            string parentAgentRulesPath)
        {
            Logger.LogDebug("AGENTS",
                "[UPilot] Rendering Agent rules template." +
                "\nTemplate=" + NormalizePathForLog(templatePath) +
                "\nTarget=" + (string.IsNullOrWhiteSpace(targetPath) ? "(none)" : NormalizePathForLog(targetPath)) +
                "\nParameters:" +
                $"\n  rulesVersion={AgentRulesTemplateVersion}" +
                $"\n  skillInstallTemplateVersion={SkillInstallTemplateVersion}" +
                "\n  upilotPackageVersion=" + packageVersion +
                "\n  projectPath=" + NormalizePathForLog(projectRoot) +
                "\n  generatedAt=" + generatedAt +
                "\n  parentAgentRulesPath=" + parentAgentRulesPath +
                "\n  mcpUrl=" + McpUrl +
                "\n  healthUrl=" + HealthUrl);
        }

        private static void LogAgentRulesFileProcessing(
            string action,
            string targetPath,
            string sourcePath,
            string detail = "")
        {
            Logger.LogDebug("AGENTS",
                "[UPilot] Agent rules file processing: " + action +
                "\nTarget=" + (string.IsNullOrWhiteSpace(targetPath) ? "(none)" : NormalizePathForLog(targetPath)) +
                "\nSource=" + (string.IsNullOrWhiteSpace(sourcePath) ? "(none)" : NormalizePathForLog(sourcePath)) +
                (string.IsNullOrWhiteSpace(detail) ? "" : "\n" + detail));
        }

        private static string BuildCursorRule()
        {
            return BuildCursorRule(targetPath: "", logRender: false);
        }

        private static string BuildCursorRule(string targetPath, bool logRender)
        {
            return "---\n" +
                   "description: Use UPilot MCP for Unity Editor automation\n" +
                   "alwaysApply: true\n" +
                   "---\n\n" +
                   WrapManagedBlock(BuildAgentsMd(targetPath, logRender));
        }

        private static string BuildCodexConfig()
        {
            return "[mcp_servers.upilot]\n" +
                   $"url = \"{McpUrl}\"\n" +
                   "startup_timeout_sec = 10\n" +
                   "tool_timeout_sec = 300\n";
        }

        private static string BuildMcpJson(bool includeType)
        {
            var typeLine = includeType ? "      \"type\": \"http\",\n" : "";
            return "{\n" +
                   "  \"mcpServers\": {\n" +
                   "    \"upilot\": {\n" +
                   typeLine +
                   $"      \"url\": \"{McpUrl}\"\n" +
                   "    }\n" +
                   "  }\n" +
                   "}\n";
        }

        private static string BuildMcpServerEntry(bool includeType, int indentSpaces)
        {
            var indent = new string(' ', indentSpaces);
            var inner = new string(' ', indentSpaces + 2);
            var typeLine = includeType ? inner + "\"type\": \"http\",\n" : "";
            return indent + "\"upilot\": {\n" +
                   typeLine +
                   inner + $"\"url\": \"{McpUrl}\"\n" +
                   indent + "}";
        }

        private static string BuildOpenCodeMcpJson()
        {
            return "{\n" +
                   "  \"$schema\": \"https://opencode.ai/config.json\",\n" +
                   "  \"mcp\": {\n" +
                   BuildOpenCodeMcpServerEntry(4) + "\n" +
                   "  }\n" +
                   "}\n";
        }

        private static string BuildOpenCodeMcpServerEntry(int indentSpaces)
        {
            var indent = new string(' ', indentSpaces);
            var inner = new string(' ', indentSpaces + 2);
            return indent + "\"upilot\": {\n" +
                   inner + "\"type\": \"remote\",\n" +
                   inner + $"\"url\": \"{McpUrl}\",\n" +
                   inner + "\"enabled\": true,\n" +
                   inner + $"\"timeout\": {OpenCodeMcpTimeoutMs}\n" +
                   indent + "}";
        }

        private static string WrapManagedBlock(string content)
        {
            return ManagedBlockStart + "\n" +
                   (content ?? string.Empty).TrimEnd() + "\n" +
                   ManagedBlockEnd + "\n";
        }

        private static string UpsertManagedBlock(string original, string content)
        {
            var block = WrapManagedBlock(content);
            if (string.IsNullOrWhiteSpace(original))
                return block;

            var pattern = Regex.Escape(ManagedBlockStart) + ".*?" + Regex.Escape(ManagedBlockEnd) + "\\s*";
            if (Regex.IsMatch(original, pattern, RegexOptions.Singleline))
                return Regex.Replace(original, pattern, block, RegexOptions.Singleline);

            var separator = original.EndsWith("\n") ? "\n" : "\n\n";
            return original.TrimEnd() + separator + block;
        }

        private static string UpsertJsonMcpServer(string original, bool includeType)
        {
            if (string.IsNullOrWhiteSpace(original))
                return BuildMcpJson(includeType);

            var masked = MaskJsonComments(original);
            var rootOpen = masked.IndexOf('{');
            var rootClose = rootOpen < 0 ? -1 : FindMatchingBrace(masked, rootOpen);
            if (rootClose < 0 || !string.IsNullOrWhiteSpace(masked.Substring(0, rootOpen)) ||
                !string.IsNullOrWhiteSpace(masked.Substring(rootClose + 1)))
                throw new InvalidDataException("MCP 配置缺少有效的 JSON 根对象。");

            var mcpMatch = FindDirectJsonProperty(masked, rootOpen, rootClose, "mcpServers");
            var entry = BuildMcpServerEntry(includeType, 4);
            if (!mcpMatch.Success)
                return InsertJsonObjectProperty(original, masked, rootOpen, rootClose,
                    "  \"mcpServers\": {\n" + entry + "\n  }");

            var mcpOpen = FindJsonObjectValueOpen(masked, mcpMatch);
            var mcpClose = mcpOpen < 0 ? -1 : FindMatchingBrace(masked, mcpOpen);
            if (mcpClose < 0)
                throw new InvalidDataException("mcpServers 必须是 JSON 对象。");

            var upilotMatch = FindDirectJsonProperty(masked, mcpOpen, mcpClose, "upilot");
            if (!upilotMatch.Success)
                return InsertJsonObjectProperty(original, masked, mcpOpen, mcpClose, entry);

            var upilotOpen = FindJsonObjectValueOpen(masked, upilotMatch);
            var upilotClose = upilotOpen < 0 ? -1 : FindMatchingBrace(masked, upilotOpen);
            if (upilotClose < 0)
                throw new InvalidDataException("mcpServers.upilot 必须是 JSON 对象。");

            return original.Substring(0, upilotMatch.Index) + entry.TrimStart() +
                   original.Substring(upilotClose + 1);
        }

        private static bool TryUpsertOpenCodeMcpServer(string original, out string updated, out string error)
        {
            updated = original;
            error = "";
            if (string.IsNullOrWhiteSpace(original))
            {
                updated = BuildOpenCodeMcpJson();
                return true;
            }

            var masked = MaskJsonComments(original);
            var rootOpen = masked.IndexOf('{');
            if (rootOpen < 0)
            {
                error = "缺少 JSON 根对象";
                return false;
            }
            var rootClose = FindMatchingBrace(masked, rootOpen);
            if (rootClose < 0)
            {
                error = "JSON 根对象未闭合";
                return false;
            }

            var mcpMatch = FindDirectJsonProperty(masked, rootOpen, rootClose, "mcp");
            if (!mcpMatch.Success)
            {
                updated = InsertJsonObjectProperty(
                    original,
                    masked,
                    rootOpen,
                    rootClose,
                    "  \"mcp\": {\n" + BuildOpenCodeMcpServerEntry(4) + "\n  }");
                return true;
            }

            var mcpOpen = FindJsonObjectValueOpen(masked, mcpMatch);
            if (mcpOpen < 0)
            {
                error = "mcp 必须是 JSON 对象";
                return false;
            }
            var mcpClose = FindMatchingBrace(masked, mcpOpen);
            if (mcpClose < 0)
            {
                error = "mcp 对象未闭合";
                return false;
            }

            var upilotMatch = FindDirectJsonProperty(masked, mcpOpen, mcpClose, "upilot");
            if (!upilotMatch.Success)
            {
                var indent = GetLineIndentation(original, mcpClose) + "  ";
                updated = InsertJsonObjectProperty(
                    original,
                    masked,
                    mcpOpen,
                    mcpClose,
                    BuildOpenCodeMcpServerEntry(indent.Length));
                return true;
            }

            var upilotOpen = FindJsonObjectValueOpen(masked, upilotMatch);
            if (upilotOpen < 0)
            {
                error = "mcp.upilot 必须是 JSON 对象";
                return false;
            }
            var upilotClose = FindMatchingBrace(masked, upilotOpen);
            if (upilotClose < 0)
            {
                error = "mcp.upilot 对象未闭合";
                return false;
            }

            var replacementStart = GetJsonPropertyLineStart(original, upilotMatch.Index);
            var indentText = original.Substring(replacementStart, upilotMatch.Index - replacementStart);
            updated = original.Substring(0, replacementStart) +
                      BuildOpenCodeMcpServerEntry(indentText.Length) +
                      original.Substring(upilotClose + 1);
            return true;
        }

        private static Match FindDirectJsonProperty(
            string maskedJson,
            int objectOpen,
            int objectClose,
            string propertyName)
        {
            var matches = Regex.Matches(
                maskedJson.Substring(objectOpen + 1, objectClose - objectOpen - 1),
                "\"" + Regex.Escape(propertyName) + "\"\\s*:");
            foreach (Match relative in matches)
            {
                var absoluteIndex = objectOpen + 1 + relative.Index;
                if (GetJsonObjectDepth(maskedJson, objectOpen, absoluteIndex) != 1)
                    continue;
                var regex = new Regex(
                    "\"" + Regex.Escape(propertyName) + "\"\\s*:",
                    RegexOptions.None,
                    TimeSpan.FromSeconds(1));
                return regex.Match(maskedJson, absoluteIndex);
            }
            return Match.Empty;
        }

        private static int GetJsonObjectDepth(string maskedJson, int objectOpen, int targetIndex)
        {
            var depth = 0;
            var inString = false;
            var escape = false;
            for (var i = objectOpen; i < targetIndex; i++)
            {
                var c = maskedJson[i];
                if (inString)
                {
                    if (escape) escape = false;
                    else if (c == '\\') escape = true;
                    else if (c == '"') inString = false;
                    continue;
                }
                if (c == '"') inString = true;
                else if (c == '{') depth++;
                else if (c == '}') depth--;
            }
            return depth;
        }

        private static int FindJsonObjectValueOpen(string maskedJson, Match propertyMatch)
        {
            if (!propertyMatch.Success)
                return -1;
            var index = propertyMatch.Index + propertyMatch.Length;
            while (index < maskedJson.Length && char.IsWhiteSpace(maskedJson[index]))
                index++;
            return index < maskedJson.Length && maskedJson[index] == '{' ? index : -1;
        }

        private static string InsertJsonObjectProperty(
            string original,
            string masked,
            int objectOpen,
            int objectClose,
            string propertyText)
        {
            var hasProperties = Regex.Matches(masked.Substring(objectOpen + 1, objectClose - objectOpen - 1), "\"(?:\\\\.|[^\"])*\"\\s*:")
                .Cast<Match>()
                .Any(match => GetJsonObjectDepth(masked, objectOpen, objectOpen + 1 + match.Index) == 1);
            var lastSignificant = GetLastSignificantJsonChar(masked, objectOpen + 1, objectClose);
            var prefix = hasProperties && lastSignificant != ',' ? ",\n" : "\n";
            var suffix = "\n" + GetLineIndentation(original, objectClose);
            return original.Insert(objectClose, prefix + propertyText + suffix);
        }

        private static char GetLastSignificantJsonChar(string masked, int start, int end)
        {
            for (var i = end - 1; i >= start; i--)
            {
                if (!char.IsWhiteSpace(masked[i]))
                    return masked[i];
            }
            return '\0';
        }

        private static int GetJsonPropertyLineStart(string text, int propertyStart)
        {
            var lineStart = text.LastIndexOf('\n', Math.Max(0, propertyStart - 1));
            lineStart = lineStart < 0 ? 0 : lineStart + 1;
            for (var i = lineStart; i < propertyStart; i++)
            {
                if (!char.IsWhiteSpace(text[i]))
                    return propertyStart;
            }
            return lineStart;
        }

        private static string GetLineIndentation(string text, int index)
        {
            var lineStart = text.LastIndexOf('\n', Math.Max(0, index - 1));
            lineStart = lineStart < 0 ? 0 : lineStart + 1;
            var cursor = lineStart;
            while (cursor < text.Length && cursor < index && (text[cursor] == ' ' || text[cursor] == '\t'))
                cursor++;
            return text.Substring(lineStart, cursor - lineStart);
        }

        private static string MaskJsonComments(string text)
        {
            var chars = (text ?? "").ToCharArray();
            var inString = false;
            var escape = false;
            for (var i = 0; i < chars.Length; i++)
            {
                var c = chars[i];
                if (inString)
                {
                    if (escape) escape = false;
                    else if (c == '\\') escape = true;
                    else if (c == '"') inString = false;
                    continue;
                }
                if (c == '"')
                {
                    inString = true;
                    continue;
                }
                if (c != '/' || i + 1 >= chars.Length)
                    continue;
                if (chars[i + 1] == '/')
                {
                    chars[i] = chars[i + 1] = ' ';
                    i += 2;
                    while (i < chars.Length && chars[i] != '\n' && chars[i] != '\r')
                        chars[i++] = ' ';
                    i--;
                }
                else if (chars[i + 1] == '*')
                {
                    chars[i] = chars[i + 1] = ' ';
                    i += 2;
                    while (i + 1 < chars.Length && !(chars[i] == '*' && chars[i + 1] == '/'))
                    {
                        if (chars[i] != '\n' && chars[i] != '\r') chars[i] = ' ';
                        i++;
                    }
                    if (i + 1 < chars.Length)
                        chars[i] = chars[i + 1] = ' ';
                    i++;
                }
            }
            return new string(chars);
        }

        private static int FindMatchingBrace(string text, int openIndex)
        {
            var depth = 0;
            var inString = false;
            var escape = false;
            var inLineComment = false;
            var inBlockComment = false;

            for (var i = openIndex; i < text.Length; i++)
            {
                var c = text[i];
                if (inLineComment)
                {
                    if (c == '\n' || c == '\r') inLineComment = false;
                    continue;
                }
                if (inBlockComment)
                {
                    if (c == '*' && i + 1 < text.Length && text[i + 1] == '/')
                    {
                        inBlockComment = false;
                        i++;
                    }
                    continue;
                }
                if (inString)
                {
                    if (escape)
                    {
                        escape = false;
                    }
                    else if (c == '\\')
                    {
                        escape = true;
                    }
                    else if (c == '"')
                    {
                        inString = false;
                    }
                    continue;
                }

                if (c == '"')
                {
                    inString = true;
                    continue;
                }

                if (c == '/' && i + 1 < text.Length)
                {
                    if (text[i + 1] == '/')
                    {
                        inLineComment = true;
                        i++;
                        continue;
                    }
                    if (text[i + 1] == '*')
                    {
                        inBlockComment = true;
                        i++;
                        continue;
                    }
                }

                if (c == '{')
                    depth++;
                else if (c == '}')
                {
                    depth--;
                    if (depth == 0)
                        return i;
                }
            }

            return -1;
        }

        private static string UpsertTomlSection(string original, string path, string sectionContent)
        {
            var normalizedSection = sectionContent.TrimEnd() + "\n";
            if (string.IsNullOrWhiteSpace(original))
                return normalizedSection;

            var section = UPilotSetupConfiguration.CodexSection(original, path);
            if (section.Success)
                return original.Substring(0, section.Index) + normalizedSection +
                    original.Substring(section.Index + section.Length);

            var separator = original.EndsWith("\n") ? "\n" : "\n\n";
            return original + separator + normalizedSection;
        }

        private static string GetProjectRoot()
        {
            return Directory.GetParent(Application.dataPath)?.FullName ?? Application.dataPath;
        }

        private static string FindParentAgentRulesRelativePath(string projectRoot)
        {
            try
            {
                var root = new DirectoryInfo(projectRoot);
                for (var current = root.Parent; current != null; current = current.Parent)
                {
                    var candidate = Path.Combine(current.FullName, "AGENTS.md");
                    if (File.Exists(candidate))
                        return MakeRelativeAgentRulesPath(root.FullName, candidate);
                }
            }
            catch (Exception ex)
            {
                Logger.ReportWarning("AGENTS", "[UPilot] Failed to resolve parent Agent rules path: " + ex.Message);
            }

            return "(none)";
        }

        private static string MakeRelativeAgentRulesPath(string fromDirectory, string targetPath)
        {
            try
            {
                var from = Path.GetFullPath(fromDirectory)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
                    Path.DirectorySeparatorChar;
                var target = Path.GetFullPath(targetPath);
                var relative = Uri.UnescapeDataString(new Uri(from).MakeRelativeUri(new Uri(target)).ToString());
                return relative.Replace('\\', '/');
            }
            catch
            {
                return NormalizePathForLog(targetPath);
            }
        }

        private static string NormalizePathForLog(string path)
        {
            return path.Replace('\\', '/');
        }

        private static void EnsureParentDirectory(string path)
        {
            var parent = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);
        }

        private static string StableHash(string value)
        {
            using var sha1 = SHA1.Create();
            var bytes = sha1.ComputeHash(Encoding.UTF8.GetBytes(value ?? ""));
            var sb = new StringBuilder(bytes.Length * 2);
            foreach (var b in bytes)
                sb.Append(b.ToString("x2"));
            return sb.ToString();
        }

        private static void ReportResult(string title, string result)
        {
            Logger.Log("AGENTS", "[UPilot] " + title + ":\n" + result);
            EditorUtility.DisplayDialog("UPilot", result, "OK");
        }
    }
}
