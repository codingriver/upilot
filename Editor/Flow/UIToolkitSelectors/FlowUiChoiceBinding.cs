using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Pure legacy select_option address. A value is a raw choice, not formatted menu text.</summary>
    public sealed class FlowUiChoiceRequest
    {
        public string Value { get; }
        public int? Index { get; }
        private FlowUiChoiceRequest(string value, int? index) { Value = value; Index = index; }
        public static FlowUiChoiceRequest Parse(string value, string index)
        {
            if ((value != null) == (index != null)) throw new FormatException("FLOW_UI_CHOICE_VALUE_OR_INDEX_REQUIRED");
            if (value != null)
            {
                if (string.IsNullOrWhiteSpace(value)) throw new FormatException("FLOW_UI_CHOICE_NONBLANK_VALUE_REQUIRED");
                return new FlowUiChoiceRequest(value, null);
            }
            if (!int.TryParse(index, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) || parsed < 0)
                throw new FormatException("FLOW_UI_CHOICE_NONNEGATIVE_INDEX_REQUIRED");
            return new FlowUiChoiceRequest(null, parsed);
        }
    }

    /// <summary>One exact DropdownField semantic replacement. Owns no popup, input, resource, timer or executor.</summary>
    public sealed class FlowUiChoiceBinding
    {
        private const int MaximumChoices = 4096;
        private readonly FlowUiRootBinding _root;
        private readonly DropdownField _target;
        private readonly VisualElement _parent;
        private readonly IPanel _panel;
        private readonly List<string> _choices;
        private readonly string[] _snapshot;
        private readonly string _before, _expected;
        private bool _attempted, _faulted;
        public bool Dispatched { get; private set; }
        public bool ReadbackVerified { get; private set; }
        public bool MutationUnverified => Dispatched && !ReadbackVerified;
        public int BeforeIndex { get; }
        public int ExpectedIndex { get; }
        public bool ExpectedValueChange => !string.Equals(_before, _expected, StringComparison.Ordinal);
        public static void RequireAuditedVersion()
        {
#if !UNITY_2022_3 && !UNITY_6000_3 && !UNITY_6000_4
            throw new NotSupportedException("FLOW_UI_CHOICE_UNITY_VERSION_NOT_AUDITED");
#endif
        }
        private FlowUiChoiceBinding(FlowUiRootBinding root, DropdownField target, FlowUiChoiceRequest request)
        {
            _root = root; _target = target; _parent = target.parent; _panel = target.panel;
            RequireMode();
            _choices = target.choices;
            if (_choices == null || _choices.Count == 0 || _choices.Count > MaximumChoices)
                throw new NotSupportedException("FLOW_UI_CHOICE_LIST_NOT_SUPPORTED");
            _snapshot = _choices.ToArray();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string item in _snapshot)
            {
                if (item == null) throw new NotSupportedException("FLOW_UI_CHOICE_NULL_OPTION_UNSUPPORTED");
                if (!seen.Add(item)) throw new InvalidOperationException("FLOW_UI_CHOICE_DUPLICATE_OPTION_AMBIGUOUS");
            }
            _before = target.value; BeforeIndex = target.index;
            if (BeforeIndex != Array.IndexOf(_snapshot, _before))
                throw new InvalidOperationException("FLOW_UI_CHOICE_INITIAL_INDEX_VALUE_MISMATCH");
            ExpectedIndex = request.Index ?? Array.IndexOf(_snapshot, request.Value);
            if (ExpectedIndex < 0 || ExpectedIndex >= _snapshot.Length)
                throw new InvalidOperationException("FLOW_UI_CHOICE_OPTION_NOT_FOUND_OR_INDEX_OUT_OF_RANGE");
            _expected = _snapshot[ExpectedIndex];
            RequireOriginal(true);
        }
        public static FlowUiChoiceBinding Freeze(FlowUiRootBinding root, VisualElement target, FlowUiChoiceRequest request)
        {
            RequireAuditedVersion();
            if (root == null || target == null || request == null)
                throw new ArgumentNullException(root == null ? nameof(root) : target == null ? nameof(target) : nameof(request));
            // Exact type check precedes virtual value/choices/format getter access.
            if (target.GetType() != typeof(DropdownField)) throw new NotSupportedException("FLOW_UI_CHOICE_EXACT_DROPDOWN_REQUIRED");
            root.RequireTarget(target);
            return new FlowUiChoiceBinding(root, (DropdownField)target, request);
        }
        private void RequireMode()
        {
            if (_target.formatSelectedValueCallback != null || _target.formatListItemCallback != null)
                throw new NotSupportedException("FLOW_UI_CHOICE_FORMATTER_UNSUPPORTED");
            if (_target.showMixedValue) throw new NotSupportedException("FLOW_UI_CHOICE_MIXED_VALUE_UNSUPPORTED");
        }
        private void RequireOriginal(bool baseline)
        {
            _root.RequireTarget(_target);
            if (!ReferenceEquals(_target.parent, _parent) || !ReferenceEquals(_target.panel, _panel)
                || !_target.enabledInHierarchy || !ElementVisibilityEvaluator.IsVisible(_target))
                throw new InvalidOperationException("FLOW_UI_CHOICE_ORIGINAL_TARGET_CHANGED");
            RequireMode();
            if (!ReferenceEquals(_target.choices, _choices) || _choices.Count != _snapshot.Length)
                throw new InvalidOperationException("FLOW_UI_CHOICE_LIST_CHANGED");
            for (int index = 0; index < _snapshot.Length; index++)
                if (!string.Equals(_choices[index], _snapshot[index], StringComparison.Ordinal))
                    throw new InvalidOperationException("FLOW_UI_CHOICE_LIST_CHANGED");
            if (baseline && (!string.Equals(_target.value, _before, StringComparison.Ordinal) || _target.index != BeforeIndex))
                throw new InvalidOperationException("FLOW_UI_CHOICE_BASELINE_CHANGED");
        }
        public void ApplyOnce(Action checkOriginalOwner)
        {
            if (checkOriginalOwner == null) throw new ArgumentNullException(nameof(checkOriginalOwner));
            if (_attempted || _faulted) throw new InvalidOperationException("FLOW_UI_CHOICE_REPLAY_FORBIDDEN");
            _attempted = true; // Consume before owner/field guards, including synchronous reentry from a guard.
            try
            {
                checkOriginalOwner(); RequireOriginal(true); FlowUiDispatcherGuard.RequireOpen(_target);
                Dispatched = true; // Consume before a builtin setter invokes formatting/validation/ChangeEvent callbacks.
                _target.value = _expected;
                checkOriginalOwner(); RequireOriginal(false); FlowUiDispatcherGuard.RequireOpen(_target);
            }
            catch { _faulted = true; throw; }
        }
        public bool Readback(Action checkOriginalOwner)
        {
            if (checkOriginalOwner == null) throw new ArgumentNullException(nameof(checkOriginalOwner));
            if (_faulted || ReadbackVerified) throw new InvalidOperationException("FLOW_UI_CHOICE_CONTINUATION_FORBIDDEN");
            if (!Dispatched) throw new InvalidOperationException("FLOW_UI_CHOICE_SUCCESSFUL_SET_RECEIPT_REQUIRED");
            try
            {
                checkOriginalOwner(); RequireOriginal(false);
                bool matched = string.Equals(_target.value, _expected, StringComparison.Ordinal) && _target.index == ExpectedIndex;
                checkOriginalOwner(); RequireOriginal(false);
                ReadbackVerified = matched; if (!matched) _faulted = true;
                return matched;
            }
            catch { _faulted = true; throw; }
        }
    }
}
