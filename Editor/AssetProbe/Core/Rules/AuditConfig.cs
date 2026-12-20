using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    public enum AuditRuleTarget
    {
        Any,
        AssetPath,
        ScenePath,
        HierarchyPath,
        ComponentType,
        ResultType,
        Name,
        Detail,
        DependencyPath,
        LayerTag
    }

    public enum AuditRuleMatchType
    {
        Contains,
        StartsWith,
        EndsWith,
        Equals,
        Wildcard,
        Regex
    }

    [Serializable]
    public sealed class AuditConfigRule
    {
        public bool Enabled = true;
        public string Name = "新规则";
        public AuditRuleTarget Target = AuditRuleTarget.Any;
        public AuditRuleMatchType MatchType = AuditRuleMatchType.Contains;
        public string Pattern = string.Empty;
        public bool MatchCase;
        public string Note = string.Empty;

        public string DisplayName
        {
            get
            {
                string name = string.IsNullOrWhiteSpace(Name) ? "未命名规则" : Name.Trim();
                return Enabled ? name : name + "（停用）";
            }
        }

        public AuditConfigRule Clone()
        {
            return new AuditConfigRule
            {
                Enabled = Enabled,
                Name = Name,
                Target = Target,
                MatchType = MatchType,
                Pattern = Pattern,
                MatchCase = MatchCase,
                Note = Note
            };
        }
    }

    [Serializable]
    public sealed class AuditConfigTemplate
    {
        public string Name = "默认模板";
        public string Description = string.Empty;
        public string DefaultScanFolder = "Assets";
        public bool DefaultIncludePackages;
        public DependencyScanStrategy DefaultDependencyScanStrategy = DependencyScanStrategy.Hybrid;
        public bool EnableIgnoreRules = true;
        public bool EnableWhitelistRules;
        public bool UseWhitelistAsScanScope = true;
        public bool ShowIgnoredResults;
        public List<AuditConfigRule> IgnoreRules = new List<AuditConfigRule>();
        public List<AuditConfigRule> WhitelistRules = new List<AuditConfigRule>();

        public AuditConfigTemplate Clone(string newName)
        {
            var clone = new AuditConfigTemplate
            {
                Name = string.IsNullOrEmpty(newName) ? Name + " 副本" : newName,
                Description = Description,
                DefaultScanFolder = DefaultScanFolder,
                DefaultIncludePackages = DefaultIncludePackages,
                DefaultDependencyScanStrategy = DefaultDependencyScanStrategy,
                EnableIgnoreRules = EnableIgnoreRules,
                EnableWhitelistRules = EnableWhitelistRules,
                UseWhitelistAsScanScope = UseWhitelistAsScanScope,
                ShowIgnoredResults = ShowIgnoredResults
            };

            for (int i = 0; i < IgnoreRules.Count; i++) clone.IgnoreRules.Add(IgnoreRules[i].Clone());
            for (int i = 0; i < WhitelistRules.Count; i++) clone.WhitelistRules.Add(WhitelistRules[i].Clone());
            return clone;
        }
    }

    [Serializable]
    public sealed class AuditConfigData
    {
        public int Version = 3;
        public int ActiveTemplateIndex;
        public List<AuditConfigTemplate> Templates = new List<AuditConfigTemplate>();
    }

    [Serializable]
    public sealed class DependencyIndexLocalSettings
    {
        public bool AutomaticWorkerCount = true;
        public int MaxWorkerCount = 8;
        public bool FallbackToUnity = true;

        public DependencyIndexLocalSettings Clone()
        {
            return new DependencyIndexLocalSettings
            {
                AutomaticWorkerCount = AutomaticWorkerCount,
                MaxWorkerCount = MaxWorkerCount,
                FallbackToUnity = FallbackToUnity
            };
        }
    }

    public static class AuditConfigStore
    {
        private const string EditorPrefsKey = "AssetProbe.Config.v1";
        private const string DependencyIndexEditorPrefsKey = "AssetProbe.DependencyIndex.Local.v1";
        private const string DefaultConfigFileName = "AssetProbeConfig.json";

        private static AuditConfigData s_data;
        private static DependencyIndexLocalSettings s_dependencyIndexSettings;

        public static event Action Changed;

        public static AuditConfigData Data
        {
            get
            {
                EnsureLoaded();
                return s_data;
            }
        }

        public static AuditConfigTemplate ActiveTemplate
        {
            get
            {
                EnsureLoaded();
                Normalize(s_data);
                return s_data.Templates[Mathf.Clamp(s_data.ActiveTemplateIndex, 0, s_data.Templates.Count - 1)];
            }
        }

        public static string ActiveTemplateName => ActiveTemplate.Name;

        public static string DefaultScanFolder
        {
            get
            {
                string folder = ActiveTemplate.DefaultScanFolder;
                return string.IsNullOrWhiteSpace(folder) ? "Assets" : folder;
            }
        }

        public static bool DefaultIncludePackages => ActiveTemplate.DefaultIncludePackages;

        public static DependencyScanStrategy DefaultDependencyScanStrategy =>
            ActiveTemplate.DefaultDependencyScanStrategy;

        public static DependencyIndexLocalSettings DependencyIndexSettings
        {
            get
            {
                EnsureDependencyIndexSettingsLoaded();
                return s_dependencyIndexSettings;
            }
        }

        public static bool ShowIgnoredResults => ActiveTemplate.ShowIgnoredResults;

        public static void SetActiveTemplateIndex(int index)
        {
            EnsureLoaded();
            s_data.ActiveTemplateIndex = Mathf.Clamp(index, 0, Mathf.Max(0, s_data.Templates.Count - 1));
            Save();
        }

        public static void AddTemplate(AuditConfigTemplate template)
        {
            EnsureLoaded();
            Normalize(s_data);
            s_data.Templates.Add(template ?? CreateBlankTemplate());
            s_data.ActiveTemplateIndex = s_data.Templates.Count - 1;
            Save();
        }

        public static void DeleteActiveTemplate()
        {
            EnsureLoaded();
            Normalize(s_data);
            if (s_data.Templates.Count <= 1) return;

            s_data.Templates.RemoveAt(Mathf.Clamp(s_data.ActiveTemplateIndex, 0, s_data.Templates.Count - 1));
            s_data.ActiveTemplateIndex = Mathf.Clamp(s_data.ActiveTemplateIndex, 0, s_data.Templates.Count - 1);
            Save();
        }

        public static void ResetDefaults()
        {
            s_data = CreateDefaultData();
            Save();
        }

        public static void Save()
        {
            EnsureLoaded();
            Normalize(s_data);
            string json = JsonUtility.ToJson(s_data, true);
            EditorPrefs.SetString(EditorPrefsKey, json);
            Changed?.Invoke();
        }

        public static void SaveDependencyIndexSettings()
        {
            EnsureDependencyIndexSettingsLoaded();
            Normalize(s_dependencyIndexSettings);
            EditorPrefs.SetString(DependencyIndexEditorPrefsKey, JsonUtility.ToJson(s_dependencyIndexSettings, true));
            DependencyGuidIndexService.MarkAllDirty();
            Changed?.Invoke();
        }

        public static void ExportToFile(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            EnsureLoaded();
            Normalize(s_data);
            File.WriteAllText(path, JsonUtility.ToJson(s_data, true), new UTF8Encoding(true));
            AssetDatabase.Refresh();
        }

        public static bool ImportFromFile(string path, out string error)
        {
            error = null;
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                error = "配置文件不存在。";
                return false;
            }

            try
            {
                AuditConfigData imported = JsonUtility.FromJson<AuditConfigData>(File.ReadAllText(path, Encoding.UTF8));
                Normalize(imported);
                s_data = imported;
                Save();
                return true;
            }
            catch (Exception exception)
            {
                error = exception.Message;
                return false;
            }
        }

        public static bool ShouldScanAssetPath(string assetPath, out string ruleName, AuditConfigTemplate frozenTemplate = null)
        {
            ruleName = null;
            if (string.IsNullOrEmpty(assetPath)) return false;

            AuditConfigTemplate template = frozenTemplate ?? ActiveTemplate;
            AuditResultItem item = CreateAssetPathItem(assetPath);
            if (template.EnableIgnoreRules && TryMatch(template.IgnoreRules, item, out AuditConfigRule ignoreRule))
            {
                ruleName = ignoreRule.DisplayName;
                return false;
            }

            if (template.EnableWhitelistRules && template.UseWhitelistAsScanScope &&
                !TryMatch(template.WhitelistRules, item, out AuditConfigRule whitelistRule))
            {
                ruleName = "未命中白名单";
                return false;
            }

            return true;
        }

        public static bool ShouldScanGameObject(GameObject gameObject, out string ruleName, AuditConfigTemplate frozenTemplate = null)
        {
            ruleName = null;
            if (gameObject == null) return false;

            AuditConfigTemplate template = frozenTemplate ?? ActiveTemplate;
            if (!template.EnableIgnoreRules && !template.EnableWhitelistRules) return true;

            var item = new AuditResultItem
            {
                ResultType = "GameObject",
                Name = gameObject.name,
                SceneName = gameObject.scene.IsValid() ? gameObject.scene.name : string.Empty,
                HierarchyPath = AuditUtility.GetAssetRelativeHierarchyPath(gameObject.transform),
                Layer = LayerMask.LayerToName(gameObject.layer),
                Tag = gameObject.tag,
                Object = gameObject
            };

            if (template.EnableIgnoreRules && TryMatch(template.IgnoreRules, item, out AuditConfigRule ignoreRule))
            {
                ruleName = ignoreRule.DisplayName;
                return false;
            }

            if (template.EnableWhitelistRules && template.UseWhitelistAsScanScope &&
                !TryMatch(template.WhitelistRules, item, out AuditConfigRule whitelistRule))
            {
                ruleName = "未命中白名单";
                return false;
            }

            return true;
        }

        public static bool ShouldIncludeResult(AuditMode mode, AuditResultItem item, out string ruleName, AuditConfigTemplate frozenTemplate = null)
        {
            ruleName = null;
            if (item == null) return false;

            AuditConfigTemplate template = frozenTemplate ?? ActiveTemplate;
            if (!template.EnableIgnoreRules && !template.EnableWhitelistRules) return true;

            if (template.EnableIgnoreRules && TryMatch(template.IgnoreRules, item, out AuditConfigRule ignoreRule))
            {
                ruleName = ignoreRule.DisplayName;
                return false;
            }

            if (template.EnableWhitelistRules && !TryMatch(template.WhitelistRules, item, out AuditConfigRule whitelistRule))
            {
                ruleName = "未命中白名单";
                return false;
            }

            return true;
        }

        public static string[] GetTemplateNames()
        {
            EnsureLoaded();
            Normalize(s_data);
            var names = new string[s_data.Templates.Count];
            for (int i = 0; i < s_data.Templates.Count; i++)
            {
                names[i] = string.IsNullOrWhiteSpace(s_data.Templates[i].Name)
                    ? $"模板 {i + 1}"
                    : s_data.Templates[i].Name;
            }

            return names;
        }

        public static void NormalizeActiveTemplate()
        {
            EnsureLoaded();
            Normalize(s_data);
            Save();
        }

        public static string GetDefaultExportPath()
        {
            string root = Directory.GetParent(Application.dataPath)?.FullName ?? Application.dataPath;
            return Path.Combine(root, DefaultConfigFileName);
        }

        private static void EnsureLoaded()
        {
            if (s_data != null) return;

            string json = EditorPrefs.GetString(EditorPrefsKey, string.Empty);
            if (!string.IsNullOrEmpty(json))
            {
                try
                {
                    s_data = JsonUtility.FromJson<AuditConfigData>(json);
                }
                catch
                {
                    s_data = null;
                }
            }

            if (s_data == null)
            {
                s_data = CreateDefaultData();
                Save();
            }
            else
            {
                Migrate(s_data);
                Normalize(s_data);
            }
        }

        private static void EnsureDependencyIndexSettingsLoaded()
        {
            if (s_dependencyIndexSettings != null) return;
            string json = EditorPrefs.GetString(DependencyIndexEditorPrefsKey, string.Empty);
            if (!string.IsNullOrEmpty(json))
            {
                try
                {
                    s_dependencyIndexSettings = JsonUtility.FromJson<DependencyIndexLocalSettings>(json);
                }
                catch
                {
                    s_dependencyIndexSettings = null;
                }
            }

            if (s_dependencyIndexSettings == null) s_dependencyIndexSettings = new DependencyIndexLocalSettings();
            Normalize(s_dependencyIndexSettings);
        }

        private static void Migrate(AuditConfigData data)
        {
            if (data.Version < 2)
            {
                if (data.Templates != null)
                {
                    for (int i = 0; i < data.Templates.Count; i++)
                    {
                        if (data.Templates[i] != null)
                        {
                            data.Templates[i].DefaultDependencyScanStrategy = DependencyScanStrategy.Hybrid;
                        }
                    }
                }
                data.Version = 2;
            }

            if (data.Version < 3)
            {
                if (data.Templates != null)
                {
                    for (int templateIndex = 0; templateIndex < data.Templates.Count; templateIndex++)
                    {
                        AuditConfigTemplate template = data.Templates[templateIndex];
                        if (template?.WhitelistRules == null) continue;

                        for (int ruleIndex = 0; ruleIndex < template.WhitelistRules.Count; ruleIndex++)
                        {
                            AuditConfigRule rule = template.WhitelistRules[ruleIndex];
                            if (rule == null || rule.Target != AuditRuleTarget.HierarchyPath ||
                                !string.Equals(rule.Pattern, ":/", StringComparison.Ordinal))
                            {
                                continue;
                            }

                            rule.MatchType = AuditRuleMatchType.Regex;
                            rule.Pattern = ".+";
                            rule.Note = "场景对象结果通常没有资产路径，需要靠物体路径保留。";
                        }
                    }
                }
                data.Version = 3;
            }
        }

        private static void Normalize(AuditConfigData data)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            Migrate(data);
            if (data.Templates == null) data.Templates = new List<AuditConfigTemplate>();
            if (data.Templates.Count == 0) data.Templates.Add(CreateDefaultTemplate());

            for (int i = 0; i < data.Templates.Count; i++)
            {
                Normalize(data.Templates[i]);
            }

            data.ActiveTemplateIndex = Mathf.Clamp(data.ActiveTemplateIndex, 0, data.Templates.Count - 1);
        }

        private static void Normalize(AuditConfigTemplate template)
        {
            if (template == null) return;
            if (string.IsNullOrWhiteSpace(template.Name)) template.Name = "未命名模板";
            template.DefaultScanFolder = AuditScanUtility.NormalizeAssetFolder(template.DefaultScanFolder);
            if (template.IgnoreRules == null) template.IgnoreRules = new List<AuditConfigRule>();
            if (template.WhitelistRules == null) template.WhitelistRules = new List<AuditConfigRule>();
            if (!Enum.IsDefined(typeof(DependencyScanStrategy), template.DefaultDependencyScanStrategy))
            {
                template.DefaultDependencyScanStrategy = DependencyScanStrategy.Hybrid;
            }
            NormalizeRules(template.IgnoreRules);
            NormalizeRules(template.WhitelistRules);
        }

        private static void Normalize(DependencyIndexLocalSettings settings)
        {
            settings.MaxWorkerCount = Mathf.Clamp(settings.MaxWorkerCount, 1, 32);
        }

        private static void NormalizeRules(List<AuditConfigRule> rules)
        {
            for (int i = rules.Count - 1; i >= 0; i--)
            {
                if (rules[i] == null)
                {
                    rules.RemoveAt(i);
                    continue;
                }

                if (string.IsNullOrWhiteSpace(rules[i].Name)) rules[i].Name = $"规则 {i + 1}";
                if (rules[i].Pattern == null) rules[i].Pattern = string.Empty;
                if (rules[i].Note == null) rules[i].Note = string.Empty;
            }
        }

        private static bool TryMatch(List<AuditConfigRule> rules, AuditResultItem item, out AuditConfigRule matchedRule)
        {
            matchedRule = null;
            if (rules == null || item == null) return false;

            for (int i = 0; i < rules.Count; i++)
            {
                AuditConfigRule rule = rules[i];
                if (rule == null || !rule.Enabled || string.IsNullOrWhiteSpace(rule.Pattern)) continue;
                if (!Matches(rule, item)) continue;

                matchedRule = rule;
                return true;
            }

            return false;
        }

        private static bool Matches(AuditConfigRule rule, AuditResultItem item)
        {
            foreach (string value in EnumerateTargetValues(rule.Target, item))
            {
                if (MatchValue(value, rule.Pattern, rule.MatchType, rule.MatchCase)) return true;
            }

            return false;
        }

        private static IEnumerable<string> EnumerateTargetValues(AuditRuleTarget target, AuditResultItem item)
        {
            switch (target)
            {
                case AuditRuleTarget.AssetPath:
                    yield return item.AssetPath;
                    yield break;
                case AuditRuleTarget.ScenePath:
                    yield return item.ScenePath;
                    yield return item.SceneName;
                    yield break;
                case AuditRuleTarget.HierarchyPath:
                    yield return item.HierarchyPath;
                    yield break;
                case AuditRuleTarget.ComponentType:
                    yield return item.ComponentType;
                    yield break;
                case AuditRuleTarget.ResultType:
                    yield return item.ResultType;
                    yield break;
                case AuditRuleTarget.Name:
                    yield return item.Name;
                    yield break;
                case AuditRuleTarget.Detail:
                    yield return item.Detail;
                    yield break;
                case AuditRuleTarget.DependencyPath:
                    yield return item.DependencyPath;
                    yield break;
                case AuditRuleTarget.LayerTag:
                    yield return item.Layer;
                    yield return item.Tag;
                    yield break;
                default:
                    yield return item.SearchText;
                    yield break;
            }
        }

        private static bool MatchValue(string value, string pattern, AuditRuleMatchType matchType, bool matchCase)
        {
            if (string.IsNullOrEmpty(value) || string.IsNullOrEmpty(pattern)) return false;
            StringComparison comparison = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            switch (matchType)
            {
                case AuditRuleMatchType.StartsWith:
                    return value.StartsWith(pattern, comparison);
                case AuditRuleMatchType.EndsWith:
                    return value.EndsWith(pattern, comparison);
                case AuditRuleMatchType.Equals:
                    return string.Equals(value, pattern, comparison);
                case AuditRuleMatchType.Wildcard:
                    return WildcardMatch(value, pattern, matchCase);
                case AuditRuleMatchType.Regex:
                    return RegexMatch(value, pattern, matchCase);
                default:
                    return value.IndexOf(pattern, comparison) >= 0;
            }
        }

        private static bool WildcardMatch(string value, string pattern, bool matchCase)
        {
            string regex = "^" + Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$";
            return RegexMatch(value, regex, matchCase);
        }

        private static bool RegexMatch(string value, string pattern, bool matchCase)
        {
            try
            {
                RegexOptions options = RegexOptions.CultureInvariant;
                if (!matchCase) options |= RegexOptions.IgnoreCase;
                return Regex.IsMatch(value, pattern, options, TimeSpan.FromMilliseconds(100));
            }
            catch (Exception exception)
            {
                throw new ArgumentException("审计规则正则无效或超过匹配预算。", exception);
            }
        }

        private static AuditResultItem CreateAssetPathItem(string assetPath)
        {
            return new AuditResultItem
            {
                ResultType = AuditUtility.GetTypeNameFromPath(assetPath),
                Name = Path.GetFileName(assetPath),
                AssetPath = assetPath,
                ScenePath = assetPath.EndsWith(".unity", StringComparison.OrdinalIgnoreCase) ? assetPath : string.Empty,
                DependencyPath = assetPath
            };
        }

        private static AuditConfigData CreateDefaultData()
        {
            return new AuditConfigData
            {
                Version = 3,
                ActiveTemplateIndex = 0,
                Templates =
                {
                    CreateDefaultTemplate(),
                    CreatePrefabTemplate(),
                    CreateSceneTemplate()
                }
            };
        }

        private static AuditConfigTemplate CreateDefaultTemplate()
        {
            var template = new AuditConfigTemplate
            {
                Name = "默认全量审计",
                Description = "默认扫描 Assets，跳过常见缓存、构建和临时目录；白名单默认关闭。",
                DefaultScanFolder = "Assets",
                DefaultIncludePackages = false,
                EnableIgnoreRules = true,
                EnableWhitelistRules = false,
                UseWhitelistAsScanScope = true,
                ShowIgnoredResults = false
            };

            AddIgnoreRule(template, "忽略 Library", "Library/");
            AddIgnoreRule(template, "忽略 Temp", "Temp/");
            AddIgnoreRule(template, "忽略 Logs", "Logs/");
            AddIgnoreRule(template, "忽略 obj", "obj/");
            AddIgnoreRule(template, "忽略 Build", "Build/");
            AddIgnoreRule(template, "忽略 Builds", "Builds/");
            AddIgnoreRule(template, "忽略 CrashReports", "CrashReports/");
            AddIgnoreRule(template, "忽略 UserSettings", "UserSettings/");
            return template;
        }

        private static AuditConfigTemplate CreatePrefabTemplate()
        {
            var template = CreateDefaultTemplate().Clone("Prefab 专项模板");
            template.Description = "用于 Prefab 专项巡检：只输出 Prefab 资产相关结果。";
            template.EnableWhitelistRules = true;
            template.WhitelistRules.Clear();
            template.WhitelistRules.Add(new AuditConfigRule
            {
                Name = "只看 Prefab",
                Target = AuditRuleTarget.AssetPath,
                MatchType = AuditRuleMatchType.EndsWith,
                Pattern = ".prefab",
                Note = "适合 Prefab 嵌套、变体和覆盖检查。"
            });
            return template;
        }

        private static AuditConfigTemplate CreateSceneTemplate()
        {
            var template = CreateDefaultTemplate().Clone("Scene 专项模板");
            template.Description = "用于 Scene 专项巡检：只输出场景资产或场景层级路径相关结果。";
            template.EnableWhitelistRules = true;
            template.WhitelistRules.Clear();
            template.WhitelistRules.Add(new AuditConfigRule
            {
                Name = "只看 Scene 资产",
                Target = AuditRuleTarget.ScenePath,
                MatchType = AuditRuleMatchType.Contains,
                Pattern = ".unity",
                Note = "适合场景引用、Missing 和对象统计。"
            });
            template.WhitelistRules.Add(new AuditConfigRule
            {
                Name = "保留场景物体路径",
                Target = AuditRuleTarget.HierarchyPath,
                MatchType = AuditRuleMatchType.Regex,
                Pattern = ".+",
                Note = "场景对象结果通常没有资产路径，需要靠物体路径保留。"
            });
            return template;
        }

        private static AuditConfigTemplate CreateBlankTemplate()
        {
            return new AuditConfigTemplate
            {
                Name = "新模板",
                Description = "自定义审计规则模板。",
                DefaultScanFolder = "Assets",
                EnableIgnoreRules = true
            };
        }

        private static void AddIgnoreRule(AuditConfigTemplate template, string name, string startsWith)
        {
            template.IgnoreRules.Add(new AuditConfigRule
            {
                Name = name,
                Target = AuditRuleTarget.AssetPath,
                MatchType = AuditRuleMatchType.StartsWith,
                Pattern = startsWith
            });
        }
    }
}
