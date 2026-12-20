using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Codingriver.AssetProbe.Editor
{
    public static class AuditUtility
    {
        public static string GetHierarchyPath(Transform transform, bool includeScene = true)
        {
            if (transform == null) return string.Empty;

            var names = new Stack<string>();
            Transform current = transform;
            while (current != null)
            {
                names.Push(current.name);
                current = current.parent;
            }

            string path = string.Join("/", names);
            if (!includeScene) return path;

            Scene scene = transform.gameObject.scene;
            string sceneName = scene.IsValid() ? scene.name : "Prefab";
            return $"{sceneName}:/{path}";
        }

        public static string GetAssetRelativeHierarchyPath(Transform transform)
        {
            return transform == null ? string.Empty : GetHierarchyPath(transform, false);
        }

        public static string GetStableObjectId(UnityEngine.Object target)
        {
            if (target == null) return string.Empty;

            string assetPath = AssetDatabase.GetAssetPath(target);
            if (!string.IsNullOrEmpty(assetPath) &&
                AssetDatabase.TryGetGUIDAndLocalFileIdentifier(target, out string guid, out long localId))
            {
                return $"{guid}:{localId}";
            }

            GlobalObjectId globalObjectId = GlobalObjectId.GetGlobalObjectIdSlow(target);
            return globalObjectId.ToString();
        }

        public static void FillStableIds(AuditResultItem item, UnityEngine.Object target)
        {
            if (item == null || target == null) return;

            item.Object = target;
            string assetPath = AssetDatabase.GetAssetPath(target);
            if (!string.IsNullOrEmpty(assetPath))
            {
                item.AssetPath = assetPath;
                if (AssetDatabase.TryGetGUIDAndLocalFileIdentifier(target, out string guid, out long localId))
                {
                    item.Guid = guid;
                    item.LocalFileId = localId;
                    item.Id = $"{guid}:{localId}";
                }
            }
            else
            {
                GlobalObjectId globalObjectId = GlobalObjectId.GetGlobalObjectIdSlow(target);
                item.GlobalObjectId = globalObjectId.ToString();
                item.Id = item.GlobalObjectId;
            }
        }

        public static UnityEngine.Object ResolveObject(AuditResultItem item)
        {
            if (item == null) return null;
            if (CanUseDirectObject(item, item.Object)) return item.Object;

            if (!string.IsNullOrEmpty(item.GlobalObjectId) &&
                GlobalObjectId.TryParse(item.GlobalObjectId, out GlobalObjectId globalObjectId))
            {
                UnityEngine.Object sceneObject = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(globalObjectId);
                if (CanUseDirectObject(item, sceneObject)) return sceneObject;
            }

            if (!string.IsNullOrEmpty(item.AssetPath))
            {
                return AssetDatabase.LoadMainAssetAtPath(item.AssetPath);
            }

            if (!string.IsNullOrEmpty(item.ScenePath))
            {
                return AssetDatabase.LoadMainAssetAtPath(item.ScenePath);
            }

            return null;
        }

        private static bool CanUseDirectObject(AuditResultItem item, UnityEngine.Object target)
        {
            if (item == null || target == null) return false;
            if (!EditorUtility.IsPersistent(target)) return true;

            string rowAssetPath = item.AssetPath;
            if (string.IsNullOrEmpty(rowAssetPath)) return string.IsNullOrEmpty(item.ScenePath);

            string objectAssetPath = AssetDatabase.GetAssetPath(target);
            return string.Equals(objectAssetPath, rowAssetPath, StringComparison.OrdinalIgnoreCase);
        }

        public static void Ping(AuditResultItem item)
        {
            UnityEngine.Object target = ResolveObject(item);
            if (target == null)
            {
                EditorWindow.focusedWindow?.ShowNotification(new GUIContent("目标已失效或当前场景未加载"));
                return;
            }

            Selection.activeObject = target;
            EditorGUIUtility.PingObject(target);
        }

        public static string GetDisplayLocation(AuditResultItem item)
        {
            if (item == null) return string.Empty;
            if (!string.IsNullOrEmpty(item.HierarchyPath)) return item.HierarchyPath;
            return GetResourcePath(item);
        }

        /// <summary>
        /// 返回结果所属资源或场景路径。该值不包含 Prefab/Scene 内部物体路径。
        /// </summary>
        public static string GetResourcePath(AuditResultItem item)
        {
            if (item == null) return string.Empty;
            if (!string.IsNullOrEmpty(item.AssetPath)) return item.AssetPath;
            if (!string.IsNullOrEmpty(item.ScenePath)) return item.ScenePath;
            return item.SceneName ?? string.Empty;
        }

        /// <summary>
        /// 返回适合列表显示的资源名称，完整路径由 Tooltip 提供。
        /// </summary>
        public static string GetResourceDisplayName(AuditResultItem item)
        {
            if (item == null) return string.Empty;
            string path = GetResourcePath(item);
            if (!string.IsNullOrEmpty(path)) return Path.GetFileName(path);
            return item.Name ?? string.Empty;
        }

        /// <summary>
        /// 返回可复制的完整定位信息，资源路径和物体路径保持独立语义。
        /// </summary>
        public static string GetFullLocation(AuditResultItem item)
        {
            if (item == null) return string.Empty;
            string resourcePath = GetResourcePath(item);
            string hierarchyPath = item.HierarchyPath;
            if (string.IsNullOrEmpty(hierarchyPath)) hierarchyPath = item.EditHierarchyPath;
            if (string.IsNullOrEmpty(hierarchyPath)) return resourcePath;
            if (string.IsNullOrEmpty(resourcePath)) return hierarchyPath;

            string editDescription = string.Empty;
            if (!string.IsNullOrEmpty(item.EditAssetPath) &&
                !string.Equals(item.EditAssetPath, resourcePath, StringComparison.OrdinalIgnoreCase))
            {
                editDescription = "\n修改源资源: " + item.EditAssetPath;
                if (!string.IsNullOrEmpty(item.EditHierarchyPath))
                {
                    editDescription += "\n源物体路径: " + item.EditHierarchyPath;
                }
            }

            return resourcePath + "\n物体路径: " + hierarchyPath + editDescription;
        }

        public static string GetTypeNameFromPath(string assetPath)
        {
            if (string.IsNullOrEmpty(assetPath)) return string.Empty;
            AssetKindInfo kindInfo = AssetKindCatalog.GetInfo(assetPath);
            if (kindInfo.Kind != AssetKind.Other) return kindInfo.DisplayName;
            Type type = AssetDatabase.GetMainAssetTypeAtPath(assetPath);
            return type != null ? type.Name : Path.GetExtension(assetPath).TrimStart('.').ToUpperInvariant();
        }

        public static void DrawAssetFolderField(ref string folder, string label)
        {
            DrawAssetFolderField(ref folder, label, true);
        }

        public static void DrawAssetFolderField(ref string folder, string label, bool drawLabel)
        {
            EditorGUILayout.BeginHorizontal();
            folder = drawLabel
                ? EditorGUILayout.TextField(label, folder)
                : EditorGUILayout.TextField(folder);
            if (GUILayout.Button("浏览", GUILayout.Width(55f)))
            {
                string root = Directory.GetParent(Application.dataPath)?.FullName ?? Application.dataPath;
                string current = string.IsNullOrEmpty(folder) ? Application.dataPath : Path.Combine(root, folder);
                string selected = EditorUtility.OpenFolderPanel(label, Directory.Exists(current) ? current : Application.dataPath, string.Empty);
                if (!string.IsNullOrEmpty(selected))
                {
                    string normalizedRoot = root.Replace('\\', '/').TrimEnd('/');
                    string normalizedSelected = selected.Replace('\\', '/').TrimEnd('/');
                    string relativePath = normalizedSelected.StartsWith(normalizedRoot + "/", StringComparison.OrdinalIgnoreCase)
                        ? normalizedSelected.Substring(normalizedRoot.Length + 1)
                        : string.Empty;
                    if (AuditScanUtility.TryNormalizeAssetFolder(relativePath, out string validFolder) &&
                        AssetDatabase.IsValidFolder(validFolder))
                    {
                        folder = validFolder;
                    }
                    else
                    {
                        EditorWindow.focusedWindow?.ShowNotification(new GUIContent("请选择项目 Assets 内的有效目录"));
                    }
                }
            }
            EditorGUILayout.EndHorizontal();
        }

        public static string GetFileSizeDescription(string assetPath)
        {
            if (string.IsNullOrEmpty(assetPath)) return "未知";
            try
            {
                string root = Directory.GetParent(Application.dataPath)?.FullName ?? string.Empty;
                string absolutePath = Path.Combine(root, assetPath);
                if (!File.Exists(absolutePath)) return "未知";
                long bytes = new FileInfo(absolutePath).Length;
                if (bytes >= 1024L * 1024L) return $"{bytes / (1024f * 1024f):F2} MB";
                if (bytes >= 1024L) return $"{bytes / 1024f:F1} KB";
                return $"{bytes} B";
            }
            catch
            {
                return "未知";
            }
        }

        public static void ExportCsv(AuditResultSet resultSet, string savePath)
        {
            if (resultSet == null || string.IsNullOrEmpty(savePath)) return;

            if (resultSet.ResultViewDefinition != null &&
                resultSet.ResultViewDefinition.TryBuildCsvContent(resultSet, out string customContent))
            {
                WriteExportFile(savePath, customContent);
                return;
            }

            if (resultSet.Mode == AuditMode.DependencyManifest)
            {
                var text = new StringBuilder("Path,GUID,Type,FileSizeBytes,Role\r\n");
                foreach (var row in resultSet.Items.OrderByDescending(item => item.FileSizeBytes).ThenBy(item => item.AssetPath, StringComparer.Ordinal))
                    text.AppendLine(string.Join(",", EscapeCsv(row.AssetPath), EscapeCsv(row.Guid), EscapeCsv(row.ComponentType), row.FileSizeBytes.ToString(), row.ResultType));
                WriteExportFile(savePath, text.ToString());
                return;
            }
            WriteExportFile(savePath, BuildDefaultCsvContent(resultSet, null));
        }

        internal static string BuildDefaultCsvContent(
            AuditResultSet resultSet,
            Func<AuditResultItem, string> isTriggerValueGetter)
        {
            var builder = new StringBuilder();
            builder.Append("扫描策略,索引版本,索引资产数,索引引用数,校验候选数,回退数,状态,忽略,命中规则,类型,名称,资源路径,场景路径,物体路径,组件,属性,依赖路径,GUID,LocalFileId,GlobalObjectId,深度,Layer,Tag,Active,Enabled,Is Trigger,数量,修改源资源,源物体路径,实例物体路径,组件索引,Nested Prefab,可修改,Is Trigger Override,修改警告,详情\r\n");
            for (int i = 0; i < resultSet.Items.Count; i++)
            {
                AuditResultItem item = resultSet.Items[i];
                builder.Append(EscapeCsv(resultSet.HasDependencyScanMetadata
                        ? DependencyScanStrategyToolbar.GetDisplayName(resultSet.DependencyScanStrategy)
                        : string.Empty)).Append(',')
                    .Append(EscapeCsv(resultSet.DependencyIndexVersion)).Append(',')
                    .Append(resultSet.DependencyIndexAssetCount).Append(',')
                    .Append(resultSet.DependencyIndexReferenceCount).Append(',')
                    .Append(resultSet.ValidatedCandidateCount).Append(',')
                    .Append(resultSet.FallbackCount).Append(',')
                    .Append(EscapeCsv(item.Status.ToString())).Append(',')
                    .Append(item.IsIgnored ? "是" : "否").Append(',')
                    .Append(EscapeCsv(item.MatchedRule)).Append(',')
                    .Append(EscapeCsv(item.ResultType)).Append(',')
                    .Append(EscapeCsv(item.Name)).Append(',')
                    .Append(EscapeCsv(item.AssetPath)).Append(',')
                    .Append(EscapeCsv(item.ScenePath)).Append(',')
                    .Append(EscapeCsv(item.HierarchyPath)).Append(',')
                    .Append(EscapeCsv(item.ComponentType)).Append(',')
                    .Append(EscapeCsv(item.PropertyPath)).Append(',')
                    .Append(EscapeCsv(item.DependencyPath)).Append(',')
                    .Append(EscapeCsv(item.Guid)).Append(',')
                    .Append(item.LocalFileId).Append(',')
                    .Append(EscapeCsv(item.GlobalObjectId)).Append(',')
                    .Append(item.Depth).Append(',')
                    .Append(EscapeCsv(item.Layer)).Append(',')
                    .Append(EscapeCsv(item.Tag)).Append(',')
                    .Append(item.Active ? "是" : "否").Append(',')
                    .Append(item.Enabled ? "是" : "否").Append(',')
                    .Append(EscapeCsv(isTriggerValueGetter?.Invoke(item) ?? string.Empty)).Append(',')
                    .Append(item.Count).Append(',')
                    .Append(EscapeCsv(item.EditAssetPath)).Append(',')
                    .Append(EscapeCsv(item.EditHierarchyPath)).Append(',')
                    .Append(EscapeCsv(item.InstanceHierarchyPath)).Append(',')
                    .Append(item.ComponentIndex).Append(',')
                    .Append(item.IsNestedPrefab ? "是" : "否").Append(',')
                    .Append(item.CanEdit ? "是" : "否").Append(',')
                    .Append(item.HasIsTriggerOverride ? "是" : "否").Append(',')
                    .Append(EscapeCsv(item.EditWarning)).Append(',')
                    .Append(EscapeCsv(item.Detail)).Append("\r\n");
            }

            return builder.ToString();
        }

        public static void ExportJson(AuditResultSet resultSet, string savePath)
        {
            if (resultSet == null || string.IsNullOrEmpty(savePath)) return;
            WriteExportFile(savePath, JsonUtility.ToJson(resultSet, true));
        }

        public static void ExportText(AuditResultSet resultSet, string savePath, AuditTextExportMode exportMode)
        {
            if (resultSet == null || string.IsNullOrEmpty(savePath)) return;

            var builder = new StringBuilder();
            AppendTextHeader(builder, resultSet, exportMode);
            if (resultSet.ResultViewDefinition != null &&
                resultSet.ResultViewDefinition.TryBuildTextBody(
                    resultSet, exportMode, out string customContent))
            {
                builder.Append(customContent);
            }
            else if (exportMode == AuditTextExportMode.Detailed)
            {
                for (int i = 0; i < resultSet.Items.Count; i++)
                {
                    AppendAuditItemBlock(builder, resultSet.Items[i], i + 1);
                }
            }
            else
            {
                for (int i = 0; i < resultSet.Items.Count; i++)
                {
                    AppendAuditItemBriefLine(builder, resultSet.Items[i], i + 1);
                }
            }

            WriteExportFile(savePath, builder.ToString());
        }

        private static void AppendTextHeader(StringBuilder builder, AuditResultSet resultSet,
            AuditTextExportMode exportMode)
        {
            builder.AppendLine("资产审计中心");
            builder.Append("审计类型：").AppendLine(resultSet.Title ?? string.Empty);
            builder.Append("视图：").AppendLine(resultSet.ViewMode == AuditResultViewMode.PrefabSummary
                ? "按 Prefab 汇总"
                : "明细");
            builder.Append("导出结构：").AppendLine(exportMode == AuditTextExportMode.Detailed ? "详细" : "简要");
            builder.Append("结果数量：").AppendLine(resultSet.Items.Count.ToString());
            builder.Append("导出时间：").AppendLine(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            builder.AppendLine(new string('=', 72));
            builder.AppendLine();
        }

        internal static void AppendAuditItemBriefLine(
            StringBuilder builder,
            AuditResultItem item,
            int index)
        {
            if (item == null) return;
            builder.Append(index).Append(". ")
                .Append(item.ResultType ?? string.Empty).Append(" | ")
                .Append(item.Name ?? string.Empty).Append(" | ")
                .Append(GetResourcePath(item)).Append(" | 物体路径：")
                .Append(GetItemHierarchyPath(item)).Append(" | ")
                .Append(item.Detail ?? string.Empty).AppendLine();
        }

        private static void AppendAuditItemBlock(StringBuilder builder, AuditResultItem item, int index)
        {
            if (item == null) return;
            builder.Append('[').Append(index).AppendLine("]");
            AppendTextField(builder, "类型", item.ResultType);
            AppendTextField(builder, "名称", item.Name);
            AppendTextField(builder, "资源路径", GetResourcePath(item));
            AppendTextField(builder, "物体路径", GetItemHierarchyPath(item));
            AppendTextField(builder, "组件", item.ComponentType);
            AppendTextField(builder, "属性", item.PropertyPath);
            AppendTextField(builder, "Layer", item.Layer);
            AppendTextField(builder, "Tag", item.Tag);
            AppendTextField(builder, "Active", item.Active ? "是" : "否");
            AppendTextField(builder, "Enabled", item.Enabled ? "是" : "否");
            AppendTextField(builder, "详情", item.Detail);
            builder.AppendLine();
        }

        internal static void AppendTextField(StringBuilder builder, string label, string value,
            string indent = "")
        {
            builder.Append(indent).Append(label).Append("：").AppendLine(value ?? string.Empty);
        }

        internal static string GetItemHierarchyPath(AuditResultItem item)
        {
            if (item == null) return string.Empty;
            if (!string.IsNullOrEmpty(item.HierarchyPath)) return item.HierarchyPath;
            return item.EditHierarchyPath ?? string.Empty;
        }

        internal static string EscapeCsv(string value)
        {
            value = value ?? string.Empty;
            if (value.IndexOfAny(new[] { ',', '"', '\r', '\n' }) < 0) return value;
            return $"\"{value.Replace("\"", "\"\"")}\"";
        }

        private static void WriteExportFile(string savePath, string content)
        {
            File.WriteAllText(savePath, content ?? string.Empty, new UTF8Encoding(true));
            AssetDatabase.Refresh();
        }
    }
}
