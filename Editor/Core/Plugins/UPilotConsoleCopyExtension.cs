// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    // Optional native Console UI only. MCP Console services never depend on this switch.
    internal static class UPilotConsoleCopyExtension
    {
        internal const int MaximumRows = 2000;
        internal const int MaximumUtf8Bytes = 1024 * 1024;
        private const float NativeConsoleToolbarHeight = 18f;
        private const float NativeConsoleListBottomPadding = 3f;
        private const int DefaultRowHeight = 22;
        private static FieldInfo _globalHandler, _listView, _listHeight, _row, _selectedItems,
            _initialRow, _totalRows, _rowHeight, _scrollPos, _selectionChanged;
        private static Type _consoleType;
        private static int _generation;
        internal static bool IsEnabled { get; private set; }
        internal static string UnavailableReason { get; private set; } = string.Empty;

        internal static void Enable()
        {
            if (IsEnabled) return;
            if (!CacheNativeUi())
            {
                UnavailableReason = "当前 Unity 的原生 Console 私有接口不兼容。";
                throw new NotSupportedException(UnavailableReason);
            }
            var handler = (EditorApplication.CallbackFunction)OnGlobalEditorEvent;
            var current = _globalHandler.GetValue(null) as Delegate;
            _globalHandler.SetValue(null, Delegate.Combine(Delegate.Remove(current, handler), handler));
            UnavailableReason = string.Empty;
            IsEnabled = true;
            _generation++;
        }

        internal static void Disable()
        {
            IsEnabled = false;
            _generation++;
            if (_globalHandler == null) return;
            var current = _globalHandler.GetValue(null) as Delegate;
            _globalHandler.SetValue(null, Delegate.Remove(current, (EditorApplication.CallbackFunction)OnGlobalEditorEvent));
        }

        private static bool CacheNativeUi()
        {
            const BindingFlags instance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            _globalHandler = typeof(EditorApplication).GetField("globalEventHandler", BindingFlags.Static | BindingFlags.NonPublic);
            _consoleType = typeof(EditorWindow).Assembly.GetType("UnityEditor.ConsoleWindow");
            _listView = _consoleType?.GetField("m_ListView", instance);
            _listHeight = _consoleType?.GetField("ms_LVHeight", instance);
            var listType = _listView?.FieldType;
            _row = listType?.GetField("row", instance);
            _selectedItems = listType?.GetField("selectedItems", instance);
            _initialRow = listType?.GetField("initialRow", instance);
            _totalRows = listType?.GetField("totalRows", instance);
            _rowHeight = listType?.GetField("rowHeight", instance);
            _scrollPos = listType?.GetField("scrollPos", instance);
            _selectionChanged = listType?.GetField("selectionChanged", instance);
            return _globalHandler != null && _consoleType != null && _listView != null && _listHeight != null
                && _row != null && _selectedItems != null && _initialRow != null && _totalRows != null
                && _rowHeight != null && _scrollPos != null && _selectionChanged != null
                && UPilotConsoleLogReader.Default.IsAvailable;
        }

        private static void OnGlobalEditorEvent()
        {
            var current = Event.current;
            if (!IsEnabled || current == null || !(current.type == EventType.ContextClick
                || (current.type == EventType.MouseDown && current.button == 1))) return;
            var window = EditorWindow.mouseOverWindow ?? EditorWindow.focusedWindow;
            if (window == null || !_consoleType.IsInstanceOfType(window)) return;
            try
            {
                if (!TryResolveNativeConsoleRow(window, current.mousePosition, out int row, out int total, out object list)) return;
                var selected = GetNativeSelectedRows(list, -1, total);
                if (selected.Count == 0)
                {
                    EnsureNativeRowSelected(list, row, total);
                    selected = GetNativeSelectedRows(list, row, total);
                }

                // Snapshot the actual text now: a menu callback must never re-read mutable row indices.
                string frozenText = string.Empty, reason = string.Empty;
                bool canCopy = false;
                UPilotConsoleLogReader.Default.WithEntries(reader =>
                    canCopy = TryBuildSnapshot(selected, index =>
                    {
                        if (!reader.TryRead(index, out var message, out _, out _))
                            throw new InvalidOperationException("Console 选区已变化，无法读取日志行 " + index + "。");
                        return message;
                    }, out frozenText, out reason));
                var menu = new GenericMenu();
                if (canCopy)
                {
                    int generation = _generation;
                    menu.AddItem(new GUIContent("复制选中日志正文 (" + selected.Count + ")"), false, () =>
                    {
                        if (!IsEnabled || generation != _generation) return;
                        try { EditorGUIUtility.systemCopyBuffer = frozenText; }
                        catch (Exception ex) { Logger.LogException(new InvalidOperationException("[UPilot] 复制 Console 日志到剪贴板失败。", ex)); }
                    });
                }
                else menu.AddDisabledItem(new GUIContent(reason));
                menu.ShowAsContext();
                current.Use();
            }
            catch (Exception ex)
            {
                UnavailableReason = "Console 复制增强运行失败，已停用；请查看 Unity Console。";
                try { Disable(); }
                catch (Exception disableFailure) { Logger.LogException(new InvalidOperationException("[UPilot] 退订 Console 复制增强失败。", disableFailure)); }
                Logger.LogException(new InvalidOperationException("[UPilot] Console 复制增强失败。", ex));
            }
        }

        internal static bool TryBuildSnapshot(IEnumerable<int> rows, Func<int, string> read,
            out string text, out string reason)
        {
            var sorted = new SortedSet<int>(rows);
            text = string.Empty;
            reason = string.Empty;
            if (sorted.Count > MaximumRows)
            {
                reason = "最多复制 " + MaximumRows + " 条日志";
                return false;
            }
            var builder = new StringBuilder();
            int bytes = 0;
            int newlineBytes = Encoding.UTF8.GetByteCount(Environment.NewLine);
            foreach (var index in sorted)
            {
                var raw = read(index) ?? string.Empty;
                if (raw.Length > MaximumUtf8Bytes)
                {
                    reason = "日志正文超过 1 MiB，请减少选区";
                    return false;
                }
                var message = raw.TrimEnd('\r', '\n');
                if (message.Length == 0) continue;
                long required = (long)Encoding.UTF8.GetByteCount(message) + (builder.Length == 0 ? 0 : newlineBytes);
                if (required + bytes > MaximumUtf8Bytes)
                {
                    reason = "日志正文超过 1 MiB，请减少选区";
                    return false;
                }
                if (builder.Length > 0) builder.AppendLine();
                builder.Append(message);
                bytes += (int)required;
            }
            text = builder.ToString();
            if (text.Length != 0) return true;
            reason = "选中日志没有可复制的正文";
            return false;
        }

        private static bool TryResolveNativeConsoleRow(
            EditorWindow consoleWindow,
            Vector2 mousePosition,
            out int row,
            out int totalCount,
            out object listView)
        {
            row = -1;
            totalCount = 0;
            listView = null;

            if (!IsEnabled || consoleWindow == null || _listView == null)
            {
                return false;
            }

            listView = _listView.GetValue(consoleWindow);
            if (listView == null)
            {
                return false;
            }

            int consoleCount = UPilotConsoleLogReader.Default.GetCount();
            // totalRows 是筛选后的可见行数；0 也是有效值，不能回退到其他计数。
            totalCount = GetIntField(_totalRows, listView, consoleCount);
            if (totalCount <= 0)
            {
                return false;
            }

            // 全局回调的坐标属于宿主视图；Console.OnGUI 的原点则位于页签下方的内容区。
            // 不减去这个偏移会把第一行误算成后面的行，单行列表因此直接越界。
            Rect contentRect = consoleWindow.rootVisualElement.worldBound;
            if (!contentRect.Contains(mousePosition))
            {
                return false;
            }

            mousePosition -= contentRect.position;
            int listHeight = GetIntField(_listHeight, consoleWindow, 0);
            float viewportY = mousePosition.y - NativeConsoleToolbarHeight;
            if (viewportY < 0 || (listHeight > 0 && viewportY >= listHeight))
            {
                return false;
            }

            int rowHeight = Mathf.Max(1, GetIntField(_rowHeight, listView, DefaultRowHeight));
            Vector2 scrollPos = GetVector2Field(_scrollPos, listView, Vector2.zero);
            // Console 的选中/自动滚底逻辑可能留下负值或过大的滚动位置。
            // 全局事件到达时原生 ScrollView 未必已校正它，不能直接用该值计算行号。
            // ListViewGUI 在最后一行后保留 3px，计算有效滚动范围时也需计入。
            float scrollY = Mathf.Max(0.0f, scrollPos.y);
            if (listHeight > 0)
            {
                float contentHeight = totalCount * (float)rowHeight + NativeConsoleListBottomPadding;
                scrollY = Mathf.Min(scrollY, Mathf.Max(0.0f, contentHeight - listHeight));
            }

            float listY = viewportY + scrollY;
            row = Mathf.FloorToInt(listY / rowHeight);
            return row >= 0 && row < totalCount;
        }
        private static void EnsureNativeRowSelected(object listView, int row, int totalCount)
        {
            if (listView == null || _selectedItems == null)
            {
                return;
            }

            bool[] selectedItems = _selectedItems.GetValue(listView) as bool[];
            if (selectedItems == null)
            {
                selectedItems = new bool[totalCount];
                _selectedItems.SetValue(listView, selectedItems);
            }
            else if (selectedItems.Length != totalCount)
            {
                Array.Resize(ref selectedItems, totalCount);
                _selectedItems.SetValue(listView, selectedItems);
            }

            if (row >= 0 && row < selectedItems.Length && selectedItems[row])
            {
                return;
            }

            for (int i = 0; i < selectedItems.Length; i++)
            {
                selectedItems[i] = false;
            }

            if (row >= 0 && row < selectedItems.Length)
            {
                selectedItems[row] = true;
            }

            SetFieldValue(_row, listView, row);
            SetFieldValue(_initialRow, listView, row);
            SetFieldValue(_selectionChanged, listView, true);
        }

        private static List<int> GetNativeSelectedRows(object listView, int fallbackRow, int totalCount)
        {
            var rows = new List<int>();
            bool[] selectedItems = _selectedItems != null
                ? _selectedItems.GetValue(listView) as bool[]
                : null;

            if (selectedItems != null)
            {
                int count = Mathf.Min(selectedItems.Length, totalCount);
                for (int i = 0; i < count; i++)
                {
                    if (selectedItems[i])
                    {
                        rows.Add(i);
                        if (rows.Count > MaximumRows) break;
                    }
                }
            }

            if (rows.Count == 0)
            {
                int activeRow = GetIntField(_row, listView, -1);
                if (activeRow >= 0 && activeRow < totalCount)
                {
                    rows.Add(activeRow);
                }
            }

            if (rows.Count == 0 && fallbackRow >= 0 && fallbackRow < totalCount)
            {
                rows.Add(fallbackRow);
            }

            return rows;
        }

        private static int GetIntField(FieldInfo field, object target, int fallback)
        {
            if (field == null || target == null)
            {
                return fallback;
            }

            return Convert.ToInt32(field.GetValue(target));
        }

        private static Vector2 GetVector2Field(FieldInfo field, object target, Vector2 fallback)
        {
            if (field == null || target == null)
            {
                return fallback;
            }

            object value = field.GetValue(target);
            return value is Vector2 vector ? vector : fallback;
        }

        private static void SetFieldValue(FieldInfo field, object target, object value)
        {
            if (field == null || target == null)
            {
                return;
            }

            try
            {
                field.SetValue(target, value);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("[UPilot] 写入 Console 选区字段失败：" + field.Name, ex);
            }
        }
    }
}
