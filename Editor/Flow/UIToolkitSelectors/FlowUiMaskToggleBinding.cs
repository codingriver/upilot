using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using UnityEditor.UIElements;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>One exact raw choice label or zero-based default bit address; no target access.</summary>
    public sealed class FlowUiMaskToggleRequest
    {
        public string Value { get; }
        public int? Index { get; }
        private FlowUiMaskToggleRequest(string value, int? index) { Value = value; Index = index; }
        public static FlowUiMaskToggleRequest Parse(string value, string index)
        {
            if ((value != null) == (index != null)) throw new FormatException("FLOW_UI_MASK_VALUE_OR_INDEX_REQUIRED");
            if (value != null)
            {
                if (string.IsNullOrWhiteSpace(value)) throw new FormatException("FLOW_UI_MASK_NONBLANK_VALUE_REQUIRED");
                return new FlowUiMaskToggleRequest(value, null);
            }
            if (!int.TryParse(index, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) || parsed < 0 || parsed > 30)
                throw new FormatException("FLOW_UI_MASK_INDEX_ZERO_TO_THIRTY_REQUIRED");
            return new FlowUiMaskToggleRequest(null, parsed);
        }
    }

    /// <summary>One exact MaskField semantic XOR and distinct readback; no popup, input, timer or owner.</summary>
    public sealed class FlowUiMaskToggleBinding
    {
        private readonly FlowUiRootBinding _root;
        private readonly MaskField _target;
        private readonly VisualElement _parent;
        private readonly IPanel _panel;
        private readonly List<string> _choices;
        private readonly string[] _snapshot;
        private readonly int _fullMask;
        private bool _attempted, _setterCompleted, _readbackAttempted, _faulted;
        public int Index { get; }
        public int BeforeValue { get; }
        public int RequestedXorValue { get; }
        public int ExpectedValue { get; }
        public bool Dispatched { get; private set; }
        public bool ReadbackVerified { get; private set; }
        public bool ContinuationFaulted => _faulted;
        public bool MutationUnverified => Dispatched && (!ReadbackVerified || _faulted);
        public static void RequireAuditedVersion()
        {
#if !UNITY_2022_3 && !UNITY_6000_3 && !UNITY_6000_4
            throw new NotSupportedException("FLOW_UI_MASK_UNITY_VERSION_NOT_AUDITED");
#endif
        }
        // Lazy metadata lookup is never needed by static Validate. The exact private field is read only.
        private static class FullMaskContract
        {
            internal static readonly FieldInfo Field = typeof(BaseMaskField<int>).GetField("m_FullChoiceMask",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        }
        private static int ReadFullMask(MaskField target)
        {
            var field = FullMaskContract.Field;
            if (field == null || field.DeclaringType != typeof(BaseMaskField<int>) || field.FieldType != typeof(int)
                || field.IsStatic || !field.IsPrivate)
                throw new NotSupportedException("FLOW_UI_MASK_FULL_MASK_CONTRACT_UNSUPPORTED");
            object value;
            try { value = field.GetValue(target); }
            catch (Exception error) { throw new InvalidOperationException("FLOW_UI_MASK_FULL_MASK_UNVERIFIABLE", error); }
            return value is int mask ? mask : throw new NotSupportedException("FLOW_UI_MASK_FULL_MASK_CONTRACT_UNSUPPORTED");
        }
        private FlowUiMaskToggleBinding(FlowUiRootBinding root, MaskField target, FlowUiMaskToggleRequest request)
        {
            _root = root; _target = target; _parent = target.parent; _panel = target.panel;
            RequireMode();
            _choices = target.choices;
            if (_choices == null || _choices.Count < 1 || _choices.Count > 31)
                throw new NotSupportedException("FLOW_UI_MASK_ONE_TO_THIRTY_ONE_CHOICES_REQUIRED");
            _snapshot = _choices.ToArray();
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var name in _snapshot)
            {
                if (string.IsNullOrWhiteSpace(name)) throw new NotSupportedException("FLOW_UI_MASK_NONBLANK_CHOICES_REQUIRED");
                if (!names.Add(name)) throw new InvalidOperationException("FLOW_UI_MASK_DUPLICATE_CHOICE_AMBIGUOUS");
            }
            _fullMask = (int)((1u << _snapshot.Length) - 1u);
            // choicesMasks=null alone is insufficient: Unity does not recompute this field on null assignment.
            if (ReadFullMask(target) != _fullMask) throw new NotSupportedException("FLOW_UI_MASK_DEFAULT_MAPPING_UNVERIFIED");
            BeforeValue = target.value;
            if (BeforeValue != -1 && (BeforeValue < 0 || BeforeValue >= _fullMask))
                throw new NotSupportedException("FLOW_UI_MASK_CANONICAL_BASELINE_REQUIRED");
            Index = request.Index ?? Array.IndexOf(_snapshot, request.Value);
            if (Index < 0 || Index >= _snapshot.Length) throw new InvalidOperationException("FLOW_UI_MASK_CHOICE_NOT_FOUND_OR_INDEX_OUT_OF_RANGE");
            RequestedXorValue = BeforeValue ^ (1 << Index);
            ExpectedValue = (RequestedXorValue & _fullMask) == _fullMask ? -1 : RequestedXorValue & _fullMask;
            RequireOriginal(true);
        }
        public static FlowUiMaskToggleBinding Freeze(FlowUiRootBinding root, VisualElement target, FlowUiMaskToggleRequest request)
        {
            RequireAuditedVersion();
            if (root == null || target == null || request == null)
                throw new ArgumentNullException(root == null ? nameof(root) : target == null ? nameof(target) : nameof(request));
            if (target.GetType() != typeof(MaskField)) throw new NotSupportedException("FLOW_UI_MASK_EXACT_MASK_FIELD_REQUIRED");
            root.RequireTarget(target);
            return new FlowUiMaskToggleBinding(root, (MaskField)target, request);
        }
        private void RequireMode()
        {
            if (_target.choicesMasks != null) throw new NotSupportedException("FLOW_UI_MASK_CUSTOM_MAPPING_UNSUPPORTED");
            if (_target.formatSelectedValueCallback != null || _target.formatListItemCallback != null)
                throw new NotSupportedException("FLOW_UI_MASK_FORMATTER_UNSUPPORTED");
            if (_target.showMixedValue) throw new NotSupportedException("FLOW_UI_MASK_MIXED_VALUE_UNSUPPORTED");
            if (!string.IsNullOrEmpty(_target.viewDataKey)) throw new NotSupportedException("FLOW_UI_MASK_VIEW_DATA_UNSUPPORTED");
        }
        private void RequireOriginal(bool baseline)
        {
            if (_faulted) throw new InvalidOperationException("FLOW_UI_MASK_CONTINUATION_FORBIDDEN");
            _root.RequireTarget(_target);
            if (!ReferenceEquals(_target.parent, _parent) || !ReferenceEquals(_target.panel, _panel)
                || !_target.enabledInHierarchy || !ElementVisibilityEvaluator.IsVisible(_target))
                throw new InvalidOperationException("FLOW_UI_MASK_ORIGINAL_TARGET_CHANGED");
            RequireMode();
            if (!ReferenceEquals(_target.choices, _choices) || _choices.Count != _snapshot.Length)
                throw new InvalidOperationException("FLOW_UI_MASK_CHOICES_CHANGED");
            for (int index = 0; index < _snapshot.Length; index++)
                if (!string.Equals(_choices[index], _snapshot[index], StringComparison.Ordinal))
                    throw new InvalidOperationException("FLOW_UI_MASK_CHOICES_CHANGED");
            if (ReadFullMask(_target) != _fullMask) throw new InvalidOperationException("FLOW_UI_MASK_DEFAULT_MAPPING_CHANGED");
            if (baseline && _target.value != BeforeValue) throw new InvalidOperationException("FLOW_UI_MASK_BASELINE_CHANGED");
        }
        /// <summary>Read-only ensure-selected no-op evidence. Never consumes or performs a toggle.</summary>
        public void VerifyUnchangedBaseline(Action originalOwner)
        {
            if (originalOwner == null) throw new ArgumentNullException(nameof(originalOwner));
            if (_attempted || _faulted) throw new InvalidOperationException("FLOW_UI_MASK_NOOP_AFTER_DISPATCH_FORBIDDEN");
            try
            {
                originalOwner(); RequireOriginal(true); FlowUiDispatcherGuard.RequireOpen(_target);
                originalOwner(); RequireOriginal(true);
            }
            catch { _faulted = true; throw; }
        }
        public void ApplyOnce(Action originalOwner)
        {
            if (originalOwner == null) throw new ArgumentNullException(nameof(originalOwner));
            if (_attempted || _faulted) { _faulted = true; throw new InvalidOperationException("FLOW_UI_MASK_REPLAY_FORBIDDEN"); }
            _attempted = true;
            try
            {
                originalOwner(); RequireOriginal(true); FlowUiDispatcherGuard.RequireOpen(_target);
                Dispatched = true; // Consumed before the only native setter enters callbacks.
                _target.value = RequestedXorValue; // Unity performs its real canonical Everything conversion.
                originalOwner(); RequireOriginal(false); FlowUiDispatcherGuard.RequireOpen(_target);
                _setterCompleted = true;
            }
            catch { _faulted = true; throw; }
        }
        public bool Readback(Action originalOwner)
        {
            if (originalOwner == null) throw new ArgumentNullException(nameof(originalOwner));
            if (_faulted || _readbackAttempted || ReadbackVerified)
            { _faulted = true; throw new InvalidOperationException("FLOW_UI_MASK_CONTINUATION_FORBIDDEN"); }
            if (!Dispatched)
            {
                if (_attempted) _faulted = true; // Reentry during the pre-dispatch owner guard is terminal.
                throw new InvalidOperationException("FLOW_UI_MASK_SET_RECEIPT_REQUIRED");
            }
            if (!_setterCompleted) { _faulted = true; throw new InvalidOperationException("FLOW_UI_MASK_SETTER_STILL_ACTIVE"); }
            _readbackAttempted = true;
            try
            {
                originalOwner(); RequireOriginal(false); FlowUiDispatcherGuard.RequireOpen(_target);
                int actual = _target.value;
                originalOwner(); RequireOriginal(false); FlowUiDispatcherGuard.RequireOpen(_target);
                ReadbackVerified = actual == ExpectedValue;
                if (!ReadbackVerified) _faulted = true;
                return ReadbackVerified;
            }
            catch { _faulted = true; throw; }
        }
    }
}
