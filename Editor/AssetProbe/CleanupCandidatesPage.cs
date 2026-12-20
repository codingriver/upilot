using System;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    internal sealed class CleanupCandidatesPage : AuditPageBase, IAuditTargetPage
    {
        private string m_folder = "Assets";
        private string m_keep = "";
        private string m_review = "";

        public CleanupCandidatesPage() : base(AuditMode.CleanupCandidates) { }
        public override AuditPageId PageId => AuditPageId.Dependency;
        protected override string TargetName => m_folder;
        protected override string ScopeDescription => m_folder;

        public bool TrySetTarget(UnityEngine.Object target, out string error)
        {
            if (!AssetWorkbenchNavigation.ValidateTarget(target, Mode, IsRunning, out error)) return false;
            m_folder = AssetDatabase.GetAssetPath(target);
            ResetNavigationResult();
            return true;
        }

        protected override void DrawOptions()
        {
            AuditUtility.DrawAssetFolderField(ref m_folder, "候选目录", false);
            EditorGUILayout.LabelField("保留的资产或目录（每行一个路径或 GUID）");
            m_keep = EditorGUILayout.TextArea(m_keep);
            EditorGUILayout.LabelField("动态用途待核查的资产或目录（每行一个路径或 GUID）");
            m_review = EditorGUILayout.TextArea(m_review);
            EditorGUILayout.HelpBox("检查 Assets 和 Packages 的已导入依赖。字符串加载及项目设置引用需要调用方补充保留项。", MessageType.Info);
        }

        protected override bool ValidateInput(out string error)
        {
            bool valid = (m_folder == "Assets" || m_folder.StartsWith("Assets/", StringComparison.Ordinal))
                && AssetDatabase.IsValidFolder(m_folder);
            error = valid ? null : "请选择 Assets 下的有效目录。";
            return valid;
        }

        private static string[] Lines(string value) => value.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim()).Where(line => line.Length > 0).Distinct().ToArray();

        protected override AuditRequest CaptureRequest() => new AuditRequest {
            mode = Mode.ToString(), folder = m_folder, scope = "AssetFolder", strategy = "UnityAssetDatabase",
            keepPaths = Lines(m_keep), reviewPaths = Lines(m_review)
        };

        protected override float ResultActionsHeight => 30f;

        protected override void DrawResultActions()
        {
            var rows = CheckedResultItems.Count > 0 ? CheckedResultItems : SelectedResultItems;
            using (new EditorGUI.DisabledScope(IsRunning || rows.Count == 0 ||
                rows.Any(row => row.ResultType != CleanupCandidatesScanner.Candidate)))
            {
                if (GUILayout.Button("预填所选候选的删除预览"))
                    AssetProbeWindow.OpenOperation("asset_delete", new AssetDeleteParameters {
                        assetGuids = rows.Select(row => row.Guid).Distinct().ToArray()
                    });
            }
        }
    }
}
