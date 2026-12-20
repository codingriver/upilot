using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    internal sealed class DependencyManifestPage : AuditPageBase
    {
        private string m_inputs = "";
        public DependencyManifestPage() : base(AuditMode.DependencyManifest) { }
        public override AuditPageId PageId => AuditPageId.Dependency;
        protected override string TargetName => "多入口资产清单";
        protected override string ScopeDescription => TargetName;

        protected override void DrawOptions()
        {
            EditorGUILayout.LabelField("资产路径或 GUID，每行一个");
            if (GUILayout.Button("导入入口文本"))
            {
                string path = EditorUtility.OpenFilePanel("导入入口清单", "", "txt");
                if (!string.IsNullOrEmpty(path)) m_inputs = File.ReadAllText(path);
            }
            m_inputs = EditorGUILayout.TextArea(m_inputs, GUILayout.MaxHeight(110f));
        }

        protected override bool ValidateInput(out string error)
        {
            error = string.IsNullOrWhiteSpace(m_inputs) ? "请至少指定一个资产入口" : null;
            return error == null;
        }

        protected override AuditRequest CaptureRequest() => new AuditRequest {
            mode = Mode.ToString(), scope = "AssetSet", folder = "Assets", strategy = "UnityAssetDatabase",
            rootAssets = m_inputs.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim()).Where(s => s.Length != 0).Distinct().ToArray()
        };
    }
}
