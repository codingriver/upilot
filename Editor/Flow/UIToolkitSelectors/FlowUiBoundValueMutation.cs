using System;
using System.Collections.Generic;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>One exact bound-field typed assignment followed by a separate explicit readback. Owns no scheduler or resource.</summary>
    public sealed class FlowUiBoundValueMutation
    {
        private readonly FlowUiBoundFieldBinding _field;
        private readonly FlowUiValueBinding _value;
        private bool _attempted, _faulted;
        public string PropertyPath => _field.PropertyPath;
        public bool Dispatched => _value.Dispatched;
        public bool ReadbackVerified { get; private set; }
        public bool MutationUnverified => Dispatched && !ReadbackVerified;
        private FlowUiBoundValueMutation(FlowUiBoundFieldBinding field, string value)
        {
            _field = field;
            _value = FlowUiValueBinding.Freeze(field.Target, "set_value", new Dictionary<string, string> { ["value"] = value });
        }
        public static FlowUiBoundValueMutation Freeze(FlowUiRootBinding root, VisualElement scope, string property, string value, string infer = null)
        {
            if (root == null || scope == null || value == null) throw new ArgumentNullException(root == null ? nameof(root) : scope == null ? nameof(scope) : nameof(value));
            return new FlowUiBoundValueMutation(FlowUiBoundFieldBinding.Freeze(root, scope, property, infer), value);
        }
        private void Check(Action originalOwner)
        {
            originalOwner(); _field.RequireOriginal();
            if (!ElementVisibilityEvaluator.IsVisible(_field.Target) || !_field.Target.enabledInHierarchy)
                throw new InvalidOperationException("FLOW_UI_BOUND_VALUE_TARGET_UNAVAILABLE");
        }
        public void ApplyOnce(Action originalOwner)
        {
            if (originalOwner == null) throw new ArgumentNullException(nameof(originalOwner));
            if (_attempted || _faulted) throw new InvalidOperationException("FLOW_UI_BOUND_VALUE_MUTATION_REPLAY_FORBIDDEN");
            _attempted = true; // Consume before admission/guards or synchronous ChangeEvent callbacks can fail.
            try { _value.ApplyOnce(() => Check(originalOwner)); }
            catch { _faulted = true; throw; }
        }
        public bool Readback(Action originalOwner)
        {
            if (originalOwner == null) throw new ArgumentNullException(nameof(originalOwner));
            if (_faulted || ReadbackVerified) throw new InvalidOperationException("FLOW_UI_BOUND_VALUE_MUTATION_CONTINUATION_FORBIDDEN");
            if (!Dispatched) throw new InvalidOperationException("FLOW_UI_BOUND_VALUE_SET_RECEIPT_REQUIRED");
            try
            {
                Check(originalOwner); bool matched = _value.MatchesExpected(); Check(originalOwner);
                ReadbackVerified = matched; if (!matched) _faulted = true;
                return matched;
            }
            catch { _faulted = true; throw; }
        }
    }
}
