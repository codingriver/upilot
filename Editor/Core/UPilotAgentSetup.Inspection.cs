// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace CodingRiver.UPilot
{
    public static partial class UPilotAgentSetup
    {
        internal sealed class ConfigurationInspectionInput
        {
            internal readonly string ProjectRoot, PackageRoot, PackageVersion, McpAddress, HealthAddress;
            internal readonly int HttpPort;
            internal readonly long Revision;

            internal ConfigurationInspectionInput(string projectRoot, string packageRoot, string packageVersion,
                int httpPort, long revision = 0)
            {
                ProjectRoot = projectRoot;
                PackageRoot = packageRoot;
                PackageVersion = string.IsNullOrEmpty(packageVersion) ? "unknown" : packageVersion;
                McpAddress = GetMcpUrl(httpPort);
                HealthAddress = GetHealthUrl(httpPort);
                Revision = revision;
                HttpPort = httpPort;
            }

            internal bool Matches(ConfigurationInspectionInput other) => other != null &&
                ProjectRoot == other.ProjectRoot && PackageRoot == other.PackageRoot &&
                PackageVersion == other.PackageVersion && McpAddress == other.McpAddress &&
                HealthAddress == other.HealthAddress && Revision == other.Revision;
        }

        internal sealed class ConfigurationInspectionResult
        {
            internal readonly AgentMcpConfigStatus[] Mcp;
            internal readonly AgentRuleConfigStatus[] Rules;
            internal readonly AgentSkillConfigStatus[] Skills;

            internal ConfigurationInspectionResult(AgentMcpConfigStatus[] mcp,
                AgentRuleConfigStatus[] rules, AgentSkillConfigStatus[] skills)
            { Mcp = mcp; Rules = rules; Skills = skills; }
        }

        // Capture Unity-owned facts before dispatch. The worker never resolves PackageInfo,
        // Application.dataPath, Bridge state or live project preferences.
        internal static ConfigurationInspectionInput CaptureConfigurationInspectionInput()
        {
            var package = UnityEditor.PackageManager.PackageInfo.FindForAssetPath("Packages/" + PackageName + "/package.json");
            if (package == null || string.IsNullOrEmpty(package.resolvedPath))
                throw new InvalidOperationException("无法确认 UPilot 包路径，未检查 Agent 配置。");
            return new ConfigurationInspectionInput(UPilotProjectConfig.ProjectRoot, package.resolvedPath,
                package.version, UPilotBridge.Instance.HttpPort,
                System.Threading.Interlocked.Read(ref _configurationInspectionRevision));
        }

        internal static Task<ConfigurationInspectionResult> InspectConfigurationsAsync(ConfigurationInspectionInput input)
            => Task.Run(() => InspectConfigurations(input));

        internal static ConfigurationInspectionResult InspectConfigurations(ConfigurationInspectionInput input)
        {
            using var profile = new Unity.Profiling.ProfilerMarker("UPilot.Agent.Configuration.Inspect").Auto();
            var inspection = new ConfigurationInspection(input);
            return new ConfigurationInspectionResult(
                InspectRegistrations(input.ProjectRoot, input.HttpPort),
                inspection.InspectRules(),
                new[] {
                    InspectSkillConfig(inspection, "Codex"), InspectSkillConfig(inspection, "Claude Code"),
                    InspectSkillConfig(inspection, "Cursor"), InspectSkillConfig(inspection, "OpenCode")
                });
        }

        // One read-only inspection owns these caches. Nothing is retained across refreshes.
        private sealed class ConfigurationInspection
        {
            internal readonly ConfigurationInspectionInput Input;
            internal readonly string Source, RuleTemplatePath, ExpectedRules, TemplateHash;
            internal readonly TemplateManifest Manifest;
            internal readonly Dictionary<string, string> Context;
            private readonly Dictionary<string, string> _installHashes = new(StringComparer.OrdinalIgnoreCase);
            private readonly Dictionary<string, string[]> _toolNames = new(StringComparer.OrdinalIgnoreCase);
            private readonly Dictionary<string, string[]> _skillFiles = new(StringComparer.OrdinalIgnoreCase);
            private readonly Dictionary<string, string> _skillNames = new(StringComparer.OrdinalIgnoreCase);
            private readonly Dictionary<string, string> _expectedHashes = new(StringComparer.Ordinal);
            private readonly HashSet<string> _validatedTrees = new(StringComparer.OrdinalIgnoreCase);

            internal ConfigurationInspection(ConfigurationInspectionInput input)
            {
                Input = input;
                Source = Path.Combine(input.PackageRoot, "skills", SkillName);
                Manifest = LoadTemplateManifest(Source);
                Context = BuildTemplateContext(Manifest, input.ProjectRoot, input.PackageVersion,
                    DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"), FindParentAgentRulesRelativePath(input.ProjectRoot),
                    input.McpAddress, input.HealthAddress);
                RuleTemplatePath = ResolveTemplatePath(Source, Manifest.templates.agentRules, "agentRules");
                ExpectedRules = RenderTemplateStrict(File.ReadAllText(RuleTemplatePath, Encoding.UTF8), Context, "AGENTS.md.template");
                TemplateHash = ComputeSkillTemplateHash(Source, Manifest);
            }

            internal string InstallHash(string path)
            {
                if (!_installHashes.TryGetValue(path, out var hash))
                    _installHashes[path] = hash = ComputeSkillInstallHash(path);
                return hash;
            }

            internal string[] ToolNames(string path)
            {
                if (!_toolNames.TryGetValue(path, out var names))
                    _toolNames[path] = names = CollectSkillToolNames(path);
                return names;
            }

            internal string ExpectedHash(SkillManifestEntry entry)
            {
                if (!_expectedHashes.TryGetValue(entry.name, out var hash))
                    _expectedHashes[entry.name] = hash = HashIntegrationFiles(ReadSkillBundle(Source, Manifest, entry, Context));
                return hash;
            }

            internal void ValidateTree(string path)
            {
                if (_validatedTrees.Contains(path)) return;
                ValidateIntegrationTree(path);
                _validatedTrees.Add(path);
            }

            internal string[] SkillFiles(string root)
            {
                if (!_skillFiles.TryGetValue(root, out var files))
                {
                    files = Directory.GetFiles(root, "SKILL.md", SearchOption.AllDirectories);
                    Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                    _skillFiles[root] = files;
                }
                return files;
            }

            internal string SkillFileName(string path, string fallback)
            {
                if (!_skillNames.TryGetValue(path, out var name))
                    _skillNames[path] = name = ReadSkillName(path, fallback);
                return name;
            }

            internal AgentRuleConfigStatus[] InspectRules()
            {
                var agents = Path.Combine(Input.ProjectRoot, "AGENTS.md");
                var claude = Path.Combine(Input.ProjectRoot, "CLAUDE.md");
                var cursor = Path.Combine(Input.ProjectRoot, ".cursor", "rules", "upilot-unity-mcp.mdc");
                return new[] {
                    InspectRule("Codex", new[] { agents }, new[] { ExpectedRules }),
                    InspectRule("Claude Code", new[] { agents, claude }, new[] { ExpectedRules, "@AGENTS.md\n" }),
                    InspectRule("Cursor", new[] { cursor }, new[] { ExpectedRules }),
                    InspectRule("OpenCode", new[] { agents }, new[] { ExpectedRules })
                };
            }

            private AgentRuleConfigStatus InspectRule(string client, string[] paths, string[] expected)
            {
                try
                {
                    return CreateRuleStatus(client, paths,
                        paths.Select((path, i) => InspectManagedRuleFile(path, expected[i])).ToArray(), paths[0], expected,
                        Manifest.agentRulesVersion, RuleTemplatePath);
                }
                catch (Exception ex)
                {
                    Logger.ReportFailure("AGENTS", "Agent 规则检查失败；project=" + Input.ProjectRoot + "; client=" + client,
                        ex, scope: "agent-rule-inspection|" + Input.ProjectRoot + "|" + client);
                    return new AgentRuleConfigStatus(client, paths[0], AgentRuleConfigState.Error, ex.Message, paths,
                        targetVersion: Manifest.agentRulesVersion, sourcePath: RuleTemplatePath, issuePaths: paths);
                }
            }
        }
    }
}
