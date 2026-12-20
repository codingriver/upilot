using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowManagementWindow
    {
        private string _expandedCompileDiagnostic;
        private const string NoCompileIdentity = "已确认编译失败，无法关联当次编译";
        private const string NoCompileErrors = "已关联编译，错误明细暂不可用";

        private static string CompilerLocation(FlowSourceCompilerError error, bool full)
        {
            string file = full ? error.file : Path.GetFileName(error.file);
            return (file ?? "") + (error.line > 0 ? ":" + error.line : "")
                + (full && error.column > 0 ? ":" + error.column : "");
        }

        private static string CompileReason(FlowSourceCompileDiagnostic diagnostic)
        {
            var first = diagnostic.errors?.FirstOrDefault();
            string reason = diagnostic.hasErrorCount && diagnostic.errorCount == 0 ? "未记录到 Error 级别的编译诊断" : NoCompileErrors;
            if (first != null)
            {
                string message = first.message ?? "";
                if (!string.IsNullOrEmpty(first.code))
                {
                    int prefix = message.IndexOf(first.code + ":", StringComparison.Ordinal);
                    if (prefix >= 0) message = message.Substring(prefix + first.code.Length + 1).TrimStart();
                }
                reason = "首条编译错误  " + first.code + "  " + CompilerLocation(first, false) + "  " + message + (first.messageTruncated ? "…" : "");
            }
            return reason + "\n" + (!string.IsNullOrEmpty(diagnostic.compileOperationId)
                ? "编译操作 ID  " + diagnostic.compileOperationId : "编译周期 ID  " + diagnostic.unityCompileCycleId);
        }

        internal static string SourceCompileReason(FlowSourceBatchCheckpoint batch, FlowSourceBatchItem item)
        {
            if (item.compileDiagnosticUnavailableReason == FlowSourceCompileDiagnostic.IdentityUnavailable) return NoCompileIdentity;
            if (string.IsNullOrEmpty(item.compileDiagnosticRef)) return null;
            var diagnostic = batch.compileDiagnostics?.FirstOrDefault(d => d.id == item.compileDiagnosticRef);
            return diagnostic == null ? NoCompileIdentity : CompileReason(diagnostic);
        }

        private void DrawSourceCompileDiagnostics(FlowSourceBatchCheckpoint batch)
        {
            if (batch?.items == null) return;
            int missing = batch.items.Count(item => item.compileDiagnosticUnavailableReason == FlowSourceCompileDiagnostic.IdentityUnavailable);
            if (missing > 0) EditorGUILayout.HelpBox(NoCompileIdentity + "（" + missing + " 个来源）", MessageType.Error);
            foreach (var d in batch.compileDiagnostics ?? Array.Empty<FlowSourceCompileDiagnostic>())
            {
                var items = batch.items.Where(item => item.compileDiagnosticRef == d.id).ToArray();
                string summary = "批次准备失败 · " + items.Length + " 个来源受同一次 Unity 编译失败影响\n" + CompileReason(d);
                EditorGUILayout.HelpBox(summary, MessageType.Error);
                Observe("编译失败摘要", summary);
                string key = batch.batchId + "/" + d.id;
                string count = d.hasErrorCount ? "（" + d.errorCount + "）" : "";
                bool open = EditorGUILayout.Foldout(_expandedCompileDiagnostic == key, "错误明细" + count, true);
                if (!open) { if (_expandedCompileDiagnostic == key) _expandedCompileDiagnostic = null; continue; }
                _expandedCompileDiagnostic = key;
                EditorGUILayout.LabelField("受影响来源：" + string.Join("、", items.Select(item => item.displayName ?? item.id)), EditorStyles.wordWrappedMiniLabel);
                foreach (var error in d.errors ?? Array.Empty<FlowSourceCompilerError>())
                {
                    string location = CompilerLocation(error, true);
                    string path = error.file ?? "";
                    var asset = (path.StartsWith("Assets/", StringComparison.Ordinal) || path.StartsWith("Packages/", StringComparison.Ordinal))
                        ? AssetDatabase.LoadAssetAtPath<MonoScript>(path) : null;
                    if (asset != null)
                    {
                        if (GUILayout.Button(location, EditorStyles.linkLabel))
                            AssetDatabase.OpenAsset(asset, Math.Max(1, error.line), Math.Max(0, error.column));
                    }
                    else if (!string.IsNullOrEmpty(location)) EditorGUILayout.LabelField(location);
                    EditorGUILayout.LabelField(error.message + (error.messageTruncated ? "…" : ""), EditorStyles.wordWrappedLabel);
                }
                if (d.errorsTruncated) EditorGUILayout.LabelField("仅展示前 " + d.errors.Length + " 条错误。", EditorStyles.miniLabel);
            }
        }
    }
}
