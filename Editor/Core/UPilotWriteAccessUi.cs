// -----------------------------------------------------------------------
// UPilot Editor - shared project write-access controls.
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using System.Globalization;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    internal enum UPilotWriteAccessChange
    {
        None,
        Approved,
        Revoked,
    }

    internal static class UPilotWriteAccessUi
    {
        internal const string DetailedTitle = "Agent 操作授权";

        internal static string GetStatusLabel(bool approved)
        {
            return approved ? "已允许" : "未授权（只读）";
        }

        internal static string GetActionLabel(bool approved)
        {
            return approved ? "撤销授权" : "允许授权";
        }

        internal static string GetCompactDescription(UPilotSafetyConfig safety)
        {
            if (safety?.writeAccessApproved != true)
                return "当前项目为 Safe 模式，写入工具会被拒绝。";

            return "授权时间：" + FormatApprovalTime(safety.writeAccessApprovedAtUtc);
        }

        internal static string FormatApprovalTime(string approvedAtUtc)
        {
            if (!DateTimeOffset.TryParse(
                    approvedAtUtc,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind,
                    out var approvedAt))
            {
                return "未记录";
            }

            return approvedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        }

        internal static UPilotWriteAccessChange DrawActionButton(
            bool approved,
            float width,
            float height,
            GUIStyle style = null)
        {
            var clicked = style == null
                ? GUILayout.Button(GetActionLabel(approved), GUILayout.Width(width), GUILayout.Height(height))
                : GUILayout.Button(GetActionLabel(approved), style, GUILayout.Width(width), GUILayout.Height(height));
            if (!clicked)
                return UPilotWriteAccessChange.None;

            var approve = !approved;
            UPilotProjectConfig.SetProjectWriteAccess(approve);

            return approve ? UPilotWriteAccessChange.Approved : UPilotWriteAccessChange.Revoked;
        }

        internal static UPilotWriteAccessChange DrawDetailedControl()
        {
            var safety = UPilotProjectConfig.Current.safety ?? new UPilotSafetyConfig();
            var approved = safety.writeAccessApproved;
            var change = UPilotWriteAccessChange.None;

            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    using (new EditorGUILayout.VerticalScope())
                    {
                        EditorGUILayout.LabelField(DetailedTitle, EditorStyles.miniBoldLabel);
                        EditorGUILayout.LabelField(
                            approved ? "已允许 Agent 修改当前项目" : "Safe 模式：写入工具会被拒绝",
                            EditorStyles.wordWrappedMiniLabel);
                    }

                    GUILayout.FlexibleSpace();
                    change = DrawActionButton(approved, 76f, 22f, EditorStyles.miniButton);
                }

                if (approved)
                    EditorGUILayout.LabelField("授权时间：" + FormatApprovalTime(safety.writeAccessApprovedAtUtc), EditorStyles.miniLabel);

                EditorGUILayout.Space(2f);
                EditorGUILayout.LabelField("当前项目", EditorStyles.miniLabel);
                EditorGUILayout.SelectableLabel(
                    UPilotProjectConfig.ProjectRoot,
                    EditorStyles.textField,
                    GUILayout.Height(EditorGUIUtility.singleLineHeight));
                EditorGUILayout.LabelField("配置文件", EditorStyles.miniLabel);
                EditorGUILayout.SelectableLabel(
                    UPilotProjectConfig.ConfigPath,
                    EditorStyles.textField,
                    GUILayout.Height(EditorGUIUtility.singleLineHeight));
                EditorGUILayout.LabelField(
                    "权限修改由 MCP 服务热加载，不需要刷新工具注册列表。",
                    EditorStyles.wordWrappedMiniLabel);
            }

            return change;
        }
    }
}
