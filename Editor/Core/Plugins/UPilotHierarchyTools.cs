// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace CodingRiver.UPilot
{
    internal sealed class UPilotHierarchyBudget
    {
        internal const int DefaultMaxNodes = 2000;
        internal const int DefaultMaxMilliseconds = 100;
        internal const int MaximumTextBytes = 1024 * 1024;
        internal const int MaximumPayloadBytes = MaximumTextBytes - 256; // Reserve the final truncation notice.
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly Func<long> _elapsed;
        internal readonly int MaxNodes;
        internal readonly int MaxMilliseconds;
        internal int NodesVisited { get; private set; }
        internal string TruncationReason { get; private set; } = "";
        private int _textBytes;
        internal int RemainingPayloadBytes => MaximumPayloadBytes - _textBytes;
        internal bool Complete => TruncationReason.Length == 0;

        internal UPilotHierarchyBudget(int maxNodes = DefaultMaxNodes, int maxMilliseconds = DefaultMaxMilliseconds, Func<long> elapsed = null)
        {
            if (maxNodes < 1 || maxMilliseconds < 1) throw new ArgumentOutOfRangeException(nameof(maxNodes));
            MaxNodes = maxNodes;
            MaxMilliseconds = maxMilliseconds;
            _elapsed = elapsed;
        }

        internal void Truncate(string reason) { if (Complete) TruncationReason = reason; }
        internal bool CheckTime()
        {
            if (!Complete) return false;
            if ((_elapsed == null ? _clock.ElapsedMilliseconds : _elapsed()) < MaxMilliseconds) return true;
            Truncate("time_budget");
            return false;
        }
        internal bool TryVisit()
        {
            if (!CheckTime()) return false;
            if (NodesVisited >= MaxNodes) { Truncate("node_budget"); return false; }
            NodesVisited++;
            return true;
        }
        internal bool Append(StringBuilder output, string text)
        {
            if (!CheckTime()) return false;
            return AppendCapturedResult(output, text);
        }
        internal bool AppendCapturedResult(StringBuilder output, string text)
        {
            if (!CanFitText(text)) return false;
            _textBytes += Encoding.UTF8.GetByteCount(text ?? "");
            output.Append(text);
            return true;
        }
        internal bool CanFitText(string text)
        {
            if (Encoding.UTF8.GetByteCount(text ?? "") <= MaximumPayloadBytes - _textBytes) return true;
            Truncate("text_budget");
            return false;
        }
        internal string Notice => "[结果不完整，仅包含已处理对象；原因：" + TruncationReason + "，已访问：" + NodesVisited + "]";
    }

    internal readonly struct UPilotHierarchyNode
    {
        internal readonly Transform Transform;
        internal readonly int Depth;
        internal readonly bool IsLast;
        internal UPilotHierarchyNode(Transform transform, int depth, bool isLast) { Transform = transform; Depth = depth; IsLast = isLast; }
    }

    internal static class UPilotHierarchyTraversal
    {
        private struct Frame
        {
            internal Transform Transform;
            internal int Depth, NextChild;
            internal bool IsLast;
        }
        // Keep only the ancestor path: a wide root cannot allocate an unbounded work queue.
        internal static IEnumerable<UPilotHierarchyNode> Visit(GameObject root, UPilotHierarchyBudget budget)
        {
            if (root == null) yield break;
            var stack = new Stack<Frame>();
            stack.Push(new Frame { Transform = root.transform, Depth = 1, NextChild = -1, IsLast = true });
            while (stack.Count > 0 && budget.CheckTime())
            {
                var frame = stack.Pop();
                if (frame.Transform == null) continue;
                if (frame.NextChild == -1)
                {
                    if (!budget.TryVisit()) yield break;
                    yield return new UPilotHierarchyNode(frame.Transform, frame.Depth, frame.IsLast);
                    frame.NextChild = 0;
                }
                if (frame.NextChild < frame.Transform.childCount)
                {
                    var index = frame.NextChild++;
                    stack.Push(frame);
                    stack.Push(new Frame { Transform = frame.Transform.GetChild(index), Depth = frame.Depth + 1,
                        NextChild = -1, IsLast = index == frame.Transform.childCount - 1 });
                }
            }
        }
    }

    internal static class HierarchySelectionUtility
    {
        internal static List<GameObject> GetContextTargets(GameObject context, IReadOnlyList<GameObject> selection, UPilotHierarchyBudget budget = null)
        {
            var targets = FilterValidSceneObjects(selection, budget);
            if (!IsValid(context)) return new List<GameObject>();
            return targets.Contains(context) ? targets : new List<GameObject> { context };
        }
        internal static List<GameObject> FilterValidSceneObjects(IReadOnlyList<GameObject> objects, UPilotHierarchyBudget budget = null)
        {
            var result = new List<GameObject>();
            var seen = new HashSet<ulong>();
            if (objects == null) return result;
            for (var i = 0; i < objects.Count; i++)
            {
                if (budget != null && !budget.CheckTime()) break;
                var item = objects[i];
                if (!IsValid(item) || !seen.Add(UPilotEntityIds.ToWireId(item))) continue;
                if (budget != null && result.Count >= budget.MaxNodes)
                {
                    budget?.Truncate("selection_budget");
                    break;
                }
                result.Add(item);
            }
            return result;
        }
        private static bool IsValid(GameObject value) => value != null && value.scene.IsValid() && !EditorUtility.IsPersistent(value);
    }

    internal static class UPilotHierarchyTools
    {
        internal static bool IsEnabled { get; private set; }
        internal static void Enable()
        {
            if (IsEnabled) return;
            SceneHierarchyHooks.addItemsToGameObjectContextMenu += AddContextMenuItems;
            IsEnabled = true;
        }
        internal static void Disable()
        {
            SceneHierarchyHooks.addItemsToGameObjectContextMenu -= AddContextMenuItems;
            IsEnabled = false;
        }
        internal static void AddContextMenuItems(GenericMenu menu, GameObject contextObject)
        {
            if (!IsEnabled || menu == null || contextObject == null) return;
            try
            {
                var budget = new UPilotHierarchyBudget();
                var targets = HierarchySelectionUtility.GetContextTargets(contextObject, Selection.gameObjects, budget);
                if (!budget.Complete)
                {
                    menu.AddDisabledItem(new GUIContent("UPilot/选区超过处理预算，请减少选择（" + budget.TruncationReason + "）"));
                    return;
                }
                if (targets.Count == 0) return;
                menu.AddItem(new GUIContent("UPilot/统计信息（输出日志）"), false, () => Execute(() => LogStatistics(targets, contextObject)));
                menu.AddSeparator("UPilot/");
                menu.AddItem(new GUIContent("UPilot/复制物体名称"), false, () => Execute(() => CopyTargets(targets, false, false)));
                menu.AddItem(new GUIContent("UPilot/复制物体名称（带路径）"), false, () => Execute(() => CopyTargets(targets, false, true)));
                menu.AddItem(new GUIContent("UPilot/复制所有子物体名称（带路径）"), false, () => Execute(() => CopyTargets(targets, true, true)));
                menu.AddItem(new GUIContent("UPilot/打印树形结构图"), false, () => Execute(() => LogTrees(targets)));
            }
            catch (Exception ex) { Logger.LogException(new InvalidOperationException("[UPilot] 构建 Hierarchy 工具菜单失败。", ex)); }
        }
        private static void Execute(Action operation)
        {
            // A context menu may still be open when the user disables the plugin.
            if (!IsEnabled) return;
            try { operation(); }
            catch (Exception ex) { Logger.LogException(new InvalidOperationException("[UPilot] 执行 Hierarchy 工具失败。", ex)); }
        }

        internal static bool TryBuildCopyText(IReadOnlyList<GameObject> selection, bool descendants, bool paths,
            out string text, out string error, UPilotHierarchyBudget budget = null)
        {
            budget = budget ?? new UPilotHierarchyBudget();
            var targets = HierarchySelectionUtility.FilterValidSceneObjects(selection, budget);
            var builder = new StringBuilder();
            var count = 0;
            if (descendants)
            {
                var roots = HierarchyStatisticsCalculator.GetStatisticsRoots(targets, budget);
                foreach (var root in roots)
                {
                    foreach (var node in UPilotHierarchyTraversal.Visit(root, budget))
                    {
                        if (node.Depth == 1) continue;
                        if (!AppendValue(node.Transform.gameObject)) break;
                    }
                    if (!budget.Complete) break;
                }
            }
            else
            {
                foreach (var target in targets)
                {
                    if (!budget.TryVisit() || !AppendValue(target)) break;
                }
            }
            if (!budget.Complete)
            {
                text = "";
                error = budget.Notice + " 剪贴板保持不变。";
                return false;
            }
            text = builder.ToString();
            error = count == 0 ? (descendants ? "所选物体没有子物体可复制。" : "没有可处理的有效场景物体。") : "";
            return count > 0;

            bool AppendValue(GameObject value)
            {
                var formatted = paths ? HierarchyPathUtility.GetHierarchyPath(value, budget) : value.name;
                if (!budget.Append(builder, (count == 0 ? "" : "\n") + formatted)) return false;
                count++;
                return true;
            }
        }

        internal static bool CopyTargets(IReadOnlyList<GameObject> selection, bool descendants, bool paths, UPilotHierarchyBudget budget = null)
        {
            if (!TryBuildCopyText(selection, descendants, paths, out var text, out var error, budget))
            {
                if (error.Contains("结果不完整")) Logger.LogError("EditorExtension", "[UPilot] Hierarchy 复制失败：" + error);
                else Logger.ReportWarning("EditorExtension", "[UPilot] " + error);
                return false;
            }
            GUIUtility.systemCopyBuffer = text;
            Debug.Log((descendants ? "子物体层级路径：\n" : paths ? "层级路径：\n" : "名称：\n") + text);
            return true;
        }

        internal static string BuildStatistics(IReadOnlyList<GameObject> targets, UPilotHierarchyBudget budget = null)
        {
            budget = budget ?? new UPilotHierarchyBudget();
            var report = HierarchyStatisticsCalculator.Calculate(targets, budget);
            var builder = new StringBuilder();
            budget.AppendCapturedResult(builder, HierarchyStatisticsFormatter.FormatSummary(report, budget));
            foreach (var group in report.Groups)
            {
                if (!budget.CheckTime() || !budget.Append(builder, "\n\n" + HierarchyStatisticsFormatter.FormatGroup(group, budget))) break;
            }
            if (!budget.Complete) builder.Append("\n").Append(budget.Notice);
            return builder.ToString();
        }
        private static void LogStatistics(IReadOnlyList<GameObject> targets, GameObject context) => Debug.Log(BuildStatistics(targets), context);

        internal static string BuildTrees(IReadOnlyList<GameObject> targets, UPilotHierarchyBudget budget = null)
        {
            budget = budget ?? new UPilotHierarchyBudget();
            var builder = new StringBuilder();
            foreach (var root in HierarchyStatisticsCalculator.GetStatisticsRoots(targets, budget))
            {
                if (!budget.CheckTime()) break;
                if (builder.Length > 0) budget.Append(builder, "\n\n");
                builder.Append(HierarchyTreeFormatter.Format(root, budget));
            }
            if (!budget.Complete) builder.Append("\n").Append(budget.Notice);
            return builder.ToString();
        }
        private static void LogTrees(IReadOnlyList<GameObject> targets) => Debug.Log(BuildTrees(targets));
    }
}
