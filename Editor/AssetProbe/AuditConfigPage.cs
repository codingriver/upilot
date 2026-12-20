using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    public sealed class AuditConfigPage : IAuditPage
    {
        private int m_selectedIgnoreRule = -1;
        private int m_selectedWhitelistRule = -1;
        private string m_error;

        public AuditConfigPage()
        {
            CurrentResult = new AuditResultSet
            {
                Title = AuditNames.GetTitle(Mode),
                PageId = PageId,
                Mode = Mode,
                ConfigTemplateName = AuditConfigStore.ActiveTemplateName
            };
        }

        public AuditPageId PageId => AuditPageId.Configuration;
        public AuditMode Mode => AuditMode.AuditConfiguration;
        public AuditResultSet CurrentResult { get; }
        public bool IsRunning => false;
        public Action RepaintRequested { get; set; }

        public void Draw(float height)
        {
            EditorGUILayout.LabelField(AuditNames.GetTitle(Mode), EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(
                "配置模板用于统一扫描默认项、忽略规则和白名单规则。忽略规则优先于白名单；白名单启用后，未命中的结果会被过滤。",
                MessageType.Info);

            DrawTemplateToolbar();

            if (!string.IsNullOrEmpty(m_error))
            {
                EditorGUILayout.HelpBox(m_error, MessageType.Error);
            }

            AuditConfigTemplate template = AuditConfigStore.ActiveTemplate;
            EditorGUI.BeginChangeCheck();
            DrawTemplateFields(template);
            if (EditorGUI.EndChangeCheck())
            {
                AuditConfigStore.NormalizeActiveTemplate();
            }

            DrawDependencyIndexSettings(template);

            EditorGUI.BeginChangeCheck();
            DrawRuleSection("忽略规则", "命中后结果会被隐藏；如果开启“显示被忽略结果”，则会以忽略状态进入列表。", template.IgnoreRules, ref m_selectedIgnoreRule, false);
            DrawRuleSection("白名单规则", "启用白名单后，只保留命中这些规则的扫描候选和结果。", template.WhitelistRules, ref m_selectedWhitelistRule, true);

            if (EditorGUI.EndChangeCheck())
            {
                AuditConfigStore.NormalizeActiveTemplate();
            }
        }

        public void Dispose()
        {
        }

        private void DrawTemplateToolbar()
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.BeginHorizontal();
            string[] names = AuditConfigStore.GetTemplateNames();
            int activeIndex = Mathf.Clamp(AuditConfigStore.Data.ActiveTemplateIndex, 0, names.Length - 1);
            int newIndex = EditorGUILayout.Popup("当前模板", activeIndex, names);
            if (newIndex != activeIndex)
            {
                AuditConfigStore.SetActiveTemplateIndex(newIndex);
                ResetSelection();
                GUI.FocusControl(null);
            }

            if (GUILayout.Button("新建", GUILayout.Width(56f)))
            {
                AuditConfigStore.AddTemplate(new AuditConfigTemplate { Name = "新模板", Description = "自定义审计模板。" });
                ResetSelection();
                GUI.FocusControl(null);
            }

            if (GUILayout.Button("复制", GUILayout.Width(56f)))
            {
                AuditConfigTemplate clone = AuditConfigStore.ActiveTemplate.Clone(AuditConfigStore.ActiveTemplate.Name + " 副本");
                AuditConfigStore.AddTemplate(clone);
                ResetSelection();
                GUI.FocusControl(null);
            }

            using (new EditorGUI.DisabledScope(AuditConfigStore.Data.Templates.Count <= 1))
            {
                if (GUILayout.Button("删除", GUILayout.Width(56f)) &&
                    AssetProbeScrollableDialog.ShowConfirmDialog(
                        "删除审计模板", "确定删除当前审计模板？该操作只影响本机配置。", "删除", "取消"))
                {
                    AuditConfigStore.DeleteActiveTemplate();
                    ResetSelection();
                    GUI.FocusControl(null);
                }
            }
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.BeginHorizontal();
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("导入 JSON", GUILayout.Width(90f)))
            {
                ImportConfig();
            }

            if (GUILayout.Button("导出 JSON", GUILayout.Width(90f)))
            {
                ExportConfig();
            }

            if (GUILayout.Button("重置默认", GUILayout.Width(90f)) &&
                AssetProbeScrollableDialog.ShowConfirmDialog(
                    "重置审计配置", "确定恢复默认审计配置模板？当前本机配置会被覆盖。", "重置", "取消"))
            {
                AuditConfigStore.ResetDefaults();
                ResetSelection();
                GUI.FocusControl(null);
            }
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.LabelField("配置保存在本机 EditorPrefs；需要团队共享时请导出 JSON 并纳入项目约定。", EditorStyles.miniLabel);
            EditorGUILayout.EndVertical();
        }

        private static void DrawTemplateFields(AuditConfigTemplate template)
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField("模板设置", EditorStyles.boldLabel);
            template.Name = EditorGUILayout.TextField("模板名称", template.Name);
            template.Description = EditorGUILayout.TextField("说明", template.Description);
            AuditUtility.DrawAssetFolderField(ref template.DefaultScanFolder, "默认扫描目录");
            template.DefaultIncludePackages = EditorGUILayout.ToggleLeft("默认包含 Packages", template.DefaultIncludePackages);
            string[] strategyNames = { "GUID快速索引", "混合校验（推荐）", "Unity完整依赖" };
            template.DefaultDependencyScanStrategy = (DependencyScanStrategy)EditorGUILayout.Popup(
                "默认依赖解析方式", (int)template.DefaultDependencyScanStrategy, strategyNames);
            EditorGUILayout.Space(4f);
            template.EnableIgnoreRules = EditorGUILayout.ToggleLeft("启用忽略规则", template.EnableIgnoreRules);
            template.EnableWhitelistRules = EditorGUILayout.ToggleLeft("启用白名单规则", template.EnableWhitelistRules);
            using (new EditorGUI.DisabledScope(!template.EnableWhitelistRules))
            {
                template.UseWhitelistAsScanScope = EditorGUILayout.ToggleLeft("白名单同时限制扫描候选范围", template.UseWhitelistAsScanScope);
            }
            template.ShowIgnoredResults = EditorGUILayout.ToggleLeft("在结果列表中显示被过滤/忽略的结果", template.ShowIgnoredResults);
            EditorGUILayout.EndVertical();
        }

        private static void DrawDependencyIndexSettings(AuditConfigTemplate template)
        {
            DependencyIndexLocalSettings settings = AuditConfigStore.DependencyIndexSettings;
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField("窗口会话 GUID 索引", EditorStyles.boldLabel);
            EditorGUILayout.LabelField("首次依赖分析时按需建立；窗口打开期间复用，资源变化或关闭 AssetProbe 后自动释放。",
                EditorStyles.wordWrappedMiniLabel);

            EditorGUI.BeginChangeCheck();
            settings.AutomaticWorkerCount = EditorGUILayout.ToggleLeft("自动选择并发数", settings.AutomaticWorkerCount);
            using (new EditorGUI.DisabledScope(settings.AutomaticWorkerCount))
            {
                settings.MaxWorkerCount = EditorGUILayout.IntSlider("最大工作线程", settings.MaxWorkerCount, 1, 32);
            }
            settings.FallbackToUnity = EditorGUILayout.ToggleLeft("不支持的来源资源回退 Unity API", settings.FallbackToUnity);
            if (EditorGUI.EndChangeCheck())
            {
                AuditConfigStore.SaveDependencyIndexSettings();
            }

            DependencyGuidIndexStatus status = DependencyGuidIndexService.GetStatus(
                template.DefaultScanFolder, template.DefaultIncludePackages);
            string statusText = status.State;
            if (status.State == "已就绪")
            {
                statusText += $" · 资产 {status.AssetCount} · 文本 {status.TextAssetCount} · 引用 {status.ReferenceCount}";
            }
            else if (status.TotalCount > 0)
            {
                statusText += $" · {status.ProcessedCount}/{status.TotalCount}";
            }
            EditorGUILayout.LabelField("索引状态：" + statusText, EditorStyles.miniLabel);

            EditorGUILayout.BeginHorizontal();
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("下次检查重建", GUILayout.Width(100f)))
            {
                DependencyGuidIndexService.MarkDirty(template.DefaultScanFolder, template.DefaultIncludePackages);
            }
            if (GUILayout.Button("释放临时索引", GUILayout.Width(100f)))
            {
                DependencyGuidIndexService.MarkAllDirty();
            }
            EditorGUILayout.EndHorizontal();
            EditorGUILayout.LabelField("不会写入 Library 持久缓存；并发与回退设置也不会随模板 JSON 导入或导出。",
                EditorStyles.miniLabel);
            EditorGUILayout.EndVertical();
        }

        private void DrawRuleSection(string title, string description, List<AuditConfigRule> rules, ref int selectedIndex, bool whitelist)
        {
            if (rules == null) return;
            selectedIndex = NormalizeIndex(selectedIndex, rules.Count);

            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.LabelField(title, EditorStyles.boldLabel);
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("添加", GUILayout.Width(56f)))
            {
                rules.Add(CreateDefaultRule(whitelist, rules.Count + 1));
                selectedIndex = rules.Count - 1;
                AuditConfigStore.NormalizeActiveTemplate();
                GUI.FocusControl(null);
            }

            using (new EditorGUI.DisabledScope(selectedIndex < 0))
            {
                if (GUILayout.Button("复制", GUILayout.Width(56f)))
                {
                    rules.Insert(selectedIndex + 1, rules[selectedIndex].Clone());
                    selectedIndex++;
                    AuditConfigStore.NormalizeActiveTemplate();
                    GUI.FocusControl(null);
                }

                if (GUILayout.Button("删除", GUILayout.Width(56f)))
                {
                    rules.RemoveAt(selectedIndex);
                    selectedIndex = NormalizeIndex(selectedIndex, rules.Count);
                    AuditConfigStore.NormalizeActiveTemplate();
                    GUI.FocusControl(null);
                }
            }
            EditorGUILayout.EndHorizontal();
            EditorGUILayout.LabelField(description, EditorStyles.miniLabel);

            DrawRuleRows(rules, ref selectedIndex);
            DrawRuleMoveToolbar(rules, ref selectedIndex);
            DrawSelectedRuleEditor(rules, selectedIndex);
            EditorGUILayout.EndVertical();
        }

        private static void DrawRuleRows(List<AuditConfigRule> rules, ref int selectedIndex)
        {
            if (rules.Count == 0)
            {
                EditorGUILayout.HelpBox("暂无规则。", MessageType.None);
                return;
            }

            for (int i = 0; i < rules.Count; i++)
            {
                AuditConfigRule rule = rules[i];
                Rect row = EditorGUILayout.GetControlRect(false, 24f);
                bool selected = i == selectedIndex;
                if (selected)
                {
                    EditorGUI.DrawRect(row, EditorGUIUtility.isProSkin
                        ? new Color(0.16f, 0.35f, 0.52f)
                        : new Color(0.58f, 0.76f, 0.92f));
                }

                Rect toggleRect = new Rect(row.x + 4f, row.y + 3f, 18f, 18f);
                Rect labelRect = new Rect(row.x + 26f, row.y + 2f, row.width - 30f, 20f);
                rule.Enabled = EditorGUI.Toggle(toggleRect, rule.Enabled);

                string label = $"{i + 1}. {rule.DisplayName}  [{GetTargetLabel(rule.Target)} / {GetMatchLabel(rule.MatchType)}]  {rule.Pattern}";
                if (GUI.Button(labelRect, new GUIContent(label, rule.Note), EditorStyles.label))
                {
                    selectedIndex = i;
                    GUI.FocusControl(null);
                }

                if (Event.current.type == EventType.ContextClick && row.Contains(Event.current.mousePosition))
                {
                    selectedIndex = i;
                    ShowRuleContextMenu(rule);
                    Event.current.Use();
                }
            }
        }

        private static void ShowRuleContextMenu(AuditConfigRule rule)
        {
            if (rule == null) return;

            GenericMenu menu = new GenericMenu();
            menu.AddItem(new GUIContent("复制规则行"), false,
                () => EditorGUIUtility.systemCopyBuffer = BuildRuleCopyText(rule));
            menu.AddItem(new GUIContent("复制匹配内容"), false,
                () => EditorGUIUtility.systemCopyBuffer = rule.Pattern ?? string.Empty);
            menu.AddItem(new GUIContent("复制规则说明"), false,
                () => EditorGUIUtility.systemCopyBuffer = rule.Note ?? string.Empty);
            menu.ShowAsContext();
        }

        private static string BuildRuleCopyText(AuditConfigRule rule)
        {
            return string.Join("\t", new[]
            {
                rule.Enabled ? "启用" : "禁用",
                rule.DisplayName ?? string.Empty,
                GetTargetLabel(rule.Target),
                GetMatchLabel(rule.MatchType),
                rule.Pattern ?? string.Empty,
                rule.Note ?? string.Empty
            }.Select(value => (value ?? string.Empty).Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ')));
        }

        private static void DrawRuleMoveToolbar(List<AuditConfigRule> rules, ref int selectedIndex)
        {
            EditorGUILayout.BeginHorizontal();
            GUILayout.FlexibleSpace();
            using (new EditorGUI.DisabledScope(selectedIndex <= 0))
            {
                if (GUILayout.Button("上移", GUILayout.Width(56f)))
                {
                    Swap(rules, selectedIndex, selectedIndex - 1);
                    selectedIndex--;
                    AuditConfigStore.NormalizeActiveTemplate();
                    GUI.FocusControl(null);
                }
            }

            using (new EditorGUI.DisabledScope(selectedIndex < 0 || selectedIndex >= rules.Count - 1))
            {
                if (GUILayout.Button("下移", GUILayout.Width(56f)))
                {
                    Swap(rules, selectedIndex, selectedIndex + 1);
                    selectedIndex++;
                    AuditConfigStore.NormalizeActiveTemplate();
                    GUI.FocusControl(null);
                }
            }
            EditorGUILayout.EndHorizontal();
        }

        private static void DrawSelectedRuleEditor(List<AuditConfigRule> rules, int selectedIndex)
        {
            if (selectedIndex < 0 || selectedIndex >= rules.Count) return;
            AuditConfigRule rule = rules[selectedIndex];

            EditorGUILayout.Space(4f);
            EditorGUILayout.LabelField("规则编辑", EditorStyles.boldLabel);
            rule.Enabled = EditorGUILayout.Toggle("启用", rule.Enabled);
            rule.Name = EditorGUILayout.TextField("名称", rule.Name);
            rule.Target = (AuditRuleTarget)EditorGUILayout.EnumPopup("匹配字段", rule.Target);
            rule.MatchType = (AuditRuleMatchType)EditorGUILayout.EnumPopup("匹配方式", rule.MatchType);
            rule.Pattern = EditorGUILayout.TextField("匹配内容", rule.Pattern);
            rule.MatchCase = EditorGUILayout.Toggle("区分大小写", rule.MatchCase);
            rule.Note = EditorGUILayout.TextField("备注", rule.Note);
            EditorGUILayout.HelpBox(GetRuleHelp(rule), MessageType.None);
        }

        private void ImportConfig()
        {
            m_error = null;
            string path = EditorUtility.OpenFilePanel("导入审计配置", Directory.GetParent(Application.dataPath)?.FullName ?? Application.dataPath, "json");
            if (string.IsNullOrEmpty(path)) return;

            if (!AuditConfigStore.ImportFromFile(path, out string error))
            {
                m_error = error;
            }
            ResetSelection();
            RepaintRequested?.Invoke();
        }

        private void ExportConfig()
        {
            m_error = null;
            string defaultPath = AuditConfigStore.GetDefaultExportPath();
            string path = EditorUtility.SaveFilePanel("导出审计配置", Path.GetDirectoryName(defaultPath), Path.GetFileNameWithoutExtension(defaultPath), "json");
            if (string.IsNullOrEmpty(path)) return;

            AuditConfigStore.ExportToFile(path);
        }

        private void ResetSelection()
        {
            m_selectedIgnoreRule = -1;
            m_selectedWhitelistRule = -1;
        }

        private static AuditConfigRule CreateDefaultRule(bool whitelist, int index)
        {
            return new AuditConfigRule
            {
                Name = whitelist ? $"白名单规则 {index}" : $"忽略规则 {index}",
                Target = AuditRuleTarget.AssetPath,
                MatchType = AuditRuleMatchType.Contains,
                Pattern = whitelist ? "Assets/" : string.Empty,
                Note = whitelist ? "命中后保留结果。" : "命中后过滤结果。"
            };
        }

        private static int NormalizeIndex(int index, int count)
        {
            if (count <= 0) return -1;
            return Mathf.Clamp(index, 0, count - 1);
        }

        private static void Swap<T>(List<T> list, int a, int b)
        {
            T temp = list[a];
            list[a] = list[b];
            list[b] = temp;
        }

        private static string GetRuleHelp(AuditConfigRule rule)
        {
            if (rule == null) return string.Empty;
            switch (rule.MatchType)
            {
                case AuditRuleMatchType.Wildcard:
                    return "通配符支持 * 和 ?，例如 Assets/UI/*.prefab。";
                case AuditRuleMatchType.Regex:
                    return "正则表达式错误时会按未命中处理，不会中断扫描。";
                case AuditRuleMatchType.StartsWith:
                    return "路径前缀建议使用 / 分隔，例如 Assets/Game/。";
                default:
                    return "规则会在扫描候选和结果入表时生效；忽略规则优先级高于白名单。";
            }
        }

        private static string GetTargetLabel(AuditRuleTarget target)
        {
            switch (target)
            {
                case AuditRuleTarget.AssetPath: return "资源路径";
                case AuditRuleTarget.ScenePath: return "场景路径";
                case AuditRuleTarget.HierarchyPath: return "物体路径";
                case AuditRuleTarget.ComponentType: return "组件";
                case AuditRuleTarget.ResultType: return "类型";
                case AuditRuleTarget.Name: return "名称";
                case AuditRuleTarget.Detail: return "详情";
                case AuditRuleTarget.DependencyPath: return "依赖链";
                case AuditRuleTarget.LayerTag: return "Layer/Tag";
                default: return "任意字段";
            }
        }

        private static string GetMatchLabel(AuditRuleMatchType matchType)
        {
            switch (matchType)
            {
                case AuditRuleMatchType.StartsWith: return "前缀";
                case AuditRuleMatchType.EndsWith: return "后缀";
                case AuditRuleMatchType.Equals: return "等于";
                case AuditRuleMatchType.Wildcard: return "通配符";
                case AuditRuleMatchType.Regex: return "正则";
                default: return "包含";
            }
        }
    }
}
