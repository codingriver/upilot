// SPDX-License-Identifier: MIT
using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace CodingRiver.UPilot
{
    internal static class HierarchyPathUtility
    {
        internal static string GetHierarchyPath(GameObject value, UPilotHierarchyBudget budget = null)
        {
            if (value == null) return "";
            budget = budget ?? new UPilotHierarchyBudget();
            var names = new List<string>();
            int pathBytes = 0;
            for (var current = value.transform; current != null; current = current.parent)
            {
                if (!budget.CheckTime()) return "";
                var name = current.name;
                int remaining = UPilotHierarchyBudget.MaximumPayloadBytes - pathBytes - (names.Count == 0 ? 0 : 1);
                if (name.Length > remaining)
                {
                    budget.Truncate("text_budget");
                    return "";
                }
                int bytes = Encoding.UTF8.GetByteCount(name);
                if (bytes > remaining)
                {
                    budget.Truncate("text_budget");
                    return "";
                }
                pathBytes += bytes + (names.Count == 0 ? 0 : 1);
                names.Add(name);
            }
            names.Reverse();
            return string.Join("/", names);
        }
        internal static string GetScenePath(GameObject value, UPilotHierarchyBudget budget = null)
        {
            if (value == null) return "";
            budget = budget ?? new UPilotHierarchyBudget();
            var scene = value.scene;
            var identity = !string.IsNullOrEmpty(scene.path) ? scene.path :
                (string.IsNullOrEmpty(scene.name) ? "未命名场景" : scene.name) + " (handle:" + scene.handle + ")";
            var path = GetHierarchyPath(value, budget);
            if (!budget.CheckTime()) return "";
            if (identity.Length > UPilotHierarchyBudget.MaximumPayloadBytes
                || Encoding.UTF8.GetByteCount(identity) + 2L + Encoding.UTF8.GetByteCount(path) > UPilotHierarchyBudget.MaximumPayloadBytes)
            {
                budget.Truncate("text_budget");
                return "";
            }
            return identity + "::" + path;
        }
    }

    internal static class HierarchyTreeFormatter
    {
        internal static string Format(GameObject root, UPilotHierarchyBudget budget = null)
        {
            if (root == null) return "";
            budget = budget ?? new UPilotHierarchyBudget();
            var builder = new StringBuilder();
            if (!budget.Append(builder, "树形结构：" + HierarchyPathUtility.GetScenePath(root, budget) + "\n")) return "";
            var lastAtDepth = new List<bool>();
            foreach (var node in UPilotHierarchyTraversal.Visit(root, budget))
            {
                while (lastAtDepth.Count < node.Depth) lastAtDepth.Add(false);
                lastAtDepth[node.Depth - 1] = node.IsLast;
                var line = new StringBuilder();
                if (node.Depth > 1)
                {
                    line.Append('\n');
                    for (var index = 1; index < node.Depth - 1; index++)
                    {
                        if (!budget.CheckTime()) break;
                        line.Append(lastAtDepth[index] ? "   " : "│  ");
                    }
                    line.Append(node.IsLast ? "└─ " : "├─ ");
                }
                var name = node.Transform.name;
                if (name.Length > UPilotHierarchyBudget.MaximumPayloadBytes)
                {
                    budget.Truncate("text_budget");
                    break;
                }
                if (!budget.CanFitText(name)) break;
                line.Append(name);
                if (!budget.Append(builder, line.ToString())) break;
            }
            return builder.ToString();
        }
    }
}
