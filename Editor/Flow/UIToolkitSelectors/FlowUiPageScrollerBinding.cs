using System;
using System.Globalization;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Pure immutable paging literals. Does not resolve a target or invoke Unity APIs.</summary>
    public sealed class FlowUiPageScrollerRequest
    {
        public int Sign { get; }
        public int Pages { get; }
        public float? ExplicitPageSize { get; }
        private FlowUiPageScrollerRequest(int sign, int pages, float? size) { Sign = sign; Pages = pages; ExplicitPageSize = size; }
        public static FlowUiPageScrollerRequest Parse(string direction, string pages = null, string pageSize = null)
        {
            int sign;
            switch (direction?.Trim().ToLowerInvariant())
            {
                case "up": case "left": case "decrease": case "previous": sign = -1; break;
                case "down": case "right": case "increase": case "next": sign = 1; break;
                default: throw new FormatException("FLOW_UI_SCROLLER_DIRECTION_INVALID");
            }
            int count = 1;
            if (!string.IsNullOrWhiteSpace(pages) && (!int.TryParse(pages, NumberStyles.Integer, CultureInfo.InvariantCulture, out count) || count <= 0))
                throw new FormatException("FLOW_UI_SCROLLER_PAGES_INVALID");
            float? size = null;
            if (!string.IsNullOrWhiteSpace(pageSize))
            {
                if (!float.TryParse(pageSize, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed)
                    || float.IsNaN(parsed) || float.IsInfinity(parsed) || parsed <= 0)
                    throw new FormatException("FLOW_UI_SCROLLER_PAGE_SIZE_INVALID");
                size = parsed;
            }
            return new FlowUiPageScrollerRequest(sign, count, size);
        }
    }

    /// <summary>One typed Scroller.value assignment; exact native binding, frozen baseline/range and separate readback.</summary>
    public sealed class FlowUiPageScrollerBinding
    {
        private readonly Scroller _target;
        private readonly Slider _slider;
        private readonly IPanel _panel;
        private readonly float _low, _high;
        private readonly SliderDirection _direction;
        private readonly bool _inverted;
        public float BeforeValue { get; }
        public float ExpectedValue { get; }
        private bool _attempted, _faulted, _readbackAttempted;
        public bool Dispatched { get; private set; }
        public bool ReadbackVerified { get; private set; }
        public bool MutationUnverified => Dispatched && !ReadbackVerified;
        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
        private FlowUiPageScrollerBinding(Scroller target, FlowUiPageScrollerRequest request)
        {
            _target = target; _slider = target.slider; _panel = target.panel;
            // Audited Unity Scroller owns its private nested ScrollerSlider. Reject a different
            // implementation before calling Scroller getters that delegate to virtual Slider members.
            var type = _slider?.GetType();
            if (type == null || type.Assembly != typeof(Scroller).Assembly || type.DeclaringType != typeof(Scroller)
                || type.Name != "ScrollerSlider" || !FlowUiRootBinding.Contains(target, _slider))
                throw new NotSupportedException("FLOW_UI_SCROLLER_SLIDER_CONTRACT_UNSUPPORTED");
            _low = target.lowValue; _high = target.highValue; _direction = _slider.direction; _inverted = _slider.inverted; BeforeValue = target.value;
            if (!Finite(_low) || !Finite(_high) || !Finite(_high - _low) || _low > _high || !Finite(BeforeValue))
                throw new NotSupportedException("FLOW_UI_SCROLLER_RANGE_INVALID");
            float pageSize = request.ExplicitPageSize ?? Mathf.Max(1f, (_high - _low) * 0.1f);
            // Double intermediate avoids overflowing a valid finite page size * positive page count.
            double next = BeforeValue + (double)pageSize * request.Pages * request.Sign;
            ExpectedValue = (float)Math.Max(_low, Math.Min(_high, next));
        }
        public static FlowUiPageScrollerBinding Freeze(VisualElement target, FlowUiPageScrollerRequest request)
        {
            if (target == null || request == null) throw new ArgumentNullException(target == null ? nameof(target) : nameof(request));
            if (target.GetType() != typeof(Scroller)) throw new NotSupportedException("FLOW_UI_SCROLLER_EXACT_TYPE_REQUIRED");
            return new FlowUiPageScrollerBinding((Scroller)target, request);
        }
        private void RequireOriginal()
        {
            if (!ReferenceEquals(_target.panel, _panel) || !ReferenceEquals(_target.slider, _slider) || !FlowUiRootBinding.Contains(_target, _slider)
                || !_target.lowValue.Equals(_low) || !_target.highValue.Equals(_high) || _slider.direction != _direction || _slider.inverted != _inverted)
                throw new InvalidOperationException("FLOW_UI_SCROLLER_BINDING_CHANGED");
        }
        public void ApplyOnce(Action guard)
        {
            if (guard == null) throw new ArgumentNullException(nameof(guard));
            if (_attempted || _faulted) throw new InvalidOperationException("FLOW_UI_SCROLLER_REPLAY_FORBIDDEN");
            _attempted = true; // Consume before owner/field guards, including synchronous guard reentry.
            try
            {
                guard(); RequireOriginal();
                if (!_target.value.Equals(BeforeValue)) throw new InvalidOperationException("FLOW_UI_SCROLLER_BASELINE_CHANGED");
                FlowUiDispatcherGuard.RequireOpen(_target);
                Dispatched = true; // Setter/callback failure never permits another native assignment.
                _target.value = ExpectedValue;
                guard(); RequireOriginal(); FlowUiDispatcherGuard.RequireOpen(_target);
            }
            catch { _faulted = true; throw; }
        }
        public bool Readback(Action originalOwner)
        {
            if (originalOwner == null) throw new ArgumentNullException(nameof(originalOwner));
            if (_faulted || _readbackAttempted || ReadbackVerified) throw new InvalidOperationException("FLOW_UI_SCROLLER_CONTINUATION_FORBIDDEN");
            if (!Dispatched) throw new InvalidOperationException("FLOW_UI_SCROLLER_SET_RECEIPT_REQUIRED");
            _readbackAttempted = true; // Consume before an owner guard can synchronously reenter observation.
            try
            {
                originalOwner(); RequireOriginal();
                bool matched = Mathf.Approximately(_target.value, ExpectedValue);
                originalOwner(); RequireOriginal();
                ReadbackVerified = matched; if (!matched) _faulted = true;
                return matched;
            }
            catch { _faulted = true; throw; }
        }
        /// <summary>Compatibility observation only; it cannot verify cleanup or revive a failed mutation.</summary>
        public bool MatchesExpected()
        {
            if (_faulted) throw new InvalidOperationException("FLOW_UI_SCROLLER_CONTINUATION_FORBIDDEN");
            RequireOriginal();
            return Dispatched && Mathf.Approximately(_target.value, ExpectedValue);
        }
    }
}
