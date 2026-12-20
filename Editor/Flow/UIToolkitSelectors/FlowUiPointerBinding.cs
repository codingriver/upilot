using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Actual synchronous edge observations, never dispatch or replay authority.</summary>
    public sealed class FlowUiPointerEdgeReceipt
    {
        public string Kind { get; }
        public int Ordinal { get; }
        public long NativeEventTimestampMs { get; }
        public int TargetReceiptCount { get; }
        public int ClickReceiptCount { get; }
        public int ActualClickCount { get; }
        public bool Verified { get; }
        internal FlowUiPointerEdgeReceipt(string kind, int ordinal, long timestamp, int targets, int clicks, int count, bool verified)
        { Kind = kind; Ordinal = ordinal; NativeEventTimestampMs = timestamp; TargetReceiptCount = targets;
            ClickReceiptCount = clicks; ActualClickCount = count; Verified = verified; }
    }

    /// <summary>One frozen synthetic pointer interaction. Owns no input device, panel, session or scheduler.</summary>
    public sealed class FlowUiPointerBinding
    {
        // Copy through Unity's public IPointerEvent overload. The Event overload changes global pressed-button state.
        private sealed class Sample : IPointerEvent
        {
            internal Sample(Vector2 point, int mouseButton, EventModifiers keys, bool down, int count)
            { position = point; button = mouseButton; modifiers = keys; pressedButtons = down ? 1 << mouseButton : 0; clickCount = count; }
            public int pointerId => PointerId.mousePointerId;
            public string pointerType => UnityEngine.UIElements.PointerType.mouse;
            public bool isPrimary => true;
            public int button { get; }
            public int pressedButtons { get; }
            public Vector3 position { get; }
            public Vector3 localPosition => position;
            public Vector3 deltaPosition => Vector3.zero;
            public float deltaTime => 0;
            public int clickCount { get; }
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

        private readonly VisualElement _target;
        private readonly IPanel _panel;
        private readonly Vector2 _point;
        private readonly int _button, _clicks;
        private readonly EventModifiers _modifiers;
        private readonly bool[] _attempted;
        private VisualElement _picked;
        private int _completed;
        private bool _doubleSequenceAttempted;
        private readonly List<FlowUiPointerEdgeReceipt> _edgeReceipts = new();
        public bool DoubleSequenceFailed { get; private set; }
        public IReadOnlyList<FlowUiPointerEdgeReceipt> EdgeReceipts => Array.AsReadOnly(_edgeReceipts.ToArray());
        public bool PointerMayBeActive { get; private set; }
        public int PointerDownReceipts { get; private set; }
        public int PointerUpReceipts { get; private set; }
        public int ClickReceipts { get; private set; }
        public int LastClickCount { get; private set; }
        public bool Complete => _completed == _attempted.Length;
        public string NextKind => Complete ? "observe" : _completed == 0 ? "focus" : _completed % 2 == 1 ? "down" : "up";

        public FlowUiPointerBinding(VisualElement target, int button, EventModifiers modifiers, int clicks)
        {
            FlowUiPopupGuard.RequireOrdinaryPointerTarget(target);
            FlowUiSelector.RequireAuditedFocusTarget(target); // Reject custom virtual implementations before reading geometry or focusability.
            if (button != 0 || clicks < 1 || clicks > 2) throw new ArgumentOutOfRangeException("FLOW_UI_POINTER_OPTIONS_INVALID");
            if ((modifiers & ~(EventModifiers.Shift | EventModifiers.Control | EventModifiers.Alt | EventModifiers.Command)) != 0)
                throw new NotSupportedException("FLOW_UI_POINTER_MODIFIERS_UNSUPPORTED");
            _target = target; _panel = target.panel;
            if (_panel == null) throw new InvalidOperationException("FLOW_UI_POINTER_TARGET_NOT_ATTACHED");
            var bounds = target.worldBound; _point = bounds.center;
            if (!Finite(_point.x) || !Finite(_point.y) || !Finite(bounds.width) || !Finite(bounds.height) || bounds.width <= 0 || bounds.height <= 0)
                throw new InvalidOperationException("FLOW_UI_POINTER_GEOMETRY_UNAVAILABLE");
            _button = button; _modifiers = modifiers; _clicks = clicks; _attempted = new bool[1 + 2 * clicks];
        }
        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
        private void RequireTarget()
        {
            if (!ReferenceEquals(_target.panel, _panel) || !ElementVisibilityEvaluator.IsVisible(_target) || !_target.enabledInHierarchy
                || _target.worldBound.center != _point)
                throw new InvalidOperationException("FLOW_UI_POINTER_ORIGINAL_TARGET_CHANGED");
        }
        private void Begin(string kind, Action guard)
        {
            if (guard == null) throw new ArgumentNullException(nameof(guard));
            if (DoubleSequenceFailed || Complete || NextKind != kind || _attempted[_completed]) throw new InvalidOperationException("FLOW_UI_POINTER_REPLAY_FORBIDDEN");
            guard(); RequireTarget(); FlowUiDispatcherGuard.RequireOpen(_target);
            _attempted[_completed] = true; // Picking, focus and event propagation can invoke user code; never repeat a dispatched attempt.
        }
        public void FocusOnce(Action guard)
        {
            Begin("focus", guard);
            // Explicit pointer coordinates do not require keyboard focus. Keep the legacy preparation phase name.
            guard(); RequireTarget(); FlowUiDispatcherGuard.RequireOpen(_target); _completed++;
        }
        public void DispatchDoubleSequence(Action guard)
        {
            if (_clicks != 2 || _completed != 1 || _doubleSequenceAttempted || DoubleSequenceFailed)
                throw new InvalidOperationException("FLOW_UI_POINTER_DOUBLE_SEQUENCE_REPLAY_FORBIDDEN");
            if (guard == null) throw new ArgumentNullException(nameof(guard));
            guard(); RequireTarget(); FlowUiDispatcherGuard.RequireOpen(_target);
            // One accepted native phase owns this bounded sequence. No persistence, await,
            // polling, retry or scheduler runs between its four real pointer edges.
            _doubleSequenceAttempted = true;
            try
            {
                DispatchOnce("down", guard);
                DispatchOnce("up", guard);
                DispatchOnce("down", guard);
                DispatchOnce("up", guard);
            }
            catch
            {
                DoubleSequenceFailed = true;
                throw; // Retain partial native facts; neither this method nor cleanup supplies a missing edge.
            }
        }
        public void DispatchOnce(string kind, Action guard)
        {
            if (kind != "down" && kind != "up") throw new ArgumentException("FLOW_UI_POINTER_PHASE_KIND_INVALID");
            Begin(kind, guard);
            bool down = kind == "down";
            var capture = _panel.GetCapturingElement(PointerId.mousePointerId);
            if (down && capture != null || !down && capture != null && (capture is not VisualElement capturedTarget || !FlowUiRootBinding.Contains(_target, capturedTarget)))
                throw new InvalidOperationException("FLOW_UI_POINTER_CAPTURE_CONFLICT");
            // Picking is intentionally inside this original committed native phase, never in static validation or Prepare.
            var picked = _panel.Pick(_point);
            guard(); RequireTarget(); FlowUiDispatcherGuard.RequireOpen(_target);
            if (picked == null || !FlowUiRootBinding.Contains(_target, picked) || _picked != null && !ReferenceEquals(_picked, picked))
                throw new InvalidOperationException("FLOW_UI_POINTER_PICK_CHANGED");
            _picked ??= picked;
            int count = (_completed + 1) / 2;
            int received = 0, clicks = 0, observedClickCount = 0, ordinal = _completed;
            long nativeTimestamp = 0; bool verified = false;
            EventBase dispatched = null;
            void Down(PointerDownEvent evt) { if (ReferenceEquals(evt, dispatched) && FlowUiRootBinding.Contains(_target, evt.target as VisualElement)) { received++; nativeTimestamp = evt.timestamp; } }
            void Up(PointerUpEvent evt) { if (ReferenceEquals(evt, dispatched) && FlowUiRootBinding.Contains(_target, evt.target as VisualElement)) { received++; nativeTimestamp = evt.timestamp; } }
            void Click(ClickEvent evt)
            {
                if (evt.pointerId == PointerId.mousePointerId && evt.button == _button && FlowUiRootBinding.Contains(_target, evt.target as VisualElement))
                { clicks++; observedClickCount = evt.clickCount; }
            }
            if (down) _target.RegisterCallback<PointerDownEvent>(Down, TrickleDown.TrickleDown);
            else { _target.RegisterCallback<PointerUpEvent>(Up, TrickleDown.TrickleDown); _target.RegisterCallback<ClickEvent>(Click, TrickleDown.TrickleDown); }
            try
            {
                guard(); RequireTarget(); FlowUiDispatcherGuard.RequireOpen(_target);
                PointerMayBeActive = true; // Remains unverified on any exception, including after a native up.
                var sample = new Sample(_point, _button, _modifiers, down, count);
                if (down)
                {
                    using var evt = PointerDownEvent.GetPooled(sample); dispatched = evt; _panel.visualTree.SendEvent(evt);
                }
                else
                {
                    using var evt = PointerUpEvent.GetPooled(sample); dispatched = evt; _panel.visualTree.SendEvent(evt);
                }
                guard(); RequireTarget(); FlowUiDispatcherGuard.RequireOpen(_target);
                if (received != 1) throw new InvalidOperationException("FLOW_UI_POINTER_TARGET_RECEIPT_MISSING_OR_AMBIGUOUS");
                if (down) PointerDownReceipts++;
                else
                {
                    PointerUpReceipts++;
                    if (clicks != 1 || _clicks == 2 && count == 2 && observedClickCount != 2)
                        throw new InvalidOperationException("FLOW_UI_POINTER_CLICK_RECEIPT_MISSING_OR_AMBIGUOUS");
                    ClickReceipts++; LastClickCount = observedClickCount;
                    if (_panel.GetCapturingElement(PointerId.mousePointerId) != null)
                        throw new InvalidOperationException("FLOW_UI_POINTER_CAPTURE_RELEASE_UNVERIFIED");
                    PointerMayBeActive = false;
                }
                _completed++; verified = true;
            }
            finally
            {
                if (_clicks == 2 && dispatched != null)
                    _edgeReceipts.Add(new FlowUiPointerEdgeReceipt(kind, ordinal, nativeTimestamp, received, clicks, observedClickCount, verified));
                if (down) _target.UnregisterCallback<PointerDownEvent>(Down, TrickleDown.TrickleDown);
                else { _target.UnregisterCallback<PointerUpEvent>(Up, TrickleDown.TrickleDown); _target.UnregisterCallback<ClickEvent>(Click, TrickleDown.TrickleDown); }
            }
        }
        public bool ObserveComplete()
        {
            RequireTarget();
            return Complete && !DoubleSequenceFailed && !PointerMayBeActive && PointerDownReceipts == _clicks && PointerUpReceipts == _clicks
                && ClickReceipts == _clicks && _panel.GetCapturingElement(PointerId.mousePointerId) == null;
        }
    }
}
