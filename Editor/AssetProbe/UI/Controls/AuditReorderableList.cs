using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using InternalReorderableList = UnityEditorInternal.ReorderableList;

namespace Codingriver.AssetProbe.Editor
{
    /// <summary>
    /// AssetProbe 审计结果列表配置。
    /// </summary>
    public sealed class ReorderableListOptions
    {
        public bool Draggable;
        public bool ReadOnly = true;
        public float ElementHeight = 22f;

        public static ReorderableListOptions AuditReadOnly => new ReorderableListOptions
        {
            Draggable = false,
            ReadOnly = true,
            ElementHeight = 22f
        };
    }

    /// <summary>
    /// AssetProbe 专用的 ReorderableList 包装器。
    /// 仅保留结果列表需要的只读绘制、主行选择、双击和固定高度滚动能力，方便整目录迁移。
    /// </summary>
    /// <typeparam name="T">列表元素类型。</typeparam>
    public sealed class ReorderableList<T>
    {
        private readonly List<T> m_dataList;
        private readonly InternalReorderableList m_list;
        private readonly string m_headerText;
        private readonly Action<Rect, int, T> m_drawElement;

        private ReorderableListOptions m_options = ReorderableListOptions.AuditReadOnly;
        private Vector2 m_scrollPosition;
        private float m_height = 120f;

        public ReorderableList(
            List<T> dataList,
            string headerText,
            Action<Rect, int, T> drawElement)
        {
            m_dataList = dataList ?? throw new ArgumentNullException(nameof(dataList));
            m_headerText = string.IsNullOrEmpty(headerText) ? "审计结果" : headerText;
            m_drawElement = drawElement;

            m_list = new InternalReorderableList(m_dataList, typeof(T))
            {
                drawHeaderCallback = DrawHeader,
                drawElementCallback = DrawElement,
                displayAdd = false,
                displayRemove = false,
                footerHeight = 0f
            };

            ApplyOptions();
        }

        public Action<Rect> OnDrawHeader { get; set; }

        public Action<int, T> OnSelectionChanged { get; set; }

        public Action<int, T> OnDoubleClick { get; set; }

        public Action<int, T> OnContextClick { get; set; }

        public Func<Rect, int, T, bool> CanHandleRowMouse { get; set; }

        public int SelectedIndex => m_list.index;

        public T SelectedItem => SelectedIndex >= 0 && SelectedIndex < m_dataList.Count
            ? m_dataList[SelectedIndex]
            : default;

        public void ClearSelection()
        {
            m_list.index = -1;
        }

        public void SetSelectedIndex(int index)
        {
            m_list.index = index >= 0 && index < m_dataList.Count ? index : -1;
        }

        public ReorderableList<T> Set(float height)
        {
            m_height = Mathf.Max(80f, height);
            return this;
        }

        public ReorderableList<T> SetOptions(ReorderableListOptions options)
        {
            m_options = options ?? ReorderableListOptions.AuditReadOnly;
            ApplyOptions();
            return this;
        }

        public void DoLayoutList()
        {
            NormalizeSelection();
            ApplyOptions();

            EditorGUILayout.Space(2f);
            m_scrollPosition = EditorGUILayout.BeginScrollView(m_scrollPosition, GUILayout.Height(m_height));
            m_list.DoLayoutList();
            EditorGUILayout.EndScrollView();
            EditorGUILayout.Space(2f);
        }

        private void ApplyOptions()
        {
            m_list.draggable = !m_options.ReadOnly && m_options.Draggable;
            m_list.elementHeight = Mathf.Max(18f, m_options.ElementHeight);
            m_list.displayAdd = false;
            m_list.displayRemove = false;
            m_list.footerHeight = 0f;
        }

        private void NormalizeSelection()
        {
            if (m_dataList.Count == 0)
            {
                m_list.index = -1;
            }
            else if (m_list.index >= m_dataList.Count)
            {
                m_list.index = m_dataList.Count - 1;
            }
        }

        private void DrawHeader(Rect rect)
        {
            string countText = $"Count: {m_dataList.Count}";
            Vector2 countSize = EditorStyles.miniLabel.CalcSize(new GUIContent(countText));
            Rect countRect = new Rect(rect.xMax - countSize.x, rect.y, countSize.x, rect.height);
            Rect contentRect = new Rect(rect.x, rect.y, Mathf.Max(0f, rect.width - countSize.x - 8f), rect.height);

            if (OnDrawHeader != null)
            {
                OnDrawHeader(contentRect);
            }
            else
            {
                EditorGUI.LabelField(contentRect, m_headerText, EditorStyles.boldLabel);
            }

            EditorGUI.LabelField(countRect, countText, EditorStyles.miniLabel);
        }

        private void DrawElement(Rect rect, int index, bool isActive, bool isFocused)
        {
            if (index < 0 || index >= m_dataList.Count)
            {
                return;
            }

            Event currentEvent = Event.current;
            bool canHandleRowMouse = CanHandleRowMouse == null ||
                                     CanHandleRowMouse(rect, index, m_dataList[index]);
            if (canHandleRowMouse && currentEvent.type == EventType.MouseDown &&
                rect.Contains(currentEvent.mousePosition))
            {
                m_list.index = index;
                OnSelectionChanged?.Invoke(index, m_dataList[index]);
                if (currentEvent.button == 1)
                {
                    OnContextClick?.Invoke(index, m_dataList[index]);
                    currentEvent.Use();
                }
                else if (currentEvent.button == 0 && currentEvent.clickCount == 2)
                {
                    OnDoubleClick?.Invoke(index, m_dataList[index]);
                    currentEvent.Use();
                }
            }

            m_drawElement?.Invoke(rect, index, m_dataList[index]);
        }
    }
}
