using System;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>A single targeted UI Toolkit command dispatch. Delivery is not a business outcome assertion.</summary>
    public sealed class FlowUiCommandBinding
    {
        private readonly VisualElement _target;
        private readonly IPanel _panel;
        private readonly string _command;
        private readonly bool _validate;
        private readonly FlowUiFocusRecovery _focus;
        public int FocusRecoveryAttempts => _focus.RecoveryAttempts;
        private bool _focusAttempted, _focusObserved;
        public bool Dispatched { get; private set; }
        public bool Delivered { get; private set; }
        public bool PropagationStopped { get; private set; }
        public string NextKind => !_focusObserved ? "focus" : !Dispatched ? "send" : "observe";
        public FlowUiCommandBinding(VisualElement target, string command, bool validate)
        {
            FlowUiSelector.RequireAuditedFocusTarget(target);
            if (string.IsNullOrWhiteSpace(command)) throw new ArgumentException("FLOW_UI_COMMAND_NAME_REQUIRED");
            _panel = target.panel;
            if (_panel == null) throw new InvalidOperationException("FLOW_UI_COMMAND_TARGET_NOT_ATTACHED");
            if (_panel.contextType != ContextType.Editor) throw new NotSupportedException("FLOW_UI_COMMAND_EDITOR_PANEL_REQUIRED");
            _target = target; _command = command; _validate = validate;
            _focus = new FlowUiFocusRecovery(new FlowUiRootBinding(target));
        }
        private void RequireTarget()
        {
            if (!ReferenceEquals(_target.panel, _panel) || !ElementVisibilityEvaluator.IsVisible(_target) || !_target.enabledInHierarchy)
                throw new InvalidOperationException("FLOW_UI_COMMAND_ORIGINAL_TARGET_CHANGED");
        }
        public void FocusOnce(Action guard)
        {
            if (guard == null) throw new ArgumentNullException(nameof(guard));
            if (_focusAttempted) throw new InvalidOperationException("FLOW_UI_COMMAND_FOCUS_REPLAY_FORBIDDEN");
            guard(); RequireTarget(); FlowUiDispatcherGuard.RequireOpen(_target); _focusAttempted = true;
            _focus.Ensure(_target, guard);
            guard(); RequireTarget(); FlowUiDispatcherGuard.RequireOpen(_target); _focusObserved = true;
        }
        public void SendOnce(Action guard)
        {
            if (guard == null) throw new ArgumentNullException(nameof(guard));
            if (!_focusObserved || Dispatched) throw new InvalidOperationException("FLOW_UI_COMMAND_REPLAY_FORBIDDEN");
            guard(); RequireTarget(); FlowUiDispatcherGuard.RequireOpen(_target);
            _focus.Ensure(_target, guard);
            int receipts = 0; EventBase dispatched = null;
            void Execute(ExecuteCommandEvent evt) { if (ReferenceEquals(evt, dispatched) && ReferenceEquals(evt.target, _target)) receipts++; }
            void Validate(ValidateCommandEvent evt) { if (ReferenceEquals(evt, dispatched) && ReferenceEquals(evt.target, _target)) receipts++; }
            if (_validate) _target.RegisterCallback<ValidateCommandEvent>(Validate, TrickleDown.TrickleDown);
            else _target.RegisterCallback<ExecuteCommandEvent>(Execute, TrickleDown.TrickleDown);
            try
            {
                guard(); RequireTarget(); FlowUiDispatcherGuard.RequireOpen(_target); Dispatched = true; // A consumed command or callback failure never grants permission to send again.
                if (_validate)
                {
                    using var evt = ValidateCommandEvent.GetPooled(_command); dispatched = evt; evt.target = _target; _panel.visualTree.SendEvent(evt);
                    PropagationStopped = evt.isPropagationStopped;
                }
                else
                {
                    using var evt = ExecuteCommandEvent.GetPooled(_command); dispatched = evt; evt.target = _target; _panel.visualTree.SendEvent(evt);
                    PropagationStopped = evt.isPropagationStopped;
                }
                guard(); RequireTarget(); FlowUiDispatcherGuard.RequireOpen(_target);
                if (receipts != 1) throw new InvalidOperationException("FLOW_UI_COMMAND_TARGET_RECEIPT_MISSING_OR_AMBIGUOUS");
                Delivered = true;
            }
            finally
            {
                if (_validate) _target.UnregisterCallback<ValidateCommandEvent>(Validate, TrickleDown.TrickleDown);
                else _target.UnregisterCallback<ExecuteCommandEvent>(Execute, TrickleDown.TrickleDown);
            }
        }
        public bool ObserveDelivered()
        {
            RequireTarget();
            return _focusObserved && Dispatched && Delivered;
        }
    }
}
