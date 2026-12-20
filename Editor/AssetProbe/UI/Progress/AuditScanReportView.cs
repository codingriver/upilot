using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    /// <summary>
    /// 扫描完整性公共展示。失败资源使用标准结果列表打开，不混入业务审计结果。
    /// </summary>
    internal static class AuditScanReportView
    {
        public static bool Draw(AuditResultSet sourceResult)
        {
            AuditScanReport report = sourceResult?.ScanReport;
            if (report == null || report.CandidateCount == 0 || report.IsComplete) return false;

            string summary =
                $"本次统计尚未完整：候选 {report.CandidateCount} 个，已验证完整 {report.SuccessCount} 个，待确认 {report.PendingCount} 个，Prefab加载验证 {report.LoadVerifiedCount} 个，" +
                $"加载失败 {report.FailedCount} 个，统计不完整 {report.IncompleteCount} 个，跳过 {report.SkippedCount} 个。";
            EditorGUILayout.HelpBox(summary, report.HasFailures ? MessageType.Error : MessageType.Info);
            using (new EditorGUILayout.HorizontalScope())
            {
                using (new EditorGUI.DisabledScope(!report.HasFailures))
                {
                    if (GUILayout.Button("查看失败资源", GUILayout.Width(110f)))
                    {
                        AuditResultWindow.OpenSnapshot(BuildFailureResultSet(sourceResult));
                    }

                    if (GUILayout.Button("复制失败路径", GUILayout.Width(110f)))
                    {
                        EditorGUIUtility.systemCopyBuffer = string.Join("\r\n", report.Failures
                            .Where(item => item != null && !string.IsNullOrEmpty(item.AssetPath))
                            .Select(item => item.AssetPath)
                            .Distinct(StringComparer.OrdinalIgnoreCase));
                    }
                }
                GUILayout.FlexibleSpace();
            }

            return true;
        }

        private static AuditResultSet BuildFailureResultSet(AuditResultSet sourceResult)
        {
            var result = new AuditResultSet
            {
                Title = (sourceResult?.Title ?? "Prefab扫描") + " - 失败资源",
                PageId = sourceResult?.PageId ?? AuditPageId.Prefab,
                Mode = sourceResult?.Mode ?? AuditMode.PrefabNested,
                TargetName = sourceResult?.TargetName,
                TargetId = sourceResult?.TargetId,
                ScopeDescription = sourceResult?.ScopeDescription,
                ConfigTemplateName = sourceResult?.ConfigTemplateName,
                ResultViewDefinition = new AuditScanFailureResultViewDefinition()
            };

            AuditScanReport report = sourceResult?.ScanReport;
            if (report?.Failures != null)
            {
                for (int i = 0; i < report.Failures.Count; i++)
                {
                    AuditScanFailure failure = report.Failures[i];
                    if (failure == null) continue;
                    result.Items.Add(new AuditResultItem
                    {
                        Id = string.Join("|", new[]
                        {
                            failure.AssetPath ?? string.Empty,
                            failure.ObjectPath ?? string.Empty,
                            failure.FailureType.ToString(),
                            failure.Reason ?? string.Empty
                        }),
                        Status = AuditResultStatus.Error,
                        ResultType = GetFailureTypeName(failure.FailureType),
                        Name = Path.GetFileName(failure.AssetPath),
                        AssetPath = failure.AssetPath,
                        HierarchyPath = failure.ObjectPath,
                        Detail = string.IsNullOrEmpty(failure.Detail) ? failure.Reason : failure.Detail,
                        MatchedRule = failure.FailureType.ToString(),
                        IsMissing = failure.FailureType == AuditScanFailureType.MissingNestedPrefab,
                        IsDirect = true,
                        Object = AssetDatabase.LoadAssetAtPath<GameObject>(failure.AssetPath)
                    });
                }
            }

            result.RefreshStatistics();
            return result;
        }

        private static string GetFailureTypeName(AuditScanFailureType failureType)
        {
            switch (failureType)
            {
                case AuditScanFailureType.InvalidPrefab:
                    return "无效Prefab";
                case AuditScanFailureType.PrefabLoadFailed:
                    return "加载失败";
                case AuditScanFailureType.MissingNestedPrefab:
                    return "Missing Nested Prefab";
                case AuditScanFailureType.PrefabUnloadFailed:
                    return "释放失败";
                default:
                    return "统计不完整";
            }
        }
    }

    [Serializable]
    internal sealed class AuditScanFailureResultViewDefinition : AuditResultViewDefinition
    {
        public override bool TryBuildColumns(ICollection<AuditResultColumnDefinition> columns)
        {
            columns.Add(new AuditResultColumnDefinition
            {
                Title = "Prefab资源名",
                Weight = 0.24f,
                Getter = AuditUtility.GetResourceDisplayName,
                TooltipGetter = AuditUtility.GetResourcePath,
                ClickAction = AuditUtility.Ping
            });
            columns.Add(new AuditResultColumnDefinition
            {
                Title = "物体路径",
                Weight = 0.30f,
                Getter = item => item.HierarchyPath,
                TooltipGetter = item => AuditUtility.GetFullLocation(item)
            });
            columns.Add(new AuditResultColumnDefinition
            {
                Title = "问题",
                Weight = 0.18f,
                Getter = item => item.ResultType
            });
            columns.Add(new AuditResultColumnDefinition
            {
                Title = "详情",
                Weight = 0.28f,
                Getter = item => item.Detail,
                TooltipGetter = item => item.Detail
            });
            return true;
        }
    }
}
