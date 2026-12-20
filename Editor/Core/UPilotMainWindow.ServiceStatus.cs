// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    public sealed partial class UPilotMainWindow
    {
        private async void RefreshConfigurationAssessment()
        {
            try
            {
                await UPilotSetupState.InspectConfigurationAsync();
                if (this != null) Repaint();
            }
            catch (Exception error)
            {
                ReportMainWindowException("检查当前项目配置失败", error);
                if (this != null) ShowExceptionNotice("检查当前项目配置失败", error);
            }
        }

        // The wizard and dashboard share the same authoritative lifecycle projection.
        private void DrawServiceLifecycleStatus(Lifecycle.LifecycleSnapshot lifecycle)
        {
            var snapshot = UPilotQuickStart.ProjectServiceLifecycle(lifecycle);
            EditorGUILayout.LabelField("服务状态：" + snapshot.Title, EditorStyles.boldLabel);
            EditorGUILayout.LabelField(snapshot.Message, EditorStyles.wordWrappedMiniLabel);
        }

        private void DrawConfigurationNotice(UPilotMainState serviceState, bool needsSetup)
        {
            if (serviceState == UPilotMainState.Stopped && UPilotBootstrap.IsAdoptingExistingConfiguration)
            {
                EditorGUILayout.HelpBox("正在检查已有配置…", MessageType.Info);
                return;
            }
            if (serviceState == UPilotMainState.Stopped && !string.IsNullOrEmpty(UPilotBootstrap.AutomaticStartFailure))
                EditorGUILayout.HelpBox("自动启动未完成：" + UPilotBootstrap.AutomaticStartFailure, MessageType.Error);

            var assessment = UPilotSetupState.CurrentConfigurationAssessment;
            if (assessment == null)
            {
                if (needsSetup) EditorGUILayout.HelpBox("正在检查当前项目配置。", MessageType.Info);
                return;
            }
            if (assessment.Kind == UPilotSetupConfigurationKind.InvalidConfiguration)
            {
                EditorGUILayout.HelpBox(assessment.Message, MessageType.Error);
                if (!needsSetup && GUILayout.Button("检查项目配置")) EnterSetupView();
            }
            else if (assessment.Kind == UPilotSetupConfigurationKind.IntegrationBusy)
            {
                EditorGUILayout.HelpBox(assessment.Message, MessageType.Warning);
                if (!needsSetup && GUILayout.Button("重新检查配置")) EnterSetupView();
            }
            else if (needsSetup && !string.IsNullOrEmpty(assessment.Message))
                EditorGUILayout.HelpBox(assessment.Message, MessageType.Info);
        }

        private void DrawPreparationTaskStatus(bool updateProgressVisible)
        {
            var progress = UPilotQuickStart.PreparationProgress;
            var download = UPilotServerRuntimeService.Instance.DownloadState;
            if (!string.IsNullOrEmpty(progress))
            {
                EditorGUILayout.HelpBox("服务修复：" + progress, MessageType.Info);
                if (download.IsRunning && !updateProgressVisible)
                {
                    var rect = EditorGUILayout.GetControlRect(false, 18f);
                    EditorGUI.ProgressBar(rect, UPilotDownloadHelper.GetProgress(download), download.Phase);
                }
            }
        }

        // Presentation only: preserve the owner snapshot and full errors in the foldout.
        internal static string BuildServiceStatusSummary(UPilotMainSnapshot snapshot, string details, bool hasFailure)
        {
            if (hasFailure)
            {
                if (!string.IsNullOrEmpty(details) && details.IndexOf("VERSION_MISMATCH", StringComparison.Ordinal) >= 0)
                    return "版本不一致：Bridge " + ReadDiagnosticVersion(details, "bridgeVersion=") +
                        " / Server " + ReadDiagnosticVersion(details, "serverVersion=");
                var start = snapshot.Message?.IndexOf("\nFSM：", StringComparison.Ordinal) ?? -1;
                if (snapshot.State == UPilotMainState.NeedsRepair && start > 0)
                    return snapshot.Message.Substring(0, start);
                return "服务操作未完成，请展开状态诊断详情查看原因。";
            }

            var message = snapshot.Message ?? "";
            var diagnosticStart = message.IndexOf("\nFSM：", StringComparison.Ordinal);
            return diagnosticStart < 0 ? message : message.Substring(0, diagnosticStart);
        }

        private static string ReadDiagnosticVersion(string details, string field)
        {
            var start = details.IndexOf(field, StringComparison.Ordinal);
            if (start < 0) return "未知";
            start += field.Length;
            var end = start;
            while (end < details.Length && !char.IsWhiteSpace(details[end])) end++;
            var version = details.Substring(start, end - start);
            return string.IsNullOrEmpty(version) || version == "unknown" || version == "<unknown>" ? "未知" : version;
        }

        internal static string BuildServiceDiagnosticDetails(UPilotMainSnapshot snapshot,
            string preparationFailure, string authenticationError, string serverError)
        {
            var messages = new List<string>();
            foreach (var message in new[] { snapshot.Message, preparationFailure, authenticationError, serverError })
            {
                if (string.IsNullOrWhiteSpace(message)) continue;
                var detail = message.Trim();
                if (messages.Exists(existing => existing.IndexOf(detail, StringComparison.Ordinal) >= 0)) continue;
                messages.RemoveAll(existing => detail.IndexOf(existing, StringComparison.Ordinal) >= 0);
                messages.Add(detail);
            }
            return string.Join("\n\n", messages);
        }
    }
}
