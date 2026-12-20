#if UNITY_EDITOR
using UnityEditor;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    /// <summary>
    /// AssetProbe 统一的可滚动提示与二次确认窗口。
    /// </summary>
    public class AssetProbeScrollableDialog : EditorWindow
    {
        private string m_message;
        private string m_copyText;
        private string m_confirmButtonText = "OK";
        private string m_cancelButtonText;
        private bool m_richText;
        private bool m_showCancelButton;
        private bool m_confirmed;
        private Vector2 m_scroll;

        public static void ShowDialog(string title, string message)
        {
            ShowDialog(title, message, false, null);
        }

        /// <summary>
        /// richText=true 时 message 支持 &lt;color=...&gt; 等富文本标签用于高亮显示；
        /// copyText 为“复制全部”按钮写入剪贴板的纯文本（留空则回退去除标签的 message）。
        /// </summary>
        public static void ShowDialog(string title, string message, bool richText, string copyText)
        {
            var window = CreateDialog(title, message, richText, copyText);
            window.ShowUtility();
        }

        /// <summary>
        /// 显示可滚动的模态确认窗口。点击确认按钮返回 true；点击取消按钮或关闭窗口返回 false。
        /// </summary>
        public static bool ShowConfirmDialog(
            string title,
            string message,
            string confirmButtonText,
            string cancelButtonText,
            bool richText = false,
            string copyText = null)
        {
            var window = CreateDialog(title, message, richText, copyText);
            window.m_confirmButtonText = string.IsNullOrEmpty(confirmButtonText) ? "确定" : confirmButtonText;
            window.m_cancelButtonText = string.IsNullOrEmpty(cancelButtonText) ? "取消" : cancelButtonText;
            window.m_showCancelButton = true;
            window.ShowModalUtility();
            return window.m_confirmed;
        }

        private static AssetProbeScrollableDialog CreateDialog(
            string title,
            string message,
            bool richText,
            string copyText)
        {
            var window = CreateInstance<AssetProbeScrollableDialog>();
            window.titleContent = new GUIContent(title);
            window.m_message = message ?? string.Empty;
            window.m_richText = richText;
            window.m_copyText = copyText ?? StripRichText(window.m_message);
            window.minSize = new Vector2(640f, 420f);
            window.position = new Rect(
                Screen.currentResolution.width * 0.5f - 320f,
                Screen.currentResolution.height * 0.5f - 260f,
                720f,
                520f);
            return window;
        }

        private static string StripRichText(string text)
        {
            return string.IsNullOrEmpty(text)
                ? string.Empty
                : System.Text.RegularExpressions.Regex.Replace(text, "<.*?>", string.Empty);
        }

        private void OnGUI()
        {
            EditorGUILayout.Space(8f);
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.Space(8f);
                EditorGUILayout.LabelField(titleContent.text, EditorStyles.boldLabel);
                GUILayout.Space(8f);
            }

            EditorGUILayout.Space(4f);
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.Space(8f);
                m_scroll = EditorGUILayout.BeginScrollView(
                    m_scroll,
                    GUI.skin.box,
                    GUILayout.ExpandHeight(true));

                var style = new GUIStyle(EditorStyles.wordWrappedLabel)
                {
                    richText = m_richText,
                    padding = new RectOffset(8, 8, 8, 8),
                };
                var content = new GUIContent(m_message);
                var width = Mathf.Max(100f, position.width - 48f);
                var height = Mathf.Max(position.height - 116f, style.CalcHeight(content, width) + 20f);
                if (m_richText)
                {
                    // SelectableLabel 对富文本标签支持不佳，富文本模式改用只读文本框展示 <color> 高亮。
                    EditorGUILayout.LabelField(m_message, style, GUILayout.MinHeight(height));
                }
                else
                {
                    EditorGUILayout.SelectableLabel(m_message, style, GUILayout.MinHeight(height));
                }
                EditorGUILayout.EndScrollView();
                GUILayout.Space(8f);
            }

            EditorGUILayout.Space(8f);
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.FlexibleSpace();
                if (GUILayout.Button("复制全部", GUILayout.Width(90f), GUILayout.Height(26f)))
                {
                    EditorGUIUtility.systemCopyBuffer = m_copyText;
                }

                if (GUILayout.Button(m_confirmButtonText, GUILayout.Width(90f), GUILayout.Height(26f)))
                {
                    m_confirmed = true;
                    Close();
                }

                if (m_showCancelButton
                    && GUILayout.Button(m_cancelButtonText, GUILayout.Width(90f), GUILayout.Height(26f)))
                {
                    m_confirmed = false;
                    Close();
                }
                GUILayout.Space(8f);
            }
            EditorGUILayout.Space(8f);
        }
    }
}
#endif
