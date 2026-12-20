// SPDX-License-Identifier: MIT
using PackageDiagnostics = CodingRiver.UPilot.PackageDiagnostics;
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Codingriver.AssetProbe.Editor
{
    /// <summary>A navigation page, not an audit task. Asset objects are resolved only for explicit actions or refresh.</summary>
    internal sealed class AssetWorkbenchPage : IDisposable
    {
        private const int PageSize = 20;
        private sealed class Location
        {
            internal string Path;
            internal Texture Icon;
            internal bool Missing;
            internal bool Folder;
        }

        private sealed class Row
        {
            internal AssetWorkbenchEntry Entry;
            internal Location Location;
        }

        private readonly AssetWorkbenchStore _store;
        private readonly Func<bool> _enabled;
        private readonly Func<Object> _selectedObject;
        private readonly Action<Object, AuditMode> _navigateAudit;
        private readonly Action _repaint;
        private readonly Dictionary<string, Location> _locations = new Dictionary<string, Location>(StringComparer.Ordinal);
        private Row[] _favorites = Array.Empty<Row>();
        private Row[] _recent = Array.Empty<Row>();
        private string[] _groups = { "全部分组", "未分组" };
        private string[] _namedGroups = Array.Empty<string>();
        private Object _target;
        private AssetWorkbenchEntry _targetEntry;
        private string _query = string.Empty;
        private string _filter = string.Empty;
        private string _newGroup = string.Empty;
        private string _error = string.Empty;
        private int _groupIndex, _favoritesPage, _recentPage;
        private Vector2 _scroll;
        private bool _disposed;

        internal AssetWorkbenchPage(Action<Object, AuditMode> navigateAudit, Action repaint)
            : this(navigateAudit, repaint, AssetWorkbenchStore.Shared, () => AuditPluginRuntime.Observe().enabled)
        {
        }

        internal AssetWorkbenchPage(Action<Object, AuditMode> navigateAudit, Action repaint,
            AssetWorkbenchStore store, Func<bool> enabled, Func<Object> selectedObject = null)
        {
            _navigateAudit = navigateAudit ?? throw new ArgumentNullException(nameof(navigateAudit));
            _repaint = repaint ?? throw new ArgumentNullException(nameof(repaint));
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _enabled = enabled ?? throw new ArgumentNullException(nameof(enabled));
            _selectedObject = selectedObject ?? (() => Selection.activeObject);
            _store.Changed += OnStoreChanged;
            EditorApplication.projectChanged += OnProjectChanged;
            Selection.selectionChanged += OnSelectionChanged;
            Execute("加载工作台视图", RefreshRows);
        }

        internal void ShowTarget(Object target)
        {
            if (_disposed || !_enabled()) return;
            Execute("显示资源", () =>
            {
                if (!AssetWorkbenchIdentity.TryCreate(target, out var entry, out var error))
                { ReportError("显示资源", error); return; }
                _target = target;
                _targetEntry = entry;
                _query = entry.path;
                if (_store.CanWrite && string.IsNullOrEmpty(_store.LastError)) _store.RecordRecent(entry);
                _repaint();
            });
        }

        internal void Draw(float height)
        {
            if (_disposed) return;
            EditorGUILayout.LabelField("资源工作台", EditorStyles.boldLabel);
            EditorGUILayout.LabelField("收藏常用资源与目录，从资源进入审计。收藏和最近访问仅保存在本机当前项目。", EditorStyles.wordWrappedMiniLabel);
            if (!string.IsNullOrEmpty(_store.LastError)) EditorGUILayout.HelpBox(_store.LastError, MessageType.Error);
            if (!string.IsNullOrEmpty(_error))
            {
                EditorGUILayout.HelpBox(_error, MessageType.Error);
                if (GUILayout.Button("关闭提示", GUILayout.Width(80f))) _error = string.Empty;
            }

            DrawQuery();
            DrawTarget();
            DrawDropArea();
            DrawFilter();

            // These arrays are detached view snapshots. A command may publish a new snapshot during OnGUI.
            Row[] favorites = _favorites;
            Row[] recent = _recent;
            _scroll = EditorGUILayout.BeginScrollView(_scroll, GUILayout.MinHeight(100f),
                GUILayout.MaxHeight(Mathf.Max(150f, height - 225f)));
            try
            {
                DrawRows("常用资源 / 目录", favorites, true, ref _favoritesPage);
                EditorGUILayout.Space(10f);
                using (new EditorGUILayout.HorizontalScope())
                {
                    EditorGUILayout.LabelField("最近访问", EditorStyles.boldLabel);
                    using (new EditorGUI.DisabledScope(!_store.CanWrite || recent.Length == 0))
                        if (GUILayout.Button("清空最近访问", GUILayout.Width(110f))) Execute("清空最近访问", _store.ClearRecent);
                }
                DrawRows(null, recent, false, ref _recentPage);
            }
            finally { EditorGUILayout.EndScrollView(); }
        }

        private void DrawQuery()
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                _query = EditorGUILayout.TextField(new GUIContent("GUID / 资源路径", "支持 Assets/Packages 路径、GUID 或 GUID:localFileId"), _query);
                using (new EditorGUI.DisabledScope(string.IsNullOrWhiteSpace(_query)))
                    if (GUILayout.Button("定位", GUILayout.Width(52f))) Execute("查询资源", () =>
                    {
                        if (!AssetWorkbenchIdentity.TryResolveInput(_query, out var target, out var error))
                        { ReportError("查询资源", error); return; }
                        ShowTarget(target);
                        Selection.activeObject = target;
                        EditorGUIUtility.PingObject(target);
                    });
                if (GUILayout.Button("刷新", GUILayout.Width(52f))) Execute("刷新工作台", () =>
                {
                    _locations.Clear();
                    _store.Reload();
                    RefreshRows();
                    VerifyCachedIdentities();
                });
            }
        }

        private void DrawTarget()
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUI.BeginChangeCheck();
                Object selected = EditorGUILayout.ObjectField("当前资源", _target, typeof(Object), false);
                if (EditorGUI.EndChangeCheck())
                {
                    if (selected == null) { _target = null; _targetEntry = null; }
                    else ShowTarget(selected);
                }
                using (new EditorGUI.DisabledScope(_target == null))
                {
                    if (GUILayout.Button("审计…", GUILayout.Width(62f))) Execute("打开审计菜单", () => ShowAuditMenu(_target));
                    using (new EditorGUI.DisabledScope(!_store.CanWrite || _targetEntry == null || _store.IsFavorite(_targetEntry)))
                        if (GUILayout.Button("收藏", GUILayout.Width(52f))) Execute("收藏资源", () => _store.AddFavorite(_targetEntry, _newGroup));
                }
            }
            using (new EditorGUILayout.HorizontalScope())
            {
                _newGroup = EditorGUILayout.TextField("添加到分组", _newGroup);
                using (new EditorGUI.DisabledScope(!_store.CanWrite))
                    if (GUILayout.Button("收藏当前 Project 选区", GUILayout.Width(160f))) AddObjects(Selection.objects);
            }
        }

        private void DrawDropArea()
        {
            Rect area = GUILayoutUtility.GetRect(0f, 34f, GUILayout.ExpandWidth(true));
            GUI.Box(area, _store.CanWrite ? "将 Project 中的资源或目录拖到这里，加入收藏" : "偏好读取失败，当前禁止修改收藏");
            Event current = Event.current;
            if (!_store.CanWrite || !area.Contains(current.mousePosition) ||
                (current.type != EventType.DragUpdated && current.type != EventType.DragPerform)) return;
            bool supported = DragAndDrop.objectReferences.Any(item => item != null && EditorUtility.IsPersistent(item));
            DragAndDrop.visualMode = supported ? DragAndDropVisualMode.Copy : DragAndDropVisualMode.Rejected;
            if (supported && current.type == EventType.DragPerform)
            {
                DragAndDrop.AcceptDrag();
                AddObjects(DragAndDrop.objectReferences);
            }
            current.Use();
        }

        private void DrawFilter()
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUI.BeginChangeCheck();
                _filter = EditorGUILayout.TextField("筛选", _filter);
                _groupIndex = EditorGUILayout.Popup(_groupIndex, _groups, GUILayout.Width(150f));
                if (EditorGUI.EndChangeCheck()) { _favoritesPage = 0; _recentPage = 0; }
            }
        }

        private void DrawRows(string title, Row[] rows, bool favorites, ref int page)
        {
            Row[] visible = rows.Where(row => MatchesFilter(row, favorites)).ToArray();
            if (title != null) EditorGUILayout.LabelField(title + "（" + visible.Length + "）", EditorStyles.boldLabel);
            if (visible.Length == 0)
            {
                EditorGUILayout.LabelField(rows.Length == 0
                    ? favorites ? "暂无收藏。可从 Project 拖入资源或收藏当前选区。" : "尚无最近访问记录；在 Project 选择资源后会记录。"
                    : "没有符合筛选条件的资源。", EditorStyles.wordWrappedMiniLabel);
                return;
            }
            int lastPage = (visible.Length - 1) / PageSize;
            page = Mathf.Clamp(page, 0, lastPage);
            for (int i = page * PageSize; i < Math.Min(visible.Length, (page + 1) * PageSize); i++) DrawRow(visible[i], favorites);
            if (lastPage > 0)
                using (new EditorGUILayout.HorizontalScope())
                {
                    using (new EditorGUI.DisabledScope(page == 0))
                        if (GUILayout.Button("上一页", GUILayout.Width(65f))) page--;
                    GUILayout.Label((page + 1) + " / " + (lastPage + 1), GUILayout.Width(70f));
                    using (new EditorGUI.DisabledScope(page == lastPage))
                        if (GUILayout.Button("下一页", GUILayout.Width(65f))) page++;
                }
        }

        private void DrawRow(Row row, bool favorite)
        {
            AssetWorkbenchEntry entry = row.Entry;
            string path = string.IsNullOrEmpty(row.Location.Path) ? entry.path : row.Location.Path;
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    GUILayout.Label(new GUIContent((row.Location.Missing ? "[失效] " : "") + entry.name, row.Location.Icon, entry.Id), GUILayout.MinWidth(100f));
                    using (new EditorGUI.DisabledScope(row.Location.Missing))
                    {
                        if (GUILayout.Button("定位", GUILayout.Width(46f))) UseRow(row, false);
                        if (GUILayout.Button(row.Location.Folder ? "浏览" : "打开", GUILayout.Width(46f))) UseRow(row, true);
                    }
                    if (GUILayout.Button("操作…", GUILayout.Width(60f))) Execute("打开资源操作菜单", () => ShowRowMenu(row, favorite));
                }
                EditorGUILayout.SelectableLabel(path, EditorStyles.miniLabel, GUILayout.Height(17f));
                if (favorite)
                    using (new EditorGUI.DisabledScope(!_store.CanWrite))
                    {
                        EditorGUI.BeginChangeCheck();
                        string group = EditorGUILayout.DelayedTextField("分组", entry.group ?? string.Empty);
                        if (EditorGUI.EndChangeCheck()) Execute("修改收藏分组", () => _store.SetGroup(entry.Id, group));
                    }
                if (row.Location.Missing) EditorGUILayout.LabelField("资源或子资源已不可用，收藏仍保留；可通过操作菜单移除。", EditorStyles.wordWrappedMiniLabel);
            }
        }

        private void ShowRowMenu(Row row, bool favorite)
        {
            var menu = new GenericMenu();
            string path = string.IsNullOrEmpty(row.Location.Path) ? row.Entry.path : row.Location.Path;
            menu.AddItem(new GUIContent("复制资源路径"), false, () => Execute("复制资源路径", () => EditorGUIUtility.systemCopyBuffer = path));
            menu.AddItem(new GUIContent("复制 GUID"), false, () => Execute("复制 GUID", () => EditorGUIUtility.systemCopyBuffer = row.Entry.guid));
            menu.AddItem(new GUIContent("复制精确身份 GUID:localFileId"), false, () => Execute("复制资源身份", () => EditorGUIUtility.systemCopyBuffer = row.Entry.Id));
            menu.AddSeparator(string.Empty);
            if (_store.CanWrite)
            {
                if (favorite) menu.AddItem(new GUIContent("移出收藏"), false, () => Execute("移出收藏", () => _store.RemoveFavorite(row.Entry.Id)));
                else if (!_store.IsFavorite(row.Entry)) menu.AddItem(new GUIContent("加入收藏"), false,
                    () => Execute("收藏资源", () => _store.AddFavorite(row.Entry, _newGroup)));
                else menu.AddDisabledItem(new GUIContent("已收藏"));
            }
            else menu.AddDisabledItem(new GUIContent("偏好不可写，禁止修改收藏"));
            if (!row.Location.Missing)
            {
                Object target = ResolveRow(row);
                if (target != null)
                {
                    menu.AddSeparator(string.Empty);
                    AssetWorkbenchNavigation.AddAuditMenuItems(menu, target, NavigateAudit);
                }
            }
            menu.ShowAsContext();
        }

        private void ShowAuditMenu(Object target)
        {
            var menu = new GenericMenu();
            AssetWorkbenchNavigation.AddAuditMenuItems(menu, target, NavigateAudit);
            menu.ShowAsContext();
        }

        private void NavigateAudit(Object target, AuditMode mode) => Execute("导航到审计", () => _navigateAudit(target, mode));

        private void UseRow(Row row, bool open) => Execute(open ? "打开资源" : "定位资源", () =>
        {
            Object target = ResolveRow(row);
            if (target == null) return;
            ShowTarget(target);
            if (open && row.Location.Folder) EditorUtility.FocusProjectWindow();
            Selection.activeObject = target;
            EditorGUIUtility.PingObject(target);
            if (open && !row.Location.Folder && !AssetDatabase.OpenAsset(target))
                ReportError("打开资源", "Unity 未能打开所选资源。路径：" + row.Location.Path);
        });

        private Object ResolveRow(Row row)
        {
            Object target = AssetWorkbenchIdentity.Resolve(row.Entry);
            row.Location.Missing = target == null;
            if (target == null)
            {
                ReportError("解析资源", "资源或精确子资源已失效，收藏仍保留。身份：" + row.Entry.Id);
            }
            return target;
        }

        private void AddObjects(Object[] targets) => Execute("收藏 Project 选区", () =>
        {
            if (!_store.CanWrite) return;
            Object[] assets = targets.Where(item => item != null && EditorUtility.IsPersistent(item)).ToArray();
            if (assets.Length == 0) { ReportError("收藏资源", "请选择或拖入 Project 中的资源或目录。"); return; }
            foreach (Object target in assets)
            {
                if (!AssetWorkbenchIdentity.TryCreate(target, out var entry, out var error))
                { ReportError("收藏资源", error); continue; }
                // Adding an existing favorite must not silently erase its user-assigned group.
                if (!_store.IsFavorite(entry)) _store.AddFavorite(entry, _newGroup);
                if (!string.IsNullOrEmpty(_store.LastError)) break;
            }
        });

        private bool MatchesFilter(Row row, bool favorite)
        {
            if (favorite && _groupIndex == 1 && !string.IsNullOrEmpty(row.Entry.group)) return false;
            if (favorite && _groupIndex > 1 && !string.Equals(row.Entry.group, _namedGroups[_groupIndex - 2], StringComparison.Ordinal)) return false;
            string query = _filter.Trim();
            return query.Length == 0 || Contains(row.Entry.name, query) || Contains(row.Location.Path, query) ||
                Contains(row.Entry.path, query) || Contains(row.Entry.guid, query) || Contains(row.Entry.group, query);
        }

        private static bool Contains(string value, string query) => value != null && value.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;

        private void RefreshRows()
        {
            int oldGroupIndex = _groupIndex;
            string selectedGroup = _groupIndex > 1 && _groupIndex - 2 < _namedGroups.Length ? _namedGroups[_groupIndex - 2] : null;
            _favorites = BuildRows(_store.Favorites);
            _recent = BuildRows(_store.Recent);
            _namedGroups = _favorites.Select(row => row.Entry.group).Where(group => !string.IsNullOrEmpty(group))
                .Distinct(StringComparer.Ordinal).OrderBy(group => group, StringComparer.Ordinal).ToArray();
            _groups = new[] { "全部分组", "未分组" }.Concat(_namedGroups.Select(group => "分组：" + group)).ToArray();
            int namedIndex = Array.IndexOf(_namedGroups, selectedGroup);
            _groupIndex = oldGroupIndex < 2 ? oldGroupIndex : namedIndex < 0 ? 0 : namedIndex + 2;
            var retained = new HashSet<string>(_favorites.Concat(_recent).Select(row => row.Entry.Id), StringComparer.Ordinal);
            foreach (string key in _locations.Keys.Where(key => !retained.Contains(key)).ToArray()) _locations.Remove(key);
            _repaint();
        }

        private Row[] BuildRows(IReadOnlyList<AssetWorkbenchEntry> entries)
        {
            var rows = new Row[entries.Count];
            for (int index = 0; index < entries.Count; index++)
            {
                AssetWorkbenchEntry entry = entries[index];
                if (!_locations.TryGetValue(entry.Id, out Location location))
                {
                    string path = AssetDatabase.GUIDToAssetPath(entry.guid);
                    location = new Location { Path = path, Missing = string.IsNullOrEmpty(path),
                        Icon = string.IsNullOrEmpty(path) ? null : AssetDatabase.GetCachedIcon(path),
                        Folder = !string.IsNullOrEmpty(path) && AssetDatabase.IsValidFolder(path) };
                    _locations.Add(entry.Id, location);
                }
                rows[index] = new Row { Entry = entry, Location = location };
            }
            return rows;
        }

        private void VerifyCachedIdentities()
        {
            // Explicit refresh validates only the bounded bookmark/history set, never project-wide assets.
            // This detects a deleted subasset even when its containing asset still has the same GUID.
            foreach (Row row in _favorites.Concat(_recent).GroupBy(item => item.Entry.Id).Select(group => group.First()))
                row.Location.Missing = AssetWorkbenchIdentity.Resolve(row.Entry) == null;
            _repaint();
        }

        private void OnStoreChanged()
        {
            if (!_disposed) Execute("刷新收藏列表", RefreshRows);
        }

        private void OnProjectChanged()
        {
            if (_disposed) return;
            Execute("刷新资源身份", () => { _locations.Clear(); RefreshRows(); });
        }

        private void OnSelectionChanged()
        {
            if (_disposed || !_enabled() || !_store.CanWrite ||
                !string.IsNullOrEmpty(_store.LastError)) return;
            Execute("记录最近访问", () =>
            {
                Object selected = _selectedObject();
                if (selected == null || !EditorUtility.IsPersistent(selected)) return;
                if (AssetWorkbenchIdentity.TryCreate(selected, out var entry, out _)) _store.RecordRecent(entry);
            });
        }

        private void Execute(string operation, Action action)
        {
            if (_disposed || !_enabled()) return;
            try { action(); }
            catch (ExitGUIException) { throw; }
            catch (Exception error)
            {
                _error = operation + "失败，详见 Console。";
                PackageDiagnostics.LogException("AssetProbe", new InvalidOperationException("[AssetProbe] 资源工作台：" + operation + "失败。", error));
                _repaint();
            }
        }

        private void ReportError(string operation, string message)
        {
            _error = operation + "：" + message;
            PackageDiagnostics.Log("AssetProbe", LogType.Error, "[AssetProbe] 资源工作台：" + _error);
            _repaint();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _store.Changed -= OnStoreChanged;
            EditorApplication.projectChanged -= OnProjectChanged;
            Selection.selectionChanged -= OnSelectionChanged;
            _locations.Clear();
            _favorites = Array.Empty<Row>();
            _recent = Array.Empty<Row>();
            _target = null;
            _targetEntry = null;
        }
    }
}
