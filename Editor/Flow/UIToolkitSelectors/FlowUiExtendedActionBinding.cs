using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Native calls for one accepted action. Only the owner's current committed phase advances one call.</summary>
    public sealed class FlowUiExtendedActionBinding
    {
        private sealed class Call
        {
            internal readonly string Kind;
            internal readonly Action<Action> Dispatch;
            internal readonly double HoldSeconds;
            internal Call(string kind, Action<Action> dispatch, double holdSeconds)
            { Kind = kind; Dispatch = dispatch; HoldSeconds = holdSeconds; }
        }
        private readonly FlowUiRootBinding _root;
        private readonly FlowUiNativeEventDispatch _nativeEvents;
        private readonly VisualElement _target, _parent;
        private readonly IPanel _panel;
        private readonly List<Call> _calls = new();
        private readonly HashSet<string> _tickets = new(StringComparer.Ordinal);
        private Func<Action, bool> _observe;
        private FlowUiFocusRecovery _focus;
        public int FocusRecoveryAttempts => _focus?.RecoveryAttempts ?? 0;
        public int ReplayedInputEvents { get; private set; }
        private int _next;
        private bool _faulted, _observationAttempted;
        private double _nextAt;
        public bool Dispatched { get; private set; }
        public bool ReadbackVerified { get; private set; }
        public bool MutationUnverified => Dispatched && !ReadbackVerified;
        public string NextKind => _next < _calls.Count ? _calls[_next].Kind : "observe";
        public bool ReadyForNext => EditorApplication.timeSinceStartup >= _nextAt;
        public int CompletedCalls => _next;
        public string PointerPlanJson { get; private set; }
        [Serializable] private sealed class PointerPlan
        {
            public string contract = "upilot.flow.pointer-plan/1", coordinateSpace = "owned-panel-world", fromAddress, toAddress;
            public Vector2 from, to;
            public int moveFrames;
            public bool fromCoordinate, toCoordinate;
        }

        public FlowUiExtendedActionBinding(FlowUiRootBinding root, VisualElement target, FlowUiExtendedActionRequest request, FlowUiNativeEventDispatch nativeEvents = null)
        {
            _nativeEvents = nativeEvents;
            if (request.Get("driver", "uitoolkit-synthetic") != "uitoolkit-synthetic" && nativeEvents == null)
                throw new InvalidOperationException("FLOW_UI_REQUESTED_NATIVE_DISPATCH_REQUIRED");
            _root = root ?? throw new ArgumentNullException(nameof(root)); _root.RequireTarget(target);
            _target = target; _parent = target.parent; _panel = target.panel;
            if (_panel.contextType != ContextType.Editor || !ElementVisibilityEvaluator.IsVisible(target) || !target.enabledInHierarchy)
                throw new InvalidOperationException("FLOW_UI_EXTENDED_TARGET_NOT_READY");
            switch (request.Action)
            {
                case "select_list_item": ListSelection(request); break;
                case "drag_reorder": Reorder(request); break;
                case "select_tree_item": TreeSelection(request); break;
                case "select_tab": case "close_tab": Tab(request); break;
                case "navigate_breadcrumb": Breadcrumb(request); break;
                case "sort_column": Sort(request); break;
                case "click_popup_item": PopupChoice(request); break;
                case "scroll": Scroll(request); break;
                case "hover": Hover(request); break;
                case "press_key_combination": Chord(request); break;
                case "type_text": Text(request); break;
                case "click": case "double_click": NativeClick(request); break;
                case "press_key": NativeKey(request); break;
                case "execute_command": case "validate_command": NativeCommand(request); break;
                case "drag": case "drag_scroller": Drag(request); break;
                default: throw new ArgumentException("FLOW_UI_EXTENDED_ACTION_UNKNOWN");
            }
            if (_observe == null) throw new InvalidOperationException("FLOW_UI_EXTENDED_OBSERVATION_REQUIRED");
        }
        private void Add(string kind, Action<Action> call, double holdSeconds = 0) => _calls.Add(new Call(kind, call, holdSeconds));
        private void RequireTarget()
        {
            _root.RequireCurrent(_root.Root);
            _root.RequireTarget(_target);
            if (!ReferenceEquals(_target.parent, _parent) || !ReferenceEquals(_target.panel, _panel)
                || !_target.enabledInHierarchy || !ElementVisibilityEvaluator.IsVisible(_target))
                throw new InvalidOperationException("FLOW_UI_EXTENDED_ORIGINAL_TARGET_CHANGED");
        }
        private void Check(Action guard)
        {
            guard(); RequireTarget(); FlowUiDispatcherGuard.RequireOpen(_target);
        }
        public void DispatchOnce(string kind, string ticket, Action guard)
        {
            if (guard == null || string.IsNullOrEmpty(ticket)) throw new ArgumentException("FLOW_UI_EXTENDED_ORIGINAL_GUARD_TICKET_REQUIRED");
            if (_faulted || _next >= _calls.Count || !ReadyForNext || NextKind != kind || !_tickets.Add(ticket))
            { _faulted = true; throw new InvalidOperationException("FLOW_UI_EXTENDED_REPLAY_OR_SEQUENCE_CHANGED"); }
            var call = _calls[_next]; _faulted = true; // Consume before any user callback; failure cannot select another path.
            Check(guard); Dispatched = true;
            call.Dispatch(() => Check(guard));
            Check(guard); _next++; _nextAt = EditorApplication.timeSinceStartup + call.HoldSeconds;
            _faulted = false;
        }
        public bool Observe(Action guard)
        {
            if (_faulted || _next != _calls.Count || !ReadyForNext) return false;
            if (_observationAttempted) { _faulted = true; throw new InvalidOperationException("FLOW_UI_EXTENDED_OBSERVATION_REPLAY_FORBIDDEN"); }
            _observationAttempted = true; _faulted = true;
            Check(guard);
            bool result = _observe(guard); guard();
            if (result) { ReadbackVerified = true; _faulted = false; }
            return result;
        }
        private BaseListView List()
        {
            if (_target.GetType() != typeof(ListView) && _target.GetType() != typeof(MultiColumnListView))
                throw new NotSupportedException("FLOW_UI_BUILTIN_LIST_REQUIRED");
            var list = (BaseListView)_target;
            if (list.viewController == null || list.viewController.GetType().Assembly != typeof(BaseListView).Assembly)
                throw new NotSupportedException("FLOW_UI_NATIVE_LIST_CONTROLLER_REQUIRED");
            return list;
        }
        private static bool SameItem(object expected, object actual)
        {
            if (ReferenceEquals(expected, actual)) return true;
            if (expected == null || actual == null || expected.GetType() != actual.GetType()) return false;
            var type = expected.GetType();
            // No model Equals/ToString callbacks. Built-in scalar value semantics only.
            return (type.IsPrimitive || type == typeof(decimal) || type == typeof(string)) && expected.Equals(actual);
        }
        private static object[] Items(IList list)
        {
            if (list == null) throw new InvalidOperationException("FLOW_UI_COLLECTION_SOURCE_REQUIRED_OR_TOO_LARGE");
            var type = list.GetType();
            if (!type.IsArray && (!type.IsGenericType || type.GetGenericTypeDefinition() != typeof(List<>)))
                throw new NotSupportedException("FLOW_UI_AUDITED_ARRAY_OR_LIST_SOURCE_REQUIRED");
            if (list.Count > 100000) throw new InvalidOperationException("FLOW_UI_COLLECTION_SOURCE_REQUIRED_OR_TOO_LARGE");
            return list.Cast<object>().ToArray();
        }
        private static bool SameItems(IList list, object[] snapshot) => list != null && list.Count == snapshot.Length
            && snapshot.Select((item, i) => SameItem(item, list[i])).All(value => value);
        private void ListSelection(FlowUiExtendedActionRequest r)
        {
            var list = List(); var controller = list.viewController; var source = list.itemsSource; var snapshot = Items(source); var indices = r.Indices();
            var selectionType = list.selectionType;
            if (indices.Any(i => i >= snapshot.Length) || list.selectionType == SelectionType.None
                || indices.Length > 1 && list.selectionType != SelectionType.Multiple) throw new ArgumentException("FLOW_UI_LIST_SELECTION_OUT_OF_RANGE_OR_MODE");
            void RequireSource() { if (!ReferenceEquals(list.viewController, controller) || list.selectionType != selectionType
                || !ReferenceEquals(list.itemsSource, source) || !SameItems(source, snapshot)) throw new InvalidOperationException("FLOW_UI_LIST_SOURCE_CHANGED"); }
            Add("list-selection", guard => { guard(); RequireSource(); list.SetSelection(indices); });
            _observe = guard => { guard(); RequireSource(); return list.selectedIndices.OrderBy(i => i).SequenceEqual(indices.OrderBy(i => i)); };
        }
        private void Reorder(FlowUiExtendedActionRequest r)
        {
            var list = List(); var controller = list.viewController; var source = list.itemsSource; var original = Items(source);
            if (source.IsFixedSize || source.IsReadOnly) throw new ArgumentException("FLOW_UI_REORDER_MUTABLE_LIST_REQUIRED");
            int from = r.Integer("from_index"), to = r.Integer("to_index");
            if (from >= original.Length || to >= original.Length) throw new ArgumentException("FLOW_UI_REORDER_INDEX_OUT_OF_RANGE");
            var remaining = original.Where((_, index) => index != from).ToArray();
            var expected = remaining.Take(to).Concat(new[] { original[from] }).Concat(remaining.Skip(to)).ToArray();
            void RequireSource(object[] snapshot) { if (!ReferenceEquals(list.viewController, controller)
                || !ReferenceEquals(list.itemsSource, source) || !SameItems(source, snapshot)) throw new InvalidOperationException("FLOW_UI_REORDER_SOURCE_CHANGED"); }
            if (from != to)
            {
                Add("collection-remove", guard => { guard(); RequireSource(original); source.RemoveAt(from); });
                Add("collection-insert", guard => { guard(); RequireSource(remaining); source.Insert(to, original[from]); });
                Add("collection-refresh", guard => { guard(); RequireSource(expected); list.RefreshItems(); });
            }
            _observe = guard => { guard(); RequireSource(expected); return true; };
        }
        private void TreeSelection(FlowUiExtendedActionRequest r)
        {
            if (_target.GetType() != typeof(TreeView) && _target.GetType() != typeof(MultiColumnTreeView))
                throw new NotSupportedException("FLOW_UI_BUILTIN_TREE_REQUIRED");
            var tree = (BaseTreeView)_target; var controller = tree.viewController;
            if (controller == null || controller.GetType().Assembly != typeof(BaseTreeView).Assembly)
                throw new NotSupportedException("FLOW_UI_NATIVE_TREE_CONTROLLER_REQUIRED");
            int count = tree.GetTreeCount();
            if (count < 0 || count > 100000) throw new InvalidOperationException("FLOW_UI_TREE_COUNT_INVALID");
            var roots = tree.GetRootIds().Take(count + 1).ToArray();
            var ids = tree.viewController.GetAllItemIds(roots).Take(count + 1).ToArray();
            if (ids.Length != count || ids.Distinct().Count() != count) throw new InvalidOperationException("FLOW_UI_TREE_IDS_INVALID");
            var parents = ids.Select(tree.viewController.GetParentId).ToArray();
            int id;
            if (r.Has("id")) { id = r.Integer("id", int.MinValue); if (!ids.Contains(id)) throw new ArgumentException("FLOW_UI_TREE_ID_NOT_FOUND"); }
            else if (r.Has("index")) { int index = r.Integer("index"); if (index >= tree.itemsSource.Count) throw new ArgumentException("FLOW_UI_TREE_INDEX_OUT_OF_RANGE"); id = tree.GetIdForIndex(index); }
            else
            {
                var matches = ids.Where(itemId => string.Equals(tree.GetItemDataForId<string>(itemId), r.Get("label"), StringComparison.Ordinal)).ToArray();
                if (matches.Length != 1) throw new ArgumentException("FLOW_UI_TREE_STRING_MODEL_LABEL_MISSING_OR_AMBIGUOUS");
                id = matches[0];
            }
            // SetSelectionById may expand ancestors and replace visible itemsSource. Stable model IDs,
            // their parent topology and the original native controller remain the identity contract.
            void RequireTree() { if (!ReferenceEquals(tree.viewController, controller) || tree.GetTreeCount() != count
                || !tree.GetRootIds().Take(count + 1).SequenceEqual(roots)
                || !tree.viewController.GetAllItemIds(roots).Take(count + 1).SequenceEqual(ids)
                || !ids.Select(tree.viewController.GetParentId).SequenceEqual(parents)
                || r.Has("label") && !string.Equals(tree.GetItemDataForId<string>(id), r.Get("label"), StringComparison.Ordinal))
                    throw new InvalidOperationException("FLOW_UI_TREE_MODEL_CHANGED"); }
            if (tree.selectionType == SelectionType.None) throw new ArgumentException("FLOW_UI_TREE_SELECTION_DISABLED");
            Add("tree-selection", guard => { guard(); RequireTree(); tree.SetSelectionById(id); });
            _observe = guard => { guard(); RequireTree(); return tree.selectedIds.SequenceEqual(new[] { id }); };
        }
        private void Tab(FlowUiExtendedActionRequest r)
        {
#if UNITY_6000_0_OR_NEWER
            if (_target.GetType() != typeof(TabView)) throw new ArgumentException("FLOW_UI_TAB_VIEW_REQUIRED");
            var view = (TabView)_target; var tabs = view.Query<UnityEngine.UIElements.Tab>().ToList().Where(tab => ReferenceEquals(tab.GetFirstAncestorOfType<TabView>(), view)).ToArray();
            var selected = r.Has("index") ? tabs.ElementAtOrDefault(r.Integer("index"))
                : tabs.SingleOrDefault(tab => string.Equals(tab.label, r.Get("label"), StringComparison.Ordinal));
            if (selected == null) throw new ArgumentException("FLOW_UI_TAB_ADDRESS_NOT_FOUND");
            if (r.Action == "select_tab")
            {
                Add("tab-select", guard => { guard(); _root.RequireTarget(selected); view.activeTab = selected; });
                _observe = guard => { guard(); _root.RequireTarget(selected); return ReferenceEquals(view.activeTab, selected); };
            }
            else
            {
                if (!selected.closeable) throw new InvalidOperationException("FLOW_UI_TAB_NOT_CLOSEABLE");
                // TabView owns headers separately from tab content. Resolve only the
                // selected tab's public header, never another tab's close control.
                var header = selected.tabHeader;
                if (header == null || !view.Contains(header)) throw new InvalidOperationException("FLOW_UI_EXACT_TAB_HEADER_REQUIRED");
                _root.RequireTarget(header);
                var closeButtons = header.Query<VisualElement>(className: UnityEngine.UIElements.Tab.closeButtonUssClassName).ToList();
                if (closeButtons.Count != 1) throw new InvalidOperationException("FLOW_UI_EXACT_TAB_CLOSE_BUTTON_REQUIRED");
                var close = closeButtons[0]; int receipts = 0;
                // Unity's close control handles PointerDown and preserves its closing veto.
                // No private callback or raw hierarchy removal is invoked by Flow.
                Add("tab-close-input", guard => {
                    guard();
                    if (!ReferenceEquals(selected.tabHeader, header) || !view.Contains(header) || !header.Contains(close))
                        throw new InvalidOperationException("FLOW_UI_EXACT_TAB_HEADER_CHANGED");
                    SendPointer("down", close, close.worldBound.center, 0, 1, EventModifiers.None, guard, () => receipts++);
                });
                _observe = guard => { guard(); return receipts == 1 && selected.parent == null && !view.Query<UnityEngine.UIElements.Tab>().ToList().Contains(selected); };
            }
#else
            throw new NotSupportedException("FLOW_UI_TAB_REQUIRES_UNITY_6_TAB_API");
#endif
        }
        private void Breadcrumb(FlowUiExtendedActionRequest r)
        {
            var buttons = _target.Query<Button>().ToList().ToArray();
            if (buttons.Any(button => button.GetType() != typeof(Button))) throw new NotSupportedException("FLOW_UI_BREADCRUMB_BUILTIN_BUTTON_REQUIRED");
            var button = r.Has("index") ? buttons.ElementAtOrDefault(r.Integer("index"))
                : buttons.SingleOrDefault(b => string.Equals(b.text, r.Get("label"), StringComparison.Ordinal));
            if (button == null) throw new ArgumentException("FLOW_UI_BREADCRUMB_ADDRESS_NOT_FOUND");
            if (_nativeEvents != null) { PlanNativeClick(button, 0, EventModifiers.None, 1); return; }
            var click = new FlowUiPointerBinding(button, 0, EventModifiers.None, 1);
            Add("breadcrumb-focus", guard => click.FocusOnce(guard));
            Add("breadcrumb-down", guard => click.DispatchOnce("down", guard));
            Add("breadcrumb-up", guard => click.DispatchOnce("up", guard));
            _observe = guard => { guard(); return click.ObserveComplete(); };
        }
        private void Sort(FlowUiExtendedActionRequest r)
        {
            Columns columns; SortColumnDescriptions descriptions;
            Action<bool> enabled; Func<bool> modeMatches;
            if (_target.GetType() == typeof(MultiColumnListView)) {
                var list = (MultiColumnListView)_target; columns = list.columns; descriptions = list.sortColumnDescriptions;
#if UNITY_6000_0_OR_NEWER
                enabled = value => list.sortingMode = !value ? ColumnSortingMode.None : r.Get("mode", "default") == "custom" ? ColumnSortingMode.Custom : ColumnSortingMode.Default;
                modeMatches = () => list.sortingMode == (r.Get("mode", "default") == "none" ? ColumnSortingMode.None : r.Get("mode", "default") == "custom" ? ColumnSortingMode.Custom : ColumnSortingMode.Default);
#else
                if (r.Get("mode", "default") == "custom") throw new NotSupportedException("FLOW_UI_CUSTOM_SORT_REQUIRES_UNITY_6");
                enabled = value => list.sortingEnabled = value;
                modeMatches = () => list.sortingEnabled == (r.Get("mode", "default") != "none");
#endif
            }
            else if (_target.GetType() == typeof(MultiColumnTreeView)) {
                var tree = (MultiColumnTreeView)_target; columns = tree.columns; descriptions = tree.sortColumnDescriptions;
#if UNITY_6000_0_OR_NEWER
                enabled = value => tree.sortingMode = !value ? ColumnSortingMode.None : r.Get("mode", "default") == "custom" ? ColumnSortingMode.Custom : ColumnSortingMode.Default;
                modeMatches = () => tree.sortingMode == (r.Get("mode", "default") == "none" ? ColumnSortingMode.None : r.Get("mode", "default") == "custom" ? ColumnSortingMode.Custom : ColumnSortingMode.Default);
#else
                if (r.Get("mode", "default") == "custom") throw new NotSupportedException("FLOW_UI_CUSTOM_SORT_REQUIRES_UNITY_6");
                enabled = value => tree.sortingEnabled = value;
                modeMatches = () => tree.sortingEnabled == (r.Get("mode", "default") != "none");
#endif
            } else throw new ArgumentException("FLOW_UI_MULTICOLUMN_CONTROL_REQUIRED");
            var ordered = columns.ToArray();
            var column = r.Has("column_index") || r.Has("index") ? ordered.ElementAtOrDefault(r.Integer(r.Has("column_index") ? "column_index" : "index"))
                : ordered.SingleOrDefault(c => string.Equals(c.name, r.Get("column"), StringComparison.Ordinal) || string.Equals(c.title, r.Get("column"), StringComparison.Ordinal));
            if (column == null || !column.sortable) throw new ArgumentException("FLOW_UI_SORT_COLUMN_MISSING_OR_NOT_SORTABLE");
            var direction = r.Get("direction", "ascending").StartsWith("desc", StringComparison.Ordinal) ? SortDirection.Descending : SortDirection.Ascending;
            string columnName = column.name; bool sortable = column.sortable;
            void RequireColumns() { if (!columns.SequenceEqual(ordered) || column.name != columnName || column.sortable != sortable)
                throw new InvalidOperationException("FLOW_UI_SORT_COLUMNS_CHANGED"); }
            Add("sort-mode", guard => { guard(); RequireColumns(); enabled(r.Get("mode", "default") != "none"); });
            Add("sort-clear", guard => { guard(); RequireColumns(); if (!modeMatches()) throw new InvalidOperationException("FLOW_UI_SORT_MODE_CHANGED"); descriptions.Clear(); });
            var description = new SortColumnDescription(columnName, direction);
            Add("sort-description", guard => { guard(); RequireColumns();
                if (!modeMatches() || descriptions.Count != 0) throw new InvalidOperationException("FLOW_UI_SORT_CLEAR_BASELINE_CHANGED"); descriptions.Add(description); });
            _observe = guard => { guard(); RequireColumns(); return modeMatches() && descriptions.Count == 1 && ReferenceEquals(descriptions[0], description)
                && descriptions[0].columnName == columnName && descriptions[0].direction == direction; };
        }
        private void PopupChoice(FlowUiExtendedActionRequest r)
        {
            if (_target.GetType() == typeof(DropdownField))
            {
                var choice = FlowUiChoiceBinding.Freeze(_root, _target, FlowUiChoiceRequest.Parse(r.Get("value"), r.Get("index")));
                Add("choice-replace", guard => choice.ApplyOnce(guard));
                _observe = guard => choice.Readback(guard);
            }
            else if (_target.GetType() == typeof(MaskField))
            {
                var choice = FlowUiMaskToggleBinding.Freeze(_root, _target, FlowUiMaskToggleRequest.Parse(r.Get("value"), r.Get("index")));
                bool alreadySelected = choice.BeforeValue == -1 || (choice.BeforeValue & (1 << choice.Index)) != 0;
                if (alreadySelected)
                    _observe = guard => { choice.VerifyUnchangedBaseline(guard); return true; };
                else
                {
                    // For an originally clear bit XOR equals OR. Reuse the audited cached full-mask,
                    // mapping, canonical Everything and callback/reentry checks; never toggle a set bit off.
                    Add("mask-ensure-selected", guard => choice.ApplyOnce(guard));
                    _observe = guard => choice.Readback(guard);
                }
            }
            else throw new ArgumentException("FLOW_UI_POPUP_TYPED_CHOICE_REQUIRED");
        }
        private void Scroll(FlowUiExtendedActionRequest r)
        {
            var delta = r.ScrollDelta(); float x = delta.x, y = delta.y;
            if (r.Get("mode", "wheel") == "offset")
            {
                if (_target.GetType() != typeof(ScrollView)) throw new ArgumentException("FLOW_UI_OFFSET_SCROLL_VIEW_REQUIRED");
                var scroll = (ScrollView)_target; var before = scroll.scrollOffset;
                var expected = new Vector2(Mathf.Clamp(before.x + x, scroll.horizontalScroller.lowValue, scroll.horizontalScroller.highValue),
                    Mathf.Clamp(before.y + y, scroll.verticalScroller.lowValue, scroll.verticalScroller.highValue));
                Add("scroll-offset", guard => { guard(); if (scroll.scrollOffset != before) throw new InvalidOperationException("FLOW_UI_SCROLL_BASELINE_CHANGED"); scroll.scrollOffset = expected; });
                _observe = guard => { guard(); return (scroll.scrollOffset - expected).sqrMagnitude <= 0.0001f; };
            }
            else
            {
                if (x == 0 && y == 0) throw new ArgumentException("FLOW_UI_NONZERO_WHEEL_DELTA_REQUIRED");
                int receipts = 0;
                Add("wheel", guard => { guard();
                    if (_nativeEvents != null) { _nativeEvents.SendWheel(_target, new Vector2(x, y), guard, () => receipts++); return; }
                    var native = new Event { type = EventType.ScrollWheel, mousePosition = _target.worldBound.center, delta = new Vector2(x, y) };
                    using var evt = WheelEvent.GetPooled(native); evt.target = _target;
                    void Observed(WheelEvent observed) { if (ReferenceEquals(observed, evt)) receipts++; }
                    _target.RegisterCallback<WheelEvent>(Observed, TrickleDown.TrickleDown);
                    try { guard(); _panel.visualTree.SendEvent(evt); }
                    finally { _target.UnregisterCallback<WheelEvent>(Observed, TrickleDown.TrickleDown); } });
                _observe = guard => { guard(); return receipts == 1; };
            }
        }
        private void Hover(FlowUiExtendedActionRequest r)
        {
            int receipts = 0;
            Add("pointer-move", guard => SendPointer("move", _target, _target.worldBound.center, -1, 0, r.Modifiers(), guard, () => receipts++), r.DurationMs() / 1000);
            _observe = guard => { guard(); return receipts == 1; };
        }
        private void NativeClick(FlowUiExtendedActionRequest request)
        {
            FlowUiPopupGuard.RequireOrdinaryPointerTarget(_target);
            if (_nativeEvents == null) throw new InvalidOperationException("FLOW_UI_NATIVE_POINTER_DISPATCH_REQUIRED");
            PlanNativeClick(_target, request.Button(), request.Modifiers(), request.Action == "double_click" ? 2 : 1);
        }
        private void PlanNativeClick(VisualElement target, int button, EventModifiers modifiers, int count)
        {
            FlowUiSelector.RequireAuditedFocusTarget(target);
            int edgeReceipts = 0, clickReceipts = 0, lastClickCount = 0; var point = target.worldBound.center;
            var originalParent = target.parent; var originalPanel = target.panel;
            void RequireClickTarget()
            {
                _root.RequireTarget(target);
                if (!ReferenceEquals(target.parent, originalParent) || !ReferenceEquals(target.panel, originalPanel)
                    || !target.enabledInHierarchy || !ElementVisibilityEvaluator.IsVisible(target))
                    throw new InvalidOperationException("FLOW_UI_NATIVE_CLICK_ORIGINAL_TARGET_CHANGED");
            }
            for (int click = 1; click <= count; click++)
            {
                int clickCount = click;
                Add("pointer-down-" + click, guard => { guard(); RequireClickTarget(); SendPointer("down", target, point, button, 1 << button,
                    modifiers, guard, () => edgeReceipts++, clickCount); });
                Add("pointer-up-" + click, guard => {
                    void Observe(ClickEvent value) { clickReceipts++; lastClickCount = value.clickCount; }
                    guard(); RequireClickTarget(); target.RegisterCallback<ClickEvent>(Observe, TrickleDown.TrickleDown);
                    try { SendPointer("up", target, point, button, 0, modifiers, guard, () => edgeReceipts++); }
                    finally { target.UnregisterCallback<ClickEvent>(Observe, TrickleDown.TrickleDown); }
                });
            }
            _observe = guard => { guard(); RequireClickTarget(); return edgeReceipts == count * 2
                && (button != 0 || clickReceipts == count && lastClickCount == count); };
        }
        private void NativeCommand(FlowUiExtendedActionRequest request)
        {
            if (_nativeEvents == null) throw new InvalidOperationException("FLOW_UI_NATIVE_COMMAND_DISPATCH_REQUIRED");
            FlowUiSelector.RequireAuditedFocusTarget(_target); Focus(_target); int received = 0;
            Add("command", guard => {
                guard(); _focus.Ensure(_target, guard);
                _nativeEvents.SendCommand(_target, request.Get("command"), request.Action == "validate_command", guard, () => received++);
            });
            _observe = guard => { guard(); return received == 1; };
        }
        private void NativeKey(FlowUiExtendedActionRequest request)
        {
            if (_nativeEvents == null) throw new InvalidOperationException("FLOW_UI_NATIVE_KEY_DISPATCH_REQUIRED");
            FlowUiSelector.RequireAuditedFocusTarget(_target); Focus(_target); int received = 0; KeyCode key = request.Key();
            var events = _nativeEvents.KeyEvents(key);
            if (events.Count < 2 || events.Count > 3) throw new InvalidOperationException("FLOW_UI_NATIVE_KEY_DESCRIPTOR_INVALID");
            VisualElement expectedFocus = null;
            for (int index = 0; index < events.Count; index++)
            {
                int ordinal = index; var fact = events[index];
                AddKey("key-edge-" + index, _target, fact.Key, fact.Character, fact.Modifiers, fact.Down, guard => {
                    guard();
                    _focus.Ensure(ordinal == 0 ? _target : expectedFocus ?? _target, guard);
                    var focused = _root.Root.panel.focusController?.focusedElement as VisualElement;
                    if (ordinal == 0 ? !_root.HasFocus(_target) : !ReferenceEquals(expectedFocus, focused))
                        throw new InvalidOperationException("FLOW_UI_KEY_FOCUS_CHANGED");
                    SendKey(_target, fact.Key, fact.Character, fact.Modifiers, fact.Down, guard, () => received++);
                    expectedFocus = _root.Root.panel.focusController?.focusedElement as VisualElement;
                    if (expectedFocus != null) _root.RequireTarget(expectedFocus);
                });
            }
            _observe = guard => { guard(); return received == events.Count
                && ReferenceEquals(expectedFocus, _root.Root.panel.focusController?.focusedElement); };
        }
        private void AddKey(string kind, VisualElement target, KeyCode key, char character,
            EventModifiers modifiers, bool down, Action<Action> bridge)
        {
            var preparation = _nativeEvents?.PrepareKey(target, key, character, modifiers, down);
            if (preparation != null)
            {
                if (preparation.Count > 2) throw new InvalidOperationException("FLOW_UI_KEY_PREPARATION_LIMIT");
                foreach (var phase in preparation)
                {
                    if (string.IsNullOrEmpty(phase.Kind) || phase.Dispatch == null) throw new InvalidOperationException("FLOW_UI_KEY_PREPARATION_INVALID");
                    Add(kind + "/" + phase.Kind, phase.Dispatch);
                }
            }
            Add(kind, bridge);
        }
        private void Focus(VisualElement target)
        {
            _focus ??= new FlowUiFocusRecovery(_root);
            Add("focus", guard => _focus.Ensure(target, guard));
        }
        private void Chord(FlowUiExtendedActionRequest r)
        {
            FlowUiSelector.RequireAuditedFocusTarget(_target); var chord = r.Keys(); Focus(_target); int down = 0, up = 0;
            var modifierKeys = new List<KeyCode>();
            if ((chord.Modifiers & EventModifiers.Control) != 0) modifierKeys.Add(KeyCode.LeftControl);
            if ((chord.Modifiers & EventModifiers.Shift) != 0) modifierKeys.Add(KeyCode.LeftShift);
            if ((chord.Modifiers & EventModifiers.Alt) != 0) modifierKeys.Add(KeyCode.LeftAlt);
            if ((chord.Modifiers & EventModifiers.Command) != 0) modifierKeys.Add(KeyCode.LeftCommand);
            void Key(KeyCode key, EventModifiers modifiers, bool pressed, Action guard)
            {
                guard(); _focus.Ensure(_target, guard);
                SendKey(_target, key, '\0', modifiers, pressed, guard, () => { if (pressed) down++; else up++; });
            }
            foreach (var key in modifierKeys) AddKey("modifier-down-" + key, _target, key, '\0', EventModifiers.None, true, guard => Key(key, EventModifiers.None, true, guard));
            AddKey("key-down", _target, chord.Key, '\0', chord.Modifiers, true, guard => Key(chord.Key, chord.Modifiers, true, guard));
            AddKey("key-up", _target, chord.Key, '\0', chord.Modifiers, false, guard => Key(chord.Key, chord.Modifiers, false, guard));
            foreach (var key in modifierKeys.AsEnumerable().Reverse()) AddKey("modifier-up-" + key, _target, key, '\0', EventModifiers.None, false, guard => Key(key, EventModifiers.None, false, guard));
            _observe = guard => { guard(); return down == modifierKeys.Count + 1 && up == modifierKeys.Count + 1; };
        }
        private void Text(FlowUiExtendedActionRequest r)
        {
            if (_target.GetType() != typeof(TextField)) throw new ArgumentException("FLOW_UI_TEXT_BUILTIN_TEXT_FIELD_REQUIRED");
            var field = (TextField)_target; string input = r.Get("value");
            if (field.isReadOnly || input.Length > 4096 || !field.multiline && (input.Contains('\n') || input.Contains('\r')))
                throw new ArgumentException("FLOW_UI_TEXT_NOT_WRITABLE_OR_INPUT_LIMIT");
            var inputs = field.Query<VisualElement>(className: TextInputBaseField<string>.inputUssClassName).ToList();
            if (inputs.Count != 1) throw new InvalidOperationException("FLOW_UI_EXACT_TEXT_INPUT_REQUIRED");
            var inputContainer = inputs[0];
#if UNITY_2022_3 || UNITY_6000_0_OR_NEWER
            // Unity 2022.3 and Unity 6 handle text editing on the inner TextElement, not its input container.
            // Target that exact editor so its native default action receives each key edge.
            var editors = inputContainer.Query<TextElement>().ToList();
            if (editors.Count != 1 || editors[0].GetType() != typeof(TextElement))
                throw new InvalidOperationException("FLOW_UI_EXACT_TEXT_EDITOR_REQUIRED");
            VisualElement target = editors[0];
#else
            VisualElement target = inputContainer;
#endif
            string before = null, beforeValue = null, expected = null;
            int sent = 0, start = -1, end = -1, originalCursor = -1, originalSelection = -1;
            bool delayed = field.isDelayed;
            void RequireText(string text, Action guard, int? cursor = null)
            {
                _root.RequireTarget(target);
                if (!_focus.HasFocus(field))
                {
                    if (field.text != text) throw new InvalidOperationException("FLOW_UI_TEXT_ORIGINAL_BUFFER_SELECTION_OR_FOCUS_CHANGED reason=buffer_changed");
                    _focus.Ensure(field, guard, () => {
                        if (field.text != text) throw new InvalidOperationException("FLOW_UI_TEXT_ORIGINAL_BUFFER_SELECTION_OR_FOCUS_CHANGED reason=buffer_changed");
                        field.SelectRange(cursor ?? originalCursor, cursor ?? originalSelection);
                    });
                }
                var currentInputs = field.Query<VisualElement>(className: TextInputBaseField<string>.inputUssClassName).ToList();
                string reason = currentInputs.Count != 1 || !ReferenceEquals(currentInputs[0], inputContainer)
                    || !FlowUiRootBinding.Contains(inputContainer, target) ? "input_replaced" :
                    !_root.HasFocus(field) ? "focus_changed" : field.isReadOnly ? "read_only" :
                    field.isDelayed != delayed ? "commit_mode_changed" : field.text != text ? "buffer_changed" :
                    cursor.HasValue && (field.cursorIndex != cursor.Value || field.selectIndex != cursor.Value) ? "selection_changed" :
                    delayed && field.value != beforeValue ? "delayed_value_changed" : null;
                if (reason != null)
                    throw new InvalidOperationException("FLOW_UI_TEXT_ORIGINAL_BUFFER_SELECTION_OR_FOCUS_CHANGED reason=" + reason +
                        $" expectedLength={text?.Length ?? 0} actualLength={field.text?.Length ?? 0}" +
                        $" expectedCursor={cursor?.ToString() ?? "unchanged"} cursor={field.cursorIndex} selection={field.selectIndex}");
            }
            Focus(field);
            Add("text-selection", guard => { guard(); _root.RequireTarget(target);
                _focus.Ensure(field, guard);
                before = field.text ?? ""; beforeValue = field.value;
                originalCursor = field.cursorIndex; originalSelection = field.selectIndex;
                start = Mathf.Min(originalCursor, originalSelection); end = Mathf.Max(originalCursor, originalSelection);
                if (start < 0 || end > before.Length) throw new InvalidOperationException("FLOW_UI_TEXT_SELECTION_INVALID");
                expected = input.Length == 0 ? before : before.Substring(0, start) + input + before.Substring(end);
                if (field.maxLength >= 0 && expected.Length > field.maxLength) throw new ArgumentException("FLOW_UI_TEXT_MAX_LENGTH_WOULD_TRUNCATE"); });
            int expectedReceipts = 0;
            for (int i = 0; i < input.Length; i++)
            {
                int ordinal = i; char character = input[i];
                string Prefix(int length) => before.Substring(0, start) + input.Substring(0, length) + before.Substring(end);
                var events = _nativeEvents?.TextEvents(character) ?? new[] {
                    new FlowUiTextKeyEvent(KeyCode.None, character, EventModifiers.None, true, true),
                    new FlowUiTextKeyEvent(KeyCode.None, character, EventModifiers.None, false, false) };
                if (events.Count == 0 || events.Count > 3 || events.Count(e => e.ChangesBuffer) != 1)
                    throw new InvalidOperationException("FLOW_UI_TEXT_EVENT_DESCRIPTOR_INVALID");
                expectedReceipts += events.Count;
                bool bufferChanged = false;
                for (int edge = 0; edge < events.Count; edge++)
                {
                    var fact = events[edge]; bool changedBefore = bufferChanged;
                    bufferChanged |= fact.ChangesBuffer; bool changedAfter = bufferChanged;
                    AddKey("text-" + i + "-edge-" + edge, target, fact.Key, fact.Character, fact.Modifiers, fact.Down, guard => {
                        guard();
                        string prior = changedBefore ? Prefix(ordinal + 1) : ordinal == 0 ? before : Prefix(ordinal);
                        int? priorCursor = changedBefore ? start + ordinal + 1 : ordinal == 0 ? (int?)null : start + ordinal;
                        RequireText(prior, guard, priorCursor);
                        if (ordinal == 0 && !changedBefore && (field.cursorIndex != originalCursor || field.selectIndex != originalSelection))
                            throw new InvalidOperationException("FLOW_UI_TEXT_INITIAL_SELECTION_CHANGED");
                        string after = changedAfter ? Prefix(ordinal + 1) : prior;
                        int delivered = 0;
                        SendKey(target, fact.Key, fact.Character, fact.Modifiers, fact.Down, guard, () => delivered++);
                        guard();
                        while (fact.ChangesBuffer && after != prior && field.text == prior && !_focus.HasFocus(field))
                        {
                            // Only this confirmed unapplied text edge may repeat. Focus recovery
                            // consumes the sequence's existing counter and original owner guard.
                            RequireText(prior, guard, priorCursor);
                            ReplayedInputEvents++; delivered = 0;
                            if (_nativeEvents == null)
                                SendKey(target, fact.Key, fact.Character, fact.Modifiers, fact.Down, guard, () => delivered++);
                            else _nativeEvents.ReplayUnappliedText(target, fact.Character, fact.Modifiers, guard, () => delivered++);
                            guard();
                        }
                        RequireText(after, guard, changedAfter ? start + ordinal + 1 : priorCursor);
                        if (delivered != 1) throw new InvalidOperationException("FLOW_UI_TEXT_EDGE_RECEIPT_UNVERIFIED");
                        sent++;
                    });
                }
            }
            _observe = guard => { guard(); RequireText(expected, guard, input.Length == 0 ? (int?)null : start + input.Length);
                return sent == expectedReceipts && (delayed || field.value == expected); };
        }
        private void Drag(FlowUiExtendedActionRequest r)
        {
            Vector2 from, to; VisualElement destination = _target, startTarget = _target;
            if (r.Action == "drag")
            {
                if (!ReferenceEquals(FlowUiSelector.Unique(r.FromAddress.Find(_root)), _target))
                    throw new InvalidOperationException("FLOW_UI_DRAG_ORIGINAL_SOURCE_CHANGED");
                destination = FlowUiSelector.Unique(r.ToAddress.Find(_root)); _root.RequireTarget(destination);
                from = r.FromAddress.Point(_root, _target); to = r.ToAddress.Point(_root, destination);
            }
            else
            {
                if (_target.GetType() != typeof(Scroller)) throw new ArgumentException("FLOW_UI_SCROLLER_REQUIRED");
                var scroller = (Scroller)_target; var slider = scroller.slider;
                var thumb = slider.Q(className: "unity-base-slider__dragger");
                var track = slider.Q(className: "unity-base-slider__drag-container");
                if (thumb == null || track == null) throw new InvalidOperationException("FLOW_UI_SCROLLER_EXACT_THUMB_TRACK_REQUIRED");
                _root.RequireTarget(thumb); _root.RequireTarget(track);
                startTarget = destination = thumb;
                float ratio = r.Has("value") ? Mathf.InverseLerp(scroller.lowValue, scroller.highValue, r.Number("value")) : r.ScrollerRatio();
                from = thumb.worldBound.center;
                bool horizontal = scroller.direction == SliderDirection.Horizontal;
                to = horizontal ? new Vector2(Mathf.Lerp(track.worldBound.xMin + thumb.worldBound.width / 2, track.worldBound.xMax - thumb.worldBound.width / 2, ratio), from.y)
                    : new Vector2(from.x, Mathf.Lerp(track.worldBound.yMin + thumb.worldBound.height / 2, track.worldBound.yMax - thumb.worldBound.height / 2, ratio));
            }
            FlowUiPopupGuard.RequireOrdinaryPointerTarget(startTarget);
            FlowUiPopupGuard.RequireOrdinaryPointerTarget(destination);
            int frames = r.PositiveFrames(), receipts = 0; var frozenDestination = destination;
            PointerPlanJson = JsonUtility.ToJson(new PointerPlan { from = from, to = to, moveFrames = frames,
                fromAddress = r.Action == "drag" ? r.FromAddress.Literal : "owned-scroller-thumb",
                toAddress = r.Action == "drag" ? r.ToAddress.Literal : "owned-scroller-track-ratio",
                fromCoordinate = r.FromAddress != null && r.FromAddress.Coordinate.HasValue, toCoordinate = r.ToAddress != null && r.ToAddress.Coordinate.HasValue });
            var destinationParent = destination.parent; var destinationPanel = destination.panel;
            void RequireEndpoints()
            {
                _root.RequireTarget(startTarget); _root.RequireTarget(frozenDestination);
                if (!ReferenceEquals(frozenDestination.parent, destinationParent) || !ReferenceEquals(frozenDestination.panel, destinationPanel)
                    || !frozenDestination.enabledInHierarchy || !ElementVisibilityEvaluator.IsVisible(frozenDestination))
                    throw new InvalidOperationException("FLOW_UI_DRAG_ORIGINAL_DESTINATION_CHANGED");
                if (r.Action == "drag") { r.FromAddress.RequireCoordinateBounds(_root); r.ToAddress.RequireCoordinateBounds(_root); }
            }
            Add("drag-down", guard => { RequireEndpoints(); SendPointer("down", startTarget, from, r.Button(), 1 << r.Button(), r.Modifiers(), guard, () => receipts++); });
            for (int i = 1; i <= frames; i++)
            {
                var point = Vector2.Lerp(from, to, (float)i / frames);
                Add("drag-move-" + i, guard => { RequireEndpoints(); SendPointer("move", startTarget, point, -1, 1 << r.Button(), r.Modifiers(), guard, () => receipts++); }, r.DurationMs() / frames / 1000);
            }
            Add("drag-up", guard => { RequireEndpoints(); SendPointer("up", frozenDestination, to, r.Button(), 0, r.Modifiers(), guard, () => receipts++); });
            _observe = guard => { guard(); RequireEndpoints(); return receipts == frames + 2; };
        }
        private void SendKey(VisualElement target, KeyCode key, char character, EventModifiers modifiers, bool down, Action guard, Action received)
        {
            _root.RequireTarget(target); guard();
            if (_nativeEvents != null) { _nativeEvents.SendKey(target, key, character, modifiers, down, guard, received); return; }
            if (down)
            {
                using var evt = KeyDownEvent.GetPooled(character, key, modifiers); evt.target = target;
                void Observe(KeyDownEvent value) { if (ReferenceEquals(value, evt)) received(); }
                target.RegisterCallback<KeyDownEvent>(Observe, TrickleDown.TrickleDown);
                try { guard(); _panel.visualTree.SendEvent(evt); } finally { target.UnregisterCallback<KeyDownEvent>(Observe, TrickleDown.TrickleDown); }
            }
            else
            {
                using var evt = KeyUpEvent.GetPooled(character, key, modifiers); evt.target = target;
                void Observe(KeyUpEvent value) { if (ReferenceEquals(value, evt)) received(); }
                target.RegisterCallback<KeyUpEvent>(Observe, TrickleDown.TrickleDown);
                try { guard(); _panel.visualTree.SendEvent(evt); } finally { target.UnregisterCallback<KeyUpEvent>(Observe, TrickleDown.TrickleDown); }
            }
        }
        private void SendPointer(string kind, VisualElement target, Vector2 point, int button, int pressed, EventModifiers modifiers, Action guard, Action received, int clickCount = 1)
        {
            guard(); _root.RequireTarget(target);
            if (_nativeEvents != null) { _nativeEvents.SendPointer(kind, target, point, button, pressed, modifiers, guard, received, clickCount); return; }
            var sample = new PointerSample(point, button, pressed, modifiers);
            if (kind == "down") {
                using var evt = PointerDownEvent.GetPooled(sample); evt.target = target;
                void Observe(PointerDownEvent value) { if (ReferenceEquals(value, evt)) received(); }
                target.RegisterCallback<PointerDownEvent>(Observe, TrickleDown.TrickleDown);
                try { guard(); _panel.visualTree.SendEvent(evt); } finally { target.UnregisterCallback<PointerDownEvent>(Observe, TrickleDown.TrickleDown); }
            } else if (kind == "up") {
                using var evt = PointerUpEvent.GetPooled(sample); evt.target = target;
                void Observe(PointerUpEvent value) { if (ReferenceEquals(value, evt)) received(); }
                target.RegisterCallback<PointerUpEvent>(Observe, TrickleDown.TrickleDown);
                try { guard(); _panel.visualTree.SendEvent(evt); } finally { target.UnregisterCallback<PointerUpEvent>(Observe, TrickleDown.TrickleDown); }
            } else {
                using var evt = PointerMoveEvent.GetPooled(sample); evt.target = target;
                void Observe(PointerMoveEvent value) { if (ReferenceEquals(value, evt)) received(); }
                target.RegisterCallback<PointerMoveEvent>(Observe, TrickleDown.TrickleDown);
                try { guard(); _panel.visualTree.SendEvent(evt); } finally { target.UnregisterCallback<PointerMoveEvent>(Observe, TrickleDown.TrickleDown); }
            }
        }
        private sealed class PointerSample : IPointerEvent
        {
            internal PointerSample(Vector2 point, int mouseButton, int pressed, EventModifiers keys)
            { position = point; button = mouseButton; pressedButtons = pressed; modifiers = keys; }
            public int pointerId => PointerId.mousePointerId;
            public string pointerType => UnityEngine.UIElements.PointerType.mouse;
            public bool isPrimary => true;
            public int button { get; }
            public int pressedButtons { get; }
            public Vector3 position { get; }
            public Vector3 localPosition => position;
            public Vector3 deltaPosition => Vector3.zero;
            public float deltaTime => 0;
            public int clickCount => 1;
            public float pressure => pressedButtons == 0 ? 0 : 0.5f;
            public float tangentialPressure => 0;
            public float altitudeAngle => 0;
            public float azimuthAngle => 0;
            public float twist => 0;
            public Vector2 tilt => Vector2.zero;
            public PenStatus penStatus => PenStatus.None;
            public Vector2 radius => Vector2.zero;
            public Vector2 radiusVariance => Vector2.zero;
            public EventModifiers modifiers { get; }
            public bool shiftKey => (modifiers & EventModifiers.Shift) != 0;
            public bool ctrlKey => (modifiers & EventModifiers.Control) != 0;
            public bool commandKey => (modifiers & EventModifiers.Command) != 0;
            public bool altKey => (modifiers & EventModifiers.Alt) != 0;
            public bool actionKey => ctrlKey || commandKey;
        }
    }
}
