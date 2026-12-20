using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowManagementWindow
    {
        private string _suiteNotice = "";
        private readonly HashSet<string> _expandedSuiteItems = new(StringComparer.Ordinal);
        private bool SuiteFoldout(string key, string label)
        {
            bool expanded = EditorGUILayout.Foldout(_expandedSuiteItems.Contains(key), label, true);
            if (expanded) _expandedSuiteItems.Add(key); else _expandedSuiteItems.Remove(key);
            Observe("suite-foldout:" + key, expanded.ToString());
            return expanded;
        }
        private static string[] SplitIds(string ids) => (ids ?? "").Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();
        private static FlowReportArtifact SuiteExportReference(FlowStepSuiteRun suite) => suite?.terminal == true && suite.reportOutcome == "Written"
            ? suite.artifacts?.FirstOrDefault(item => item?.recordType == "suiteResult" && item.referenceVersion == 1 && item.suiteRunId == suite.suiteRunId) : null;
        private void DrawSuiteArtifactLinks(string key, FlowReportArtifact[] artifacts)
        {
            if (artifacts == null || artifacts.Length == 0 || !SuiteFoldout("artifacts:" + key, "产物（" + artifacts.Length + "）")) return;
            foreach (var artifact in artifacts)
            {
                EditorGUILayout.BeginHorizontal();
                EditorGUILayout.LabelField(artifact.kind + " · " + artifact.path, EditorStyles.wordWrappedMiniLabel);
                RevealButton("定位文件", artifact.path);
                EditorGUILayout.EndHorizontal();
            }
        }
        private static void RevealButton(string label, string path)
        {
            using (new EditorGUI.DisabledScope(string.IsNullOrEmpty(path)))
                if (GUILayout.Button(label, GUILayout.Width(90))) EditorUtility.RevealInFinder(Path.GetFullPath(path));
        }
        private void SuiteUiFailure(Exception exception)
        {
            _suiteNotice = exception.GetBaseException().Message;
            CodingRiver.UPilot.Logger.LogException(exception);
        }
    }
}
