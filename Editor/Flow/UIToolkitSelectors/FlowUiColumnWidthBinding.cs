using System;
using System.Globalization;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Pure requested-width literals; column name/title and collection index are exclusive.</summary>
    public sealed class FlowUiColumnWidthRequest
    {
        public string Column { get; }
        public int? Index { get; }
        public float Width { get; }
        private FlowUiColumnWidthRequest(string column, int? index, float width) { Column = column; Index = index; Width = width; }
        public static FlowUiColumnWidthRequest Parse(string width, string column = null, string index = null)
        {
            bool byName = !string.IsNullOrWhiteSpace(column), byIndex = !string.IsNullOrWhiteSpace(index);
            if (byName == byIndex) throw new FormatException("FLOW_UI_COLUMN_EXACTLY_ONE_ADDRESS_REQUIRED");
            int? parsedIndex = null;
            if (byIndex)
            {
                if (!int.TryParse(index, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) || value < 0)
                    throw new FormatException("FLOW_UI_COLUMN_NONNEGATIVE_INDEX_REQUIRED");
                parsedIndex = value;
            }
            if (!float.TryParse(width, NumberStyles.Float, CultureInfo.InvariantCulture, out float pixels)
                || float.IsNaN(pixels) || float.IsInfinity(pixels) || pixels <= 0)
                throw new FormatException("FLOW_UI_COLUMN_FINITE_POSITIVE_WIDTH_REQUIRED");
            return new FlowUiColumnWidthRequest(byName ? column : null, parsedIndex, pixels);
        }
    }

    /// <summary>One exact native Column.width requested-pixel assignment and distinct property observation.
    /// No pointer drag, resolved header/cell geometry, sorting or data correctness is implied.</summary>
    public sealed class FlowUiColumnWidthBinding
    {
        private readonly FlowUiRootBinding _root;
        private readonly MultiColumnListView _target;
        private readonly VisualElement _parent;
        private readonly IPanel _panel;
        private readonly Columns _columns;
        private readonly ColumnConfiguration[] _configuration;
        private readonly string _primary;
        private readonly bool _reorderable, _resizable, _preview;
        private readonly Columns.StretchMode _stretch;
        private readonly Column _column;
        private bool _attempted, _setterCompleted, _readbackAttempted, _faulted;
        public int Index { get; }
        public string ColumnName { get; }
        public string ColumnTitle { get; }
        public float BeforeWidth { get; }
        public float ExpectedWidth { get; }
        public bool ExpectedWidthChange => !BeforeWidth.Equals(ExpectedWidth);
        public bool Dispatched { get; private set; }
        public bool ReadbackVerified { get; private set; }
        public bool MutationUnverified => Dispatched && !ReadbackVerified;
        public static void RequireAuditedVersion()
        {
#if !UNITY_2022_3 && !UNITY_6000_3 && !UNITY_6000_4
            throw new NotSupportedException("FLOW_UI_COLUMN_UNITY_VERSION_NOT_AUDITED");
#endif
        }
        private sealed class ColumnConfiguration
        {
            internal readonly Column Column;
            internal readonly Length Width;
            private readonly string _name, _title;
            private readonly Length _min, _max;
            private readonly bool _visible, _stretchable, _sortable, _optional, _resizable;
            private readonly Background _icon;
            private readonly Func<VisualElement> _makeHeader, _makeCell;
            private readonly Action<VisualElement> _bindHeader, _unbindHeader, _destroyHeader, _destroyCell;
            private readonly Action<VisualElement, int> _bindCell, _unbindCell;
            internal ColumnConfiguration(Column column)
            {
                Column = column; Width = column.width; _name = column.name; _title = column.title;
                _min = column.minWidth; _max = column.maxWidth; _visible = column.visible;
                _stretchable = column.stretchable; _sortable = column.sortable; _optional = column.optional; _resizable = column.resizable;
                _icon = column.icon; _makeHeader = column.makeHeader; _bindHeader = column.bindHeader;
                _unbindHeader = column.unbindHeader; _destroyHeader = column.destroyHeader;
                _makeCell = column.makeCell; _bindCell = column.bindCell; _unbindCell = column.unbindCell; _destroyCell = column.destroyCell;
            }
            internal bool Matches(Columns columns, Column current)
            {
                return ReferenceEquals(current, Column) && ReferenceEquals(current.collection, columns)
                    && string.Equals(current.name, _name, StringComparison.Ordinal) && string.Equals(current.title, _title, StringComparison.Ordinal)
                    && current.minWidth.Equals(_min) && current.maxWidth.Equals(_max) && current.visible == _visible
                    && current.stretchable == _stretchable && current.sortable == _sortable && current.optional == _optional && current.resizable == _resizable
                    && current.icon.Equals(_icon) && ReferenceEquals(current.makeHeader, _makeHeader) && ReferenceEquals(current.bindHeader, _bindHeader)
                    && ReferenceEquals(current.unbindHeader, _unbindHeader) && ReferenceEquals(current.destroyHeader, _destroyHeader)
                    && ReferenceEquals(current.makeCell, _makeCell) && ReferenceEquals(current.bindCell, _bindCell)
                    && ReferenceEquals(current.unbindCell, _unbindCell) && ReferenceEquals(current.destroyCell, _destroyCell);
            }
        }
        private FlowUiColumnWidthBinding(FlowUiRootBinding root, MultiColumnListView target, FlowUiColumnWidthRequest request)
        {
            _root = root; _target = target; _parent = target.parent; _panel = target.panel; _columns = target.columns;
            if (_columns == null || _columns.GetType() != typeof(Columns)) throw new NotSupportedException("FLOW_UI_COLUMN_EXACT_COLLECTION_REQUIRED");
            if (!string.IsNullOrEmpty(target.viewDataKey)) throw new NotSupportedException("FLOW_UI_COLUMN_VIEW_DATA_UNSUPPORTED");
            _configuration = new ColumnConfiguration[_columns.Count];
            // Reject all custom Column implementations before any property/configuration observations.
            for (int i = 0; i < _configuration.Length; i++)
                if (_columns[i] == null || _columns[i].GetType() != typeof(Column)) throw new NotSupportedException("FLOW_UI_COLUMN_EXACT_COLUMN_REQUIRED");
            int found = -1;
            for (int i = 0; i < _configuration.Length; i++)
            {
                var column = _columns[i];
                _configuration[i] = new ColumnConfiguration(column);
                if (request.Index.HasValue ? request.Index.Value == i
                    : string.Equals(column.name, request.Column, StringComparison.Ordinal) || string.Equals(column.title, request.Column, StringComparison.Ordinal))
                {
                    if (found >= 0) throw new InvalidOperationException("FLOW_UI_COLUMN_ADDRESS_AMBIGUOUS");
                    found = i;
                }
            }
            if (found < 0) throw new InvalidOperationException("FLOW_UI_COLUMN_ADDRESS_NOT_FOUND");
            Index = found; _column = _columns[Index]; ColumnName = _column.name; ColumnTitle = _column.title;
            Length before = _column.width;
            if (before.unit != LengthUnit.Pixel || float.IsNaN(before.value) || float.IsInfinity(before.value) || before.value < 0)
                throw new NotSupportedException("FLOW_UI_COLUMN_FINITE_NONNEGATIVE_PIXEL_BASELINE_REQUIRED");
            if (!_column.visible) throw new NotSupportedException("FLOW_UI_COLUMN_VISIBLE_COLUMN_REQUIRED");
            BeforeWidth = before.value; ExpectedWidth = request.Width;
            _primary = _columns.primaryColumnName; _reorderable = _columns.reorderable; _resizable = _columns.resizable;
            _preview = _columns.resizePreview; _stretch = _columns.stretchMode;
            RequireOriginal(true);
        }
        public static FlowUiColumnWidthBinding Freeze(FlowUiRootBinding root, VisualElement target, FlowUiColumnWidthRequest request)
        {
            RequireAuditedVersion();
            if (root == null || target == null || request == null)
                throw new ArgumentNullException(root == null ? nameof(root) : target == null ? nameof(target) : nameof(request));
            if (target.GetType() != typeof(MultiColumnListView)) throw new NotSupportedException("FLOW_UI_COLUMN_EXACT_LIST_VIEW_REQUIRED");
            root.RequireTarget(target);
            return new FlowUiColumnWidthBinding(root, (MultiColumnListView)target, request);
        }
        private void RequireOriginal(bool baseline)
        {
            if (_faulted) throw new InvalidOperationException("FLOW_UI_COLUMN_CONTINUATION_FORBIDDEN");
            _root.RequireTarget(_target);
            if (!ReferenceEquals(_target.parent, _parent) || !ReferenceEquals(_target.panel, _panel)
                || !_target.enabledInHierarchy || !ElementVisibilityEvaluator.IsVisible(_target) || !string.IsNullOrEmpty(_target.viewDataKey))
                throw new InvalidOperationException("FLOW_UI_COLUMN_ORIGINAL_TARGET_CHANGED");
            if (!ReferenceEquals(_target.columns, _columns) || _columns.Count != _configuration.Length
                || !string.Equals(_columns.primaryColumnName, _primary, StringComparison.Ordinal) || _columns.reorderable != _reorderable
                || _columns.resizable != _resizable || _columns.resizePreview != _preview || _columns.stretchMode != _stretch)
                throw new InvalidOperationException("FLOW_UI_COLUMN_COLLECTION_CHANGED");
            for (int i = 0; i < _configuration.Length; i++)
            {
                var current = _columns[i];
                if (!_configuration[i].Matches(_columns, current)) throw new InvalidOperationException("FLOW_UI_COLUMN_CONFIGURATION_CHANGED");
                Length expected = i == Index ? new Length(baseline ? BeforeWidth : ExpectedWidth, LengthUnit.Pixel) : _configuration[i].Width;
                if (!current.width.Equals(expected)) throw new InvalidOperationException("FLOW_UI_COLUMN_REQUESTED_WIDTH_CHANGED");
            }
        }
        public void ApplyOnce(Action checkOriginalOwner)
        {
            if (checkOriginalOwner == null) throw new ArgumentNullException(nameof(checkOriginalOwner));
            if (_attempted || _faulted) { _faulted = true; throw new InvalidOperationException("FLOW_UI_COLUMN_REPLAY_FORBIDDEN"); }
            _attempted = true; // Consumed before original-owner and baseline guards, including reentry.
            try
            {
                checkOriginalOwner(); RequireOriginal(true); FlowUiDispatcherGuard.RequireOpen(_target);
                Dispatched = true;
                _column.width = new Length(ExpectedWidth, LengthUnit.Pixel); // The only native property assignment.
                checkOriginalOwner(); RequireOriginal(false); FlowUiDispatcherGuard.RequireOpen(_target);
                _setterCompleted = true;
            }
            catch { _faulted = true; throw; }
        }
        public bool Readback(Action checkOriginalOwner)
        {
            if (checkOriginalOwner == null) throw new ArgumentNullException(nameof(checkOriginalOwner));
            if (_faulted || _readbackAttempted || ReadbackVerified)
            { _faulted = true; throw new InvalidOperationException("FLOW_UI_COLUMN_CONTINUATION_FORBIDDEN"); }
            if (!Dispatched) throw new InvalidOperationException("FLOW_UI_COLUMN_SET_RECEIPT_REQUIRED");
            if (!_setterCompleted) { _faulted = true; throw new InvalidOperationException("FLOW_UI_COLUMN_SETTER_STILL_ACTIVE"); }
            _readbackAttempted = true; // Consumed before a guard can synchronously reenter observation.
            try
            {
                checkOriginalOwner(); RequireOriginal(false); FlowUiDispatcherGuard.RequireOpen(_target);
                Length actual = _column.width;
                checkOriginalOwner(); RequireOriginal(false); FlowUiDispatcherGuard.RequireOpen(_target);
                ReadbackVerified = actual.unit == LengthUnit.Pixel && actual.value.Equals(ExpectedWidth);
                if (!ReadbackVerified) _faulted = true;
                return ReadbackVerified;
            }
            catch { _faulted = true; throw; }
        }
    }
}
