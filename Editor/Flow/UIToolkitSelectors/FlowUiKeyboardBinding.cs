using System;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>One synthetic non-text UI key pair. Owns no device, simulator, window or scheduler.</summary>
    public sealed class FlowUiKeyboardBinding
    {
        private readonly FlowUiRootBinding _root;
        private readonly VisualElement _target, _parent;
        private readonly IPanel _panel;
        private readonly KeyCode _key;
        private readonly FlowUiFocusRecovery _focus;
        public int FocusRecoveryAttempts => _focus.RecoveryAttempts;
        private int _completed;
        private bool _faulted;
        public bool FocusAttempted { get; private set; }
        public bool DownAttempted { get; private set; }
        public bool UpAttempted { get; private set; }
        public bool SequenceUnverified { get; private set; }
        public int DownRootReceipts { get; private set; }
        public int DownTargetReceipts { get; private set; }
        public int UpRootReceipts { get; private set; }
        public int UpTargetReceipts { get; private set; }
        public string FocusTicketId { get; private set; }
        public string DownTicketId { get; private set; }
        public string UpTicketId { get; private set; }
        public string NextKind => _completed == 0 ? "focus" : _completed == 1 ? "down" : _completed == 2 ? "up" : "observe";

        public static KeyCode ParseKey(string name)
        {
#if !UNITY_2022_3 && !UNITY_6000_3 && !UNITY_6000_4
            throw new NotSupportedException("FLOW_UI_KEY_UNITY_VERSION_NOT_AUDITED");
#else
            return name?.Trim().ToLowerInvariant() switch {
                "f1" => KeyCode.F1, "f2" => KeyCode.F2,
                _ => throw new NotSupportedException("FLOW_UI_KEY_NON_TEXT_NAMED_KEY_REQUIRED")
            };
#endif
        }
        public FlowUiKeyboardBinding(FlowUiRootBinding root, VisualElement target, KeyCode key)
        {
            if (target == null) throw new ArgumentNullException(nameof(target));
            // Reject virtual/custom implementations before reading any target property.
            if (target.GetType() != typeof(Button) && target.GetType() != typeof(VisualElement))
                throw new NotSupportedException("FLOW_UI_KEY_EXACT_BUTTON_OR_VISUAL_ELEMENT_REQUIRED");
            if (key != ParseKey(key.ToString())) throw new NotSupportedException("FLOW_UI_KEY_NON_TEXT_NAMED_KEY_REQUIRED");
            _root = root ?? throw new ArgumentNullException(nameof(root)); _root.RequireTarget(target);
            if (ReferenceEquals(root.Root, target)) throw new NotSupportedException("FLOW_UI_KEY_ROOT_TARGET_UNSUPPORTED");
            _target = target; _parent = target.parent; _panel = target.panel; _key = key;
            _focus = new FlowUiFocusRecovery(root);
            if (_panel == null || _panel.contextType != ContextType.Editor)
                throw new NotSupportedException("FLOW_UI_KEY_EDITOR_PANEL_REQUIRED");
            RequireTarget();
        }
        private void RequireTarget()
        {
            _root.RequireTarget(_target);
            if (!ReferenceEquals(_target.parent, _parent) || !ReferenceEquals(_target.panel, _panel)
                || !_target.focusable || !_target.enabledInHierarchy || !ElementVisibilityEvaluator.IsVisible(_target))
                throw new InvalidOperationException("FLOW_UI_KEY_ORIGINAL_TARGET_CHANGED");
        }
        private void RequireFocusedTarget()
        {
            RequireTarget();
            if (!ReferenceEquals(_panel.focusController?.focusedElement, _target))
                throw new InvalidOperationException("FLOW_UI_KEY_ORIGINAL_FOCUS_CHANGED");
        }
        private void Check(Action guard, bool focused)
        {
            guard();
            if (focused) { _focus.Ensure(_target, guard); RequireFocusedTarget(); } else RequireTarget();
            FlowUiDispatcherGuard.RequireOpen(_target);
        }
        private void Begin(string kind, string ticketId, Action guard)
        {
            if (guard == null) throw new ArgumentNullException(nameof(guard));
            if (string.IsNullOrWhiteSpace(ticketId)) throw new ArgumentException("FLOW_UI_KEY_ORIGINAL_TICKET_REQUIRED");
            if (_faulted || NextKind != kind || kind == "focus" && FocusAttempted || kind == "down" && DownAttempted || kind == "up" && UpAttempted)
                throw new InvalidOperationException("FLOW_UI_KEY_REPLAY_OR_CONTINUATION_FORBIDDEN");
            if (ticketId == FocusTicketId || ticketId == DownTicketId || ticketId == UpTicketId)
                throw new InvalidOperationException("FLOW_UI_KEY_DISTINCT_PHASE_TICKETS_REQUIRED");
            // Consume before a guard or synchronous callback can fail. A failed attempt never permits another edge.
            if (kind == "focus") { FocusAttempted = true; FocusTicketId = ticketId; }
            else if (kind == "down") { DownAttempted = true; DownTicketId = ticketId; }
            else { UpAttempted = true; UpTicketId = ticketId; }
        }
        public void FocusOnce(string ticketId, Action guard)
        {
            Begin("focus", ticketId, guard);
            try
            {
                Check(guard, false); _focus.Ensure(_target, guard); Check(guard, true); _completed++;
            }
            catch { _faulted = true; throw; }
        }
        public void DispatchOnce(string kind, string ticketId, Action guard)
        {
            if (kind != "down" && kind != "up") throw new ArgumentException("FLOW_UI_KEY_PHASE_KIND_INVALID");
            Begin(kind, ticketId, guard);
            bool down = kind == "down";
            EventBase dispatched = null;
            bool Exact(EventBase evt, KeyCode key, char character, EventModifiers modifiers) =>
                ReferenceEquals(evt, dispatched) && ReferenceEquals(evt.target, _target)
                && key == _key && character == '\0' && modifiers == EventModifiers.None;
            void RootDown(KeyDownEvent evt) { if (Exact(evt, evt.keyCode, evt.character, evt.modifiers)) DownRootReceipts++; }
            void TargetDown(KeyDownEvent evt) { if (Exact(evt, evt.keyCode, evt.character, evt.modifiers)) DownTargetReceipts++; }
            void RootUp(KeyUpEvent evt) { if (Exact(evt, evt.keyCode, evt.character, evt.modifiers)) UpRootReceipts++; }
            void TargetUp(KeyUpEvent evt) { if (Exact(evt, evt.keyCode, evt.character, evt.modifiers)) UpTargetReceipts++; }
            try
            {
                Check(guard, true);
                if (down) { _root.Root.RegisterCallback<KeyDownEvent>(RootDown, TrickleDown.TrickleDown); _target.RegisterCallback<KeyDownEvent>(TargetDown, TrickleDown.TrickleDown); }
                else { _root.Root.RegisterCallback<KeyUpEvent>(RootUp, TrickleDown.TrickleDown); _target.RegisterCallback<KeyUpEvent>(TargetUp, TrickleDown.TrickleDown); }
                Check(guard, true);
                SequenceUnverified = true; // This reports an incomplete UI event sequence, never physical keyboard state.
                if (down)
                {
                    using var evt = KeyDownEvent.GetPooled('\0', _key, EventModifiers.None); dispatched = evt; evt.target = _target; _panel.visualTree.SendEvent(evt);
                }
                else
                {
                    using var evt = KeyUpEvent.GetPooled('\0', _key, EventModifiers.None); dispatched = evt; evt.target = _target; _panel.visualTree.SendEvent(evt);
                }
                Check(guard, true);
                if ((down ? DownRootReceipts : UpRootReceipts) != 1 || (down ? DownTargetReceipts : UpTargetReceipts) != 1)
                    throw new InvalidOperationException("FLOW_UI_KEY_EXACT_EVENT_RECEIPT_MISSING_OR_AMBIGUOUS");
                _completed++;
            }
            catch { _faulted = true; throw; }
            finally
            {
                // Only unregister our own observers. No key-up, device reset, Host close or driver retry here.
                if (down) { _root.Root.UnregisterCallback<KeyDownEvent>(RootDown, TrickleDown.TrickleDown); _target.UnregisterCallback<KeyDownEvent>(TargetDown, TrickleDown.TrickleDown); }
                else { _root.Root.UnregisterCallback<KeyUpEvent>(RootUp, TrickleDown.TrickleDown); _target.UnregisterCallback<KeyUpEvent>(TargetUp, TrickleDown.TrickleDown); }
            }
        }
        public bool ObserveComplete(Action guard)
        {
            if (guard == null) throw new ArgumentNullException(nameof(guard));
            if (_faulted) return false;
            Check(guard, true);
            if (_completed != 3 || DownRootReceipts != 1 || DownTargetReceipts != 1 || UpRootReceipts != 1 || UpTargetReceipts != 1) return false;
            SequenceUnverified = false;
            return true;
        }
    }
}
