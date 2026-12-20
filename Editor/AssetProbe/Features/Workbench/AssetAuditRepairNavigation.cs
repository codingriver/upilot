using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using Object = UnityEngine.Object;

namespace Codingriver.AssetProbe.Editor
{
    /// <summary>Turns explicit audit rows into editable parameters, never into an executable plan.</summary>
    public static class AssetAuditRepairNavigation
    {
        private static AuditResultItem[] ExplicitRows(IEnumerable<AuditResultItem> rows)
        {
            var selected = rows?.ToArray();
            if (selected == null || selected.Length == 0) throw new ArgumentException("请选择具体明细行。");
            if (selected.Any(row => row == null || !row.CanEdit || string.IsNullOrEmpty(row.EditObjectId) ||
                string.IsNullOrEmpty(row.EditAssetPath) || !row.EditAssetPath.StartsWith("Assets/", StringComparison.Ordinal) ||
                !row.EditAssetPath.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("所选结果缺少可编辑的 Prefab 稳定身份；请重新审计并选择具体明细行。");
            return selected;
        }

        public static MissingReferenceParameters MissingReferences(IEnumerable<AuditResultItem> rows, Object replacement)
        {
            var selected = ExplicitRows(rows);
            if (replacement == null || !EditorUtility.IsPersistent(replacement)) throw new ArgumentException("请明确指定新的持久资产；不按名称猜测缺失引用。");
            var reference = AssetOperationAssets.Reference(replacement);
            if (selected.Any(row => !row.IsMissing || string.IsNullOrEmpty(row.PropertyPath) || row.PropertyPath == "m_Script"))
                throw new ArgumentException("请选择缺失引用的具体字段；Missing Script 使用独立清理操作。");
            return new MissingReferenceParameters { paths = selected.Select(row => row.EditAssetPath).Distinct().ToArray(), recursive = false,
                assignments = selected.GroupBy(row => row.EditAssetPath + "|" + row.EditObjectId + "|" + row.PropertyPath).Select(group => group.First())
                    .Select(row => new MissingReferenceAssignment { assetPath = row.EditAssetPath, objectId = row.EditObjectId,
                        propertyPath = row.PropertyPath, target = reference }).ToArray() };
        }

        public static MissingScriptParameters MissingScripts(IEnumerable<AuditResultItem> rows)
        {
            var selected = ExplicitRows(rows);
            if (selected.Any(row => !row.IsMissing || row.PropertyPath != "m_Script")) throw new ArgumentException("请选择 Missing Script 对象明细。");
            return new MissingScriptParameters { paths = selected.Select(row => row.EditAssetPath).Distinct().ToArray(), recursive = false,
                targets = selected.GroupBy(row => row.EditAssetPath + "|" + row.EditObjectId).Select(group => group.First())
                    .Select(row => new AssetObjectTarget { assetPath = row.EditAssetPath, objectId = row.EditObjectId }).ToArray() };
        }

        public static PrefabOverrideParameters Overrides(IEnumerable<AuditResultItem> rows, string action)
        {
            var selected = ExplicitRows(rows);
            if (action != "apply" && action != "revert") throw new ArgumentException("请选择 Apply 或 Revert。");
            if (selected.Any(row => row.ResultType != "属性覆盖" || string.IsNullOrEmpty(row.PropertyPath) || row.PropertyPath == "m_Script"))
                throw new ArgumentException("首批仅支持明确属性的 Apply/Revert，不包含组件或对象增删。");
            return new PrefabOverrideParameters { action = action, recursive = false,
                // Source writes outside this explicit selection remain blocked in the new preview.
                paths = selected.Select(row => row.EditAssetPath).Distinct().ToArray(),
                fields = selected.GroupBy(row => row.EditAssetPath + "|" + row.EditObjectId + "|" + row.PropertyPath).Select(group => group.First())
                    .Select(row => new AssetFieldTarget { assetPath = row.EditAssetPath, objectId = row.EditObjectId, propertyPath = row.PropertyPath }).ToArray() };
        }
    }
}
