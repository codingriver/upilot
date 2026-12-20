using System;
using System.Globalization;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Invariant legacy literals only. Pane defaults to zero, not to the current fixed pane.</summary>
    public sealed class FlowUiSplitSizeRequest
    {
        public float Size { get; }
        public int Pane { get; }
        private FlowUiSplitSizeRequest(float size, int pane) { Size = size; Pane = pane; }
        public static FlowUiSplitSizeRequest Parse(string size, string pane = null)
        {
            if (!float.TryParse(size, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out float parsed)
                || float.IsNaN(parsed) || float.IsInfinity(parsed) || parsed <= 0)
                throw new FormatException("FLOW_UI_SPLIT_FINITE_POSITIVE_SIZE_REQUIRED");
            int index = 0;
            if (!string.IsNullOrWhiteSpace(pane)
                && (!int.TryParse(pane, NumberStyles.Integer, CultureInfo.InvariantCulture, out index) || index < 0 || index > 1))
                throw new FormatException("FLOW_UI_SPLIT_PANE_ZERO_OR_ONE_REQUIRED");
            return new FlowUiSplitSizeRequest(parsed, index);
        }
    }

    /// <summary>One exact built-in initial-dimension setter, with the original fixed pane unchanged.
    /// Does not set a minimum dimension, switch panes, drag, or establish completed layout.</summary>
    public sealed class FlowUiSplitSizeBinding
    {
        private readonly FlowUiRootBinding _root;
        private readonly TwoPaneSplitView _target;
        private readonly VisualElement _parent, _content, _anchor, _line, _fixed, _flexed, _first, _second;
        private readonly IPanel _panel;
        private readonly TwoPaneSplitViewOrientation _orientation;
        private readonly PaneConfiguration _fixedConfig, _flexedConfig;
        private readonly float _outerWidth, _outerHeight;
        private bool _attempted, _faulted;
        public float BeforeSize { get; }
        public float ExpectedSize { get; }
        public int Pane { get; }
        public string Orientation => _orientation == TwoPaneSplitViewOrientation.Horizontal ? "horizontal" : "vertical";
        public bool ExpectedSizeChange => !BeforeSize.Equals(ExpectedSize);
        public bool Dispatched { get; private set; }
        public bool ReadbackVerified { get; private set; }
        public bool MutationUnverified => Dispatched && !ReadbackVerified;
        public static void RequireAuditedVersion()
        {
#if !UNITY_2022_3 && !UNITY_6000_3 && !UNITY_6000_4
            throw new NotSupportedException("FLOW_UI_SPLIT_UNITY_VERSION_NOT_AUDITED");
#endif
        }
        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
        private static bool Pixels(StyleLength actual, float expected) => actual.keyword == StyleKeyword.Undefined
            && actual.value.unit == LengthUnit.Pixel && actual.value.value.Equals(expected);
        private static bool Number(StyleFloat actual, float expected) => actual.keyword == StyleKeyword.Undefined && actual.value.Equals(expected);
        private static bool Unset(StyleLength value) => value.keyword == StyleKeyword.Null;

        private sealed class PaneConfiguration
        {
            private readonly StyleLength _minWidth, _maxWidth, _minHeight, _maxHeight;
            private readonly StyleLength _marginLeft, _marginRight, _marginTop, _marginBottom;
            private readonly StyleLength _paddingLeft, _paddingRight, _paddingTop, _paddingBottom;
            private readonly StyleLength _left, _right, _top, _bottom;
            private readonly StyleEnum<Position> _position;
            private readonly StyleEnum<DisplayStyle> _display;
            private readonly StyleEnum<Visibility> _visibility;
            private readonly string _viewData;
            private readonly bool _enabled;
            internal PaneConfiguration(VisualElement pane)
            {
                var s = pane.style;
                _minWidth = s.minWidth; _maxWidth = s.maxWidth; _minHeight = s.minHeight; _maxHeight = s.maxHeight;
                _marginLeft = s.marginLeft; _marginRight = s.marginRight; _marginTop = s.marginTop; _marginBottom = s.marginBottom;
                _paddingLeft = s.paddingLeft; _paddingRight = s.paddingRight; _paddingTop = s.paddingTop; _paddingBottom = s.paddingBottom;
                _left = s.left; _right = s.right; _top = s.top; _bottom = s.bottom;
                _position = s.position; _display = s.display; _visibility = s.visibility;
                _viewData = pane.viewDataKey; _enabled = pane.enabledSelf;
            }
            internal bool Matches(VisualElement pane)
            {
                var s = pane.style;
                return s.minWidth.Equals(_minWidth) && s.maxWidth.Equals(_maxWidth) && s.minHeight.Equals(_minHeight) && s.maxHeight.Equals(_maxHeight)
                    && s.marginLeft.Equals(_marginLeft) && s.marginRight.Equals(_marginRight) && s.marginTop.Equals(_marginTop) && s.marginBottom.Equals(_marginBottom)
                    && s.paddingLeft.Equals(_paddingLeft) && s.paddingRight.Equals(_paddingRight) && s.paddingTop.Equals(_paddingTop) && s.paddingBottom.Equals(_paddingBottom)
                    && s.left.Equals(_left) && s.right.Equals(_right) && s.top.Equals(_top) && s.bottom.Equals(_bottom)
                    && s.position.Equals(_position) && s.display.Equals(_display) && s.visibility.Equals(_visibility)
                    && string.Equals(pane.viewDataKey, _viewData, StringComparison.Ordinal) && pane.enabledSelf == _enabled;
            }
        }
        private FlowUiSplitSizeBinding(FlowUiRootBinding root, TwoPaneSplitView target, FlowUiSplitSizeRequest request)
        {
            _root = root; _target = target; _parent = target.parent; _panel = target.panel;
            Pane = target.fixedPaneIndex; _orientation = target.orientation;
            if (Pane < 0 || Pane > 1 || _orientation != TwoPaneSplitViewOrientation.Horizontal && _orientation != TwoPaneSplitViewOrientation.Vertical)
                throw new NotSupportedException("FLOW_UI_SPLIT_CONFIGURATION_UNSUPPORTED");
            if (request.Pane != Pane) throw new NotSupportedException("FLOW_UI_SPLIT_PANE_SWITCH_REQUIRES_SEPARATE_CONTRACT");
            if (!string.IsNullOrEmpty(target.viewDataKey)) throw new NotSupportedException("FLOW_UI_SPLIT_VIEW_DATA_UNSUPPORTED");
            BeforeSize = target.fixedPaneInitialDimension; ExpectedSize = request.Size;
            if (!Finite(BeforeSize) || BeforeSize <= 0) throw new NotSupportedException("FLOW_UI_SPLIT_INITIAL_DIMENSION_INVALID");
            _content = target.contentContainer;
            if (target.hierarchy.childCount != 2 || _content == null || _content.GetType() != typeof(VisualElement)
                || !ReferenceEquals(target.hierarchy[0], _content) || _content.childCount != 2)
                throw new NotSupportedException("FLOW_UI_SPLIT_BUILTIN_HIERARCHY_REQUIRED");
            _anchor = target.hierarchy[1];
            if (_anchor.GetType() != typeof(VisualElement) || _anchor.hierarchy.childCount != 1)
                throw new NotSupportedException("FLOW_UI_SPLIT_BUILTIN_HIERARCHY_REQUIRED");
            _line = _anchor.hierarchy[0]; _first = _content[0]; _second = _content[1];
            if (_line.GetType() != typeof(VisualElement) || _line.hierarchy.childCount != 0
                || _first.GetType() != typeof(VisualElement) || _second.GetType() != typeof(VisualElement))
                throw new NotSupportedException("FLOW_UI_SPLIT_EXACT_PANES_REQUIRED");
            _fixed = target.fixedPane; _flexed = target.flexedPane;
            if (!ReferenceEquals(_fixed, Pane == 0 ? _first : _second) || !ReferenceEquals(_flexed, Pane == 0 ? _second : _first))
                throw new InvalidOperationException("FLOW_UI_SPLIT_PUBLIC_SETUP_NOT_READY");
            _outerWidth = target.resolvedStyle.width; _outerHeight = target.resolvedStyle.height;
            if (!Finite(_outerWidth) || !Finite(_outerHeight) || _outerWidth <= 0 || _outerHeight <= 0)
                throw new InvalidOperationException("FLOW_UI_SPLIT_OUTER_RECT_NOT_READY");
            _fixedConfig = new PaneConfiguration(_fixed); _flexedConfig = new PaneConfiguration(_flexed);
            RequireOriginal(true);
        }
        public static FlowUiSplitSizeBinding Freeze(FlowUiRootBinding root, VisualElement target, FlowUiSplitSizeRequest request)
        {
            RequireAuditedVersion();
            if (root == null || target == null || request == null)
                throw new ArgumentNullException(root == null ? nameof(root) : target == null ? nameof(target) : nameof(request));
            if (target.GetType() != typeof(TwoPaneSplitView)) throw new NotSupportedException("FLOW_UI_SPLIT_EXACT_TYPE_REQUIRED");
            root.RequireTarget(target);
            return new FlowUiSplitSizeBinding(root, (TwoPaneSplitView)target, request);
        }
        private void RequireOriginal(bool baseline)
        {
            _root.RequireTarget(_target); _root.RequireTarget(_first); _root.RequireTarget(_second);
            if (!ReferenceEquals(_target.parent, _parent) || !ReferenceEquals(_target.panel, _panel)
                || !_target.enabledInHierarchy || !ElementVisibilityEvaluator.IsVisible(_target)
                || !ElementVisibilityEvaluator.IsVisible(_fixed) || !ElementVisibilityEvaluator.IsVisible(_flexed))
                throw new InvalidOperationException("FLOW_UI_SPLIT_ORIGINAL_TARGET_CHANGED");
            if (_target.fixedPaneIndex != Pane || _target.orientation != _orientation || !string.IsNullOrEmpty(_target.viewDataKey)
                || !_target.resolvedStyle.width.Equals(_outerWidth) || !_target.resolvedStyle.height.Equals(_outerHeight))
                throw new InvalidOperationException("FLOW_UI_SPLIT_CONFIGURATION_CHANGED");
            if (_target.hierarchy.childCount != 2 || !ReferenceEquals(_target.hierarchy[0], _content) || !ReferenceEquals(_target.contentContainer, _content)
                || !ReferenceEquals(_target.hierarchy[1], _anchor) || _anchor.hierarchy.childCount != 1 || !ReferenceEquals(_anchor.hierarchy[0], _line)
                || _line.hierarchy.childCount != 0 || _content.childCount != 2 || !ReferenceEquals(_content[0], _first) || !ReferenceEquals(_content[1], _second)
                || !ReferenceEquals(_target.fixedPane, _fixed) || !ReferenceEquals(_target.flexedPane, _flexed))
                throw new InvalidOperationException("FLOW_UI_SPLIT_CHILDREN_CHANGED");
            if (!_fixedConfig.Matches(_fixed) || !_flexedConfig.Matches(_flexed))
                throw new InvalidOperationException("FLOW_UI_SPLIT_PANE_CONSTRAINTS_CHANGED");
            float size = baseline ? BeforeSize : ExpectedSize;
            if (!_target.fixedPaneInitialDimension.Equals(size)) throw new InvalidOperationException("FLOW_UI_SPLIT_DIMENSION_CHANGED");
            var fixedStyle = _fixed.style; var flexStyle = _flexed.style;
            bool dimension = _orientation == TwoPaneSplitViewOrientation.Horizontal
                ? Pixels(fixedStyle.width, size) && Unset(fixedStyle.height)
                : Pixels(fixedStyle.height, size) && Unset(fixedStyle.width);
            if (!dimension || !Unset(fixedStyle.flexBasis) || !Number(fixedStyle.flexGrow, 0) || !Number(fixedStyle.flexShrink, 0)
                || !Unset(flexStyle.width) || !Unset(flexStyle.height) || !Pixels(flexStyle.flexBasis, 0)
                || !Number(flexStyle.flexGrow, 1) || !Number(flexStyle.flexShrink, 0))
                throw new InvalidOperationException("FLOW_UI_SPLIT_NATIVE_INLINE_CONFIGURATION_CHANGED");
        }
        public void ApplyOnce(Action checkOriginalOwner)
        {
            if (checkOriginalOwner == null) throw new ArgumentNullException(nameof(checkOriginalOwner));
            if (_attempted || _faulted) throw new InvalidOperationException("FLOW_UI_SPLIT_REPLAY_FORBIDDEN");
            _attempted = true;
            try
            {
                checkOriginalOwner(); RequireOriginal(true); FlowUiDispatcherGuard.RequireOpen(_target);
                Dispatched = true;
                _target.fixedPaneInitialDimension = ExpectedSize; // The sole typed setter; no style/min/pane assignments or input.
                checkOriginalOwner(); RequireOriginal(false); FlowUiDispatcherGuard.RequireOpen(_target);
            }
            catch { _faulted = true; throw; }
        }
        public bool Readback(Action checkOriginalOwner)
        {
            if (checkOriginalOwner == null) throw new ArgumentNullException(nameof(checkOriginalOwner));
            if (_faulted || ReadbackVerified) throw new InvalidOperationException("FLOW_UI_SPLIT_CONTINUATION_FORBIDDEN");
            if (!Dispatched) throw new InvalidOperationException("FLOW_UI_SPLIT_SUCCESSFUL_SET_RECEIPT_REQUIRED");
            try
            {
                checkOriginalOwner(); RequireOriginal(false); FlowUiDispatcherGuard.RequireOpen(_target);
                // Both the property and actual original pane inline dimension were read above.
                checkOriginalOwner(); RequireOriginal(false);
                ReadbackVerified = true; return true;
            }
            catch { _faulted = true; throw; }
        }
    }
}
