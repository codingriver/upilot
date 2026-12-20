using System;
using System.Collections.Generic;
using System.Linq;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowManagementWindow
    {
        private readonly Dictionary<FlowSourceCatalogFile, CatalogTreeNode> _catalogTrees = new();
        internal static string DisplayTitle(string subtitle, string fallback) => string.IsNullOrWhiteSpace(subtitle) ? fallback : subtitle.Trim();

        internal static string AcceptedCaseTitle(FlowPlan plan, string caseId, string selectionId) =>
            AcceptedCaseTitle(plan, caseId, selectionId, " / ", out _);

        private static string AcceptedCaseTitle(FlowPlan plan, string caseId, string selectionId, string separator, out string shortTitle)
        {
            string caseSubtitle = plan?.Cases.FirstOrDefault(item => item.CaseId == caseId)?.Subtitle;
            string title = DisplayTitle(caseSubtitle, caseId ?? DisplayTitle(plan?.Subtitle, plan?.Name ?? "Flow"));
            var selection = plan?.Suite.Selection.FirstOrDefault(item => item.CaseId == caseId && item.SelectionId == selectionId);
            string row = DisplayTitle(selection?.Subtitle, selectionId);
            shortTitle = row ?? title;
            return string.IsNullOrEmpty(row) || row == title ? title : title + separator + row;
        }

        private CatalogTreeNode CatalogTree(FlowSourceCatalogFile file)
        {
            if (!_catalogTrees.TryGetValue(file, out var tree)) _catalogTrees.Add(file, tree = BuildCatalogTree(file, _catalogMode));
            return tree;
        }

        // Display-only projection. Neither tree construction nor selection validates a plan.
        internal sealed class CatalogTreeNode
        {
            internal string Key, InspectKey, Title, ShortTitle, CaseId = "", SelectionId;
            internal string TypePrefix;
            internal string ListTitle => ShortTitle ?? Title;
            internal string[] RunIds = Array.Empty<string>();
            internal CatalogTreeNode[] Children = Array.Empty<CatalogTreeNode>();
            internal bool DefaultExpanded = true;
            internal int? DefinitionCount;
            internal int Tier;
            internal bool SelectionLeaf, DefaultCase, SourceLeaf, SuiteRoot, SuiteMember;
        }

        // selectionCase[...] is a display placeholder for a referenced but absent definition.
        // Keep it visible, without counting it as an authored Case (also works with existing caches).
        private static bool IsAuthoredCase(FlowSourcePreviewCase item) =>
            item.key?.StartsWith("selectionCase[", StringComparison.Ordinal) != true;

        internal static int? CatalogDefinitionCount(FlowSourceCatalogFile file)
        {
            if (file.validationPending || file.preview?.diagnostics.Any(item => item.severity == "error") == true) return null;
            if (file.preview != null) return file.preview.cases.Count(IsAuthoredCase);
            return file.validation?.document?.caseIds?.Length;
        }

        internal static string CatalogSummary(FlowSourceCatalogFile[] files)
        {
            int code = files.Count(file => file.csharpSource != null);
            var documents = files.Where(file => file.csharpSource == null).ToArray();
            int json = documents.Count(file => string.Equals(file.sourceFormat, "json", StringComparison.OrdinalIgnoreCase)
                || file.sourcePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase));
            int unknown = documents.Count(file => !CatalogDefinitionCount(file).HasValue);
            int codeUnknown = files.Count(file => file.csharpSource != null && !CatalogDefinitionCount(file).HasValue);
            string summary = files.Length + " 个来源（JSON " + json + "、YAML " + (documents.Length - json) + "、C# 入口 " + code + "）"
                + " · 文件用例定义 " + documents.Sum(file => CatalogDefinitionCount(file) ?? 0) + " 个";
            if (code > codeUnknown) summary += " · 已生成 C# 用例定义 "
                + files.Where(file => file.csharpSource != null).Sum(file => CatalogDefinitionCount(file) ?? 0) + " 个";
            if (codeUnknown > 0) summary += " · " + codeUnknown + " 个 C# 入口暂无数量（待生成或生成失败）";
            if (unknown > 0) summary += " · " + unknown + " 个文件数量未知";
            return summary;
        }

        internal static CatalogTreeNode BuildCatalogTree(FlowSourceCatalogFile file, CatalogViewMode mode = CatalogViewMode.Cases)
        {
            string path = file.sourcePath;
            string title = file.csharpSource?.displayName ?? System.IO.Path.GetFileName(path);
            string subtitle = file.preview?.document?.subtitle ?? file.validation?.document?.subtitle;
            if (!string.IsNullOrWhiteSpace(subtitle)) title = subtitle.Trim();
            string badge = file.csharpSource != null ? "C#"
                : string.Equals(file.sourceFormat, "json", StringComparison.OrdinalIgnoreCase)
                    || path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? "JSON" : "YAML";
            string typePrefix = "[" + badge + "] ";
            var root = new CatalogTreeNode { Key = path, InspectKey = path, TypePrefix = typePrefix,
                Title = typePrefix + title, SuiteRoot = mode == CatalogViewMode.Suites, RunIds = new[] { "" }, DefinitionCount = CatalogDefinitionCount(file) };
            if (file.validationPending) { root.Title += " · 读取中…"; return root; }
            if (file.csharpSource != null && file.preview == null && file.selection.Length == 0)
            { root.Title += " · 尚无展示计划，请刷新"; return root; }
            if (file.preview?.diagnostics.Any(item => item.severity == "error") == true)
                root.Title += file.csharpSource != null ? " · 生成失败" : " · 读取失败";

            var definitions = file.preview?.cases ?? (file.validation?.document?.cases?.Length > 0 ? file.validation.document.cases : null) ?? (file.validation?.document?.caseIds ?? Array.Empty<string>())
                .Concat(file.selection.Select(row => row.selection.caseId)).Distinct(StringComparer.Ordinal)
                .Select(id => new FlowSourcePreviewCase { key = "case:" + id, caseId = id, title = id }).ToArray();
            var members = file.selection.Where(item => item.selection != null)
                .Select(item => item.selection.caseId).ToHashSet(StringComparer.Ordinal);
            // Display authored definitions and Suite items independently; no execution preparation here.
            var leaves = definitions.Where(IsAuthoredCase).Select(definition => new CatalogTreeNode {
                Key = SourceRowKey(path, definition.key), InspectKey = SourceRowKey(path, definition.key),
                CaseId = definition.caseId, DefinitionCount = 1, SelectionLeaf = true,
                SuiteMember = !string.IsNullOrWhiteSpace(definition.caseId) && definition.key == "case:" + definition.caseId
                    && members.Contains(definition.caseId),
                DefaultCase = file.preview?.conciseYaml != true, SourceLeaf = file.preview?.conciseYaml == true,
                SelectionId = file.preview?.conciseYaml == true ? null : FlowExecutionService.RunnerDefaultSelectionId(
                    definition.caseId, file.selection.Select(row => row.selection.selectionId)),
                Title = DisplayTitle(definition.subtitle, definition.title ?? definition.caseId)
            }).ToList();
            if (mode == CatalogViewMode.Suites) leaves.Clear();
            foreach (var row in mode == CatalogViewMode.Suites ? file.selection : Array.Empty<FlowSourceSelectionStatus>())
            {
                var definition = definitions.FirstOrDefault(item => file.preview != null
                    ? row.selection.caseKey == item.key : row.selection.caseId == item.caseId);
                leaves.Add(SelectionNode(file, row, definition));
            }
            root.Children = leaves.ToArray();
            if (mode == CatalogViewMode.Suites && root.DefinitionCount.HasValue) root.DefinitionCount = leaves.Count;
            root.DefaultExpanded = definitions.Count(IsAuthoredCase) <= 1;
            return root;
        }

        private static CatalogTreeNode SelectionNode(FlowSourceCatalogFile file, FlowSourceSelectionStatus row,
            FlowSourcePreviewCase definition)
        {
            string id = CatalogSelectionId(row.selection), key = SourceRowKey(file.sourcePath, id);
            string caseTitle = DisplayTitle(definition?.subtitle,
                string.IsNullOrEmpty(row.selection.caseId) ? definition?.title ?? "未填写 Case" : row.selection.caseId);
            string itemTitle = DisplayTitle(row.selection.subtitle, string.IsNullOrEmpty(row.selection.selectionId)
                ? "未命名执行项 " + (row.selection.sourceIndex + 1) : row.selection.selectionId);
            string diagnostic = definition == null || !IsAuthoredCase(definition) ? " · 缺少用例定义" : "";
            return new CatalogTreeNode { Key = key, InspectKey = key, CaseId = row.selection.caseId,
                Tier = row.selection.tier, SelectionId = row.selection.selectionId, RunIds = new[] { id },
                SelectionLeaf = true, DefinitionCount = definition != null && IsAuthoredCase(definition) ? 1 : 0,
                ShortTitle = itemTitle,
                Title = (itemTitle == caseTitle ? itemTitle : itemTitle + " · " + caseTitle) + diagnostic };
        }

        private readonly HashSet<string> _catalogSelectedKeys = new(StringComparer.Ordinal);
        private string _catalogFocusedKey, _catalogFocusedTitle;
        internal string[] CatalogSelectedKeys => _catalogSelectedKeys.ToArray();

        internal void SelectCatalogRows(IEnumerable<string> keys, string focus = null, bool inspectFocused = true, bool userSelection = false)
        {
            if (userSelection && inspectFocused) ShowDetailPane();
            else if (BatchDetailsOpen) inspectFocused = false;
            _catalogSelectedKeys.Clear();
            _catalogSelectedKeys.UnionWith(ShowsCatalogGroups ? keys : keys.Where(key => !IsSuiteGroupKey(key)));
            _catalogFocusedKey = focus != null && _catalogSelectedKeys.Contains(focus) ? focus : _catalogSelectedKeys.LastOrDefault();
            if (IsSuiteGroupKey(_catalogFocusedKey))
            {
                var member = _sourceFiles.FirstOrDefault(file => CatalogVisible(file, _catalogMode) && SuiteGroupKey(file) == _catalogFocusedKey);
                _catalogFocusedTitle = member == null ? null : SuiteGroupTitle(member);
                if (inspectFocused) InspectCatalogItem(null);
            }
            else
            {
                var node = _sourceFiles.Where(CatalogVisibleInScope).SelectMany(file => CatalogNodes(CatalogTree(file)))
                    .FirstOrDefault(item => item.Key == _catalogFocusedKey);
                _catalogFocusedTitle = node?.Title;
                if (inspectFocused && node != null) InspectCatalogItem(node.InspectKey, node.CaseId, preferDefinition: true);
            }
            _sourceCatalogValidation = null;
            Repaint();
        }

        private static IEnumerable<CatalogTreeNode> CatalogNodes(CatalogTreeNode root)
        {
            yield return root;
            foreach (var child in root.Children)
                foreach (var node in CatalogNodes(child)) yield return node;
        }

        private void PruneCatalogSelection()
        {
            var keys = CatalogKeysInScope();
            if (_catalogSelectedKeys.RemoveWhere(key => !keys.Contains(key)) > 0)
                SelectCatalogRows(_catalogSelectedKeys.ToArray(), _catalogFocusedKey);
            if (!BatchDetailsOpen && !string.IsNullOrEmpty(_sourceDetailKey) && !keys.Contains(_sourceDetailKey))
            {
                var file = _sourceFiles.FirstOrDefault(item => _sourceDetailKey.StartsWith(item.sourcePath + "\n", StringComparison.Ordinal));
                if (file != null) InspectCatalogItem(file.sourcePath);
            }
        }

        internal sealed class CatalogRunTarget
        {
            internal readonly FlowSourceCatalogFile File;
            internal readonly string[] SelectionIds, DefaultCaseIds;
            internal CatalogRunTarget(FlowSourceCatalogFile file, string[] ids, string[] defaultCaseIds = null)
            { File = file; SelectionIds = ids; DefaultCaseIds = defaultCaseIds; }
        }

        // Freeze source/declaration order before the first await. Later browsing cannot retarget a run.
        internal CatalogRunTarget[] CaptureCatalogRunTargets(bool all = false, string search = null)
        {
            var result = new List<CatalogRunTarget>();
            foreach (var file in _sourceFiles.Where(CatalogVisibleInScope))
            {
                var root = CatalogTree(file);
                if (_catalogMode == CatalogViewMode.Suites)
                {
                    var rows = all ? FilterCatalogChildrenInScope(file, root, search)
                        : CatalogChildrenInScope(root).Where(row => _checkedSuiteRows.Contains(row.Key)).ToArray();
                    if (rows.Length != 0) result.Add(CaptureCatalogTarget(file, rows, false));
                    continue;
                }
                bool sourceSelected = all ? CatalogSourceMatches(file, search) : _catalogSelectedKeys.Contains(root.Key);
                bool wholeSource = sourceSelected && !HasCaseSuiteGroup;
                var selected = all ? FilterCatalogChildrenInScope(file, root, search)
                    : CatalogChildrenInScope(root).Where(node => sourceSelected || _catalogSelectedKeys.Contains(node.Key)).ToArray();
                if (!wholeSource && selected.Length == 0) continue;
                result.Add(CaptureCatalogTarget(file, selected, wholeSource));
            }
            return result.ToArray();
        }

        // Freeze the highlighted rows independently from the checkbox run set.
        internal CatalogRunTarget[] CaptureHighlightedCatalogRunTargets()
        {
            var result = new List<CatalogRunTarget>();
            foreach (var file in _sourceFiles.Where(CatalogVisibleInScope))
            {
                var root = CatalogTree(file);
                if (_catalogMode == CatalogViewMode.Suites)
                {
                    bool parent = _catalogSelectedKeys.Contains(root.Key)
                        || ShowsCatalogGroups && _catalogSelectedKeys.Contains(SuiteGroupKey(file));
                    var rows = CatalogChildrenInScope(root)
                        .Where(row => parent || _catalogSelectedKeys.Contains(row.Key)).ToArray();
                    if (rows.Length != 0) result.Add(CaptureCatalogTarget(file, rows, false));
                    continue;
                }
                bool sourceSelected = _catalogSelectedKeys.Contains(root.Key);
                bool wholeSource = sourceSelected && !HasCaseSuiteGroup;
                var selected = CatalogChildrenInScope(root)
                    .Where(node => sourceSelected || _catalogSelectedKeys.Contains(node.Key)).ToArray();
                if (!wholeSource && selected.Length == 0) continue;
                result.Add(CaptureCatalogTarget(file, selected, wholeSource));
            }
            return result.ToArray();
        }

        private static CatalogRunTarget CaptureCatalogTarget(FlowSourceCatalogFile file, CatalogTreeNode[] selected, bool wholeSource)
        {
            bool conciseSource = file.preview?.conciseYaml == true && (wholeSource || selected.Any(node => node.SourceLeaf));
            var defaults = selected.Where(node => node.DefaultCase).Select(node => node.CaseId).ToArray();
            var ids = new HashSet<string>(selected.Where(node => !node.DefaultCase).SelectMany(node => node.RunIds), StringComparer.Ordinal);
            return new CatalogRunTarget(file, conciseSource ? null : file.selection
                .Where(row => ids.Contains(CatalogSelectionId(row.selection))).Select(row => row.selection.selectionId).ToArray(),
                defaults.Length == 0 ? null : defaults);
        }

        private static int? CatalogTargetCount(CatalogRunTarget[] targets) => targets.Any(target => target.SelectionIds == null
            || !CatalogDefinitionCount(target.File).HasValue) ? null
            : targets.Sum(target => target.SelectionIds.Length + (target.DefaultCaseIds?.Length ?? 0));

        private int? CatalogHiddenRunCount(CatalogRunTarget[] targets, string search)
        {
            if (string.IsNullOrWhiteSpace(search)) return 0;
            int count = 0;
            foreach (var target in targets)
            {
                if (CatalogSourceMatches(target.File, search)) continue;
                if (!CatalogTargetCount(new[] { target }).HasValue) return null;
                var matching = CaptureCatalogTarget(target.File,
                    FilterCatalogChildrenInScope(target.File, CatalogTree(target.File), search), false);
                count += target.SelectionIds.Except(matching.SelectionIds ?? Array.Empty<string>()).Count()
                    + (target.DefaultCaseIds ?? Array.Empty<string>()).Except(matching.DefaultCaseIds ?? Array.Empty<string>()).Count();
            }
            return count;
        }
    }
}
