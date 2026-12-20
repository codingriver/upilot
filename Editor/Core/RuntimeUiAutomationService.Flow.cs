using System;

namespace CodingRiver.UPilot
{
    public static partial class RuntimeUiAutomationService
    {
        // A short native call scope only. No job, timer, queue, deferred dispatch or persisted state.
        [ThreadStatic] private static Action _committedPhaseContinuation;
        public static void CheckCommittedPhaseContinuation() => _committedPhaseContinuation?.Invoke();
        private static T InCommittedPhase<T>(Action checkOriginalOwner, Func<T> body)
        {
            if (checkOriginalOwner == null) throw new ArgumentNullException(nameof(checkOriginalOwner));
            if (_committedPhaseContinuation != null) throw new InvalidOperationException("RUNTIME_UI_PHASE_REENTRANT");
            checkOriginalOwner(); _committedPhaseContinuation = checkOriginalOwner;
            try { return body(); } finally { _committedPhaseContinuation = null; }
        }
        internal static RuntimeUiObservation FreezePhasedInput(RuntimeUiBinding binding,
            Action<RuntimeUiObservation> recordObservation = null, bool allowCanvasPending = false)
        {
            var before = ObserveActionTarget(binding);
            recordObservation?.Invoke(before);
            if (!allowCanvasPending || !before.CanvasFramePending) RequireInteractable(before);
            if (!(Adapter(binding.Backend) is IRuntimeUiInputAdapter))
                throw Error("RUNTIME_UI_NOT_TEXT_INPUT", "The exact backend has no event-based input capability.");
            if (!before.hasValue || before.valueType != "string" || !before.hasText)
                throw Error("RUNTIME_UI_NOT_TEXT_INPUT", "The exact original input has no observable text buffer.");
            return before;
        }
        private static void RequireFrozenInput(RuntimeUiBinding binding, string beforeValue)
        {
            var actual = FreezePhasedInput(binding);
            if (!string.Equals(actual.text ?? "", beforeValue, StringComparison.Ordinal))
                throw Error("RUNTIME_UI_INPUT_BASELINE_CHANGED", "The frozen original text buffer changed before dispatch.");
        }
        internal static void PreparePhasedInput(RuntimeUiBinding binding, string beforeValue, Action checkOriginalOwner) =>
            InCommittedPhase(checkOriginalOwner, () =>
            {
                RequireFrozenInput(binding, beforeValue); CheckCommittedPhaseContinuation();
                ((IRuntimeUiInputAdapter)Adapter(binding.Backend)).PrepareInput(binding);
                CheckCommittedPhaseContinuation(); return true;
            });
        internal static bool IsPhasedInputFocused(RuntimeUiBinding binding)
        { RequireBinding(binding); return ((IRuntimeUiInputAdapter)Adapter(binding.Backend)).IsInputFocused(binding); }
        internal static RuntimeUiInputSequence CreatePhasedInputSequence(RuntimeUiBinding binding, string before, string text, string mode)
        {
            if (Adapter(binding.Backend) is not IRuntimeUiInputEventAdapter adapter)
                throw Error("RUNTIME_UI_EVENT_PROGRESS_UNSUPPORTED", "The backend cannot retain exact input progress for bounded recovery.");
            return new RuntimeUiInputSequence(binding, before, text, mode, adapter.UsesKeyUpEvents);
        }
        internal static bool AwaitingInputFrame(RuntimeUiObservation current, RuntimeUiObservation baseline) =>
            current.InputPending && current.exists && current.enabled && current.hasText && current.hasValue &&
            current.text == baseline.text && current.value == baseline.value;

        internal static bool AwaitingAssignment(RuntimeUiObservation current, RuntimeUiObservation baseline, bool requireFocus) =>
            requireFocus ? AwaitingInputFrame(current, baseline) :
            current.CanvasFramePending && current.exists && current.enabled && current.hasText && current.hasValue &&
            current.text == baseline.text && current.value == baseline.value;

        // A null receipt is possible only before entering the setter. Never retry a dispatched write.
        internal static RuntimeUiActionReceipt TrySetPhasedText(RuntimeUiBinding binding, RuntimeUiObservation baseline,
            string expected, bool requireFocus, Action checkOriginalOwner, out RuntimeUiObservation observed,
            Action<RuntimeUiObservation> recordObservation = null, bool allowSetDeferral = false)
        {
            observed = InCommittedPhase(checkOriginalOwner, () =>
            {
                if (!(Adapter(binding.Backend) is IRuntimeUiTextSetter setter))
                    throw Error("RUNTIME_UI_SET_UNSUPPORTED", "The bound backend does not support whole-string input.");
                var current = ObserveActionTarget(binding);
                recordObservation?.Invoke(current);
                if (!current.exists) throw Error("RUNTIME_UI_TARGET_STALE", "The original UI control no longer exists.");
                if (!current.hasValue || current.valueType != "string" || !current.hasText)
                    throw Error("RUNTIME_UI_NOT_TEXT_INPUT", "The original field no longer has an observable text buffer.");
                if (current.text != baseline.text || current.value != baseline.value)
                    throw Error("RUNTIME_UI_INPUT_BASELINE_CHANGED", "The original text or committed value changed before assignment.");
                if ((requireFocus || allowSetDeferral) && AwaitingAssignment(current, baseline, requireFocus)) return null;
                RequireInteractable(current);
                if (requireFocus && !current.focused)
                    throw Error("RUNTIME_UI_FOCUS_UNVERIFIED", "The original receiver is not focused. No value was assigned.");
                CheckCommittedPhaseContinuation();
                setter.SetText(binding, expected);
                CheckCommittedPhaseContinuation();
                return Observe(binding) ?? throw Error("RUNTIME_UI_INPUT_VALUE_MISMATCH", "The assigned value could not be observed.");
            });
            return observed == null ? null :
                new RuntimeUiActionReceipt { dispatched = true, backend = binding.Backend, action = "setText" };
        }

        internal static RuntimeUiActionReceipt DispatchPhasedInput(RuntimeUiBinding binding, RuntimeUiInputSequence sequence,
            string expectedValue, Action checkOriginalOwner, out RuntimeUiObservation observed)
        {
            RuntimeUiObservation after = null;
            var receipt = InCommittedPhase(checkOriginalOwner, () =>
            {
                if (sequence == null || !ReferenceEquals(binding, sequence.Binding))
                    throw Error("RUNTIME_UI_INPUT_SEQUENCE_STALE", "The original input sequence is unavailable.");
                RequireFrozenInput(binding, sequence.Buffer);
                if (!IsPhasedInputFocused(binding)) throw Error("RUNTIME_UI_FOCUS_UNVERIFIED", "The original input is not focused.");
                var adapter = (IRuntimeUiInputEventAdapter)Adapter(binding.Backend);
                // Initial append and resumed input both require the known string
                // selection before any text event; rendered line-end is not proof.
                CheckCommittedPhaseContinuation(); adapter.RestoreInputSelection(binding, sequence.Cursor, sequence.Anchor);
                CheckCommittedPhaseContinuation(); RequireFrozenInput(binding, sequence.Buffer);
                while (sequence.Next < sequence.Edges.Count)
                {
                    CheckCommittedPhaseContinuation(); RequireFrozenInput(binding, sequence.Buffer);
                    if (!IsPhasedInputFocused(binding)) throw Error("RUNTIME_UI_FOCUS_UNVERIFIED", "The original input lost focus before its next event.");
                    var edge = sequence.Edges[sequence.Next];
                    adapter.DispatchInputEvent(binding, new UnityEngine.Event { type = edge.Type, keyCode = edge.Key,
                        character = edge.Character, modifiers = edge.Modifiers });
                    CheckCommittedPhaseContinuation(); after = Observe(binding);
                    if (!after.hasText || after.text != edge.After)
                    {
                        if (after.hasText && edge.Before != edge.After && after.text == edge.Before && !IsPhasedInputFocused(binding))
                            throw Error("RUNTIME_UI_FOCUS_UNVERIFIED", "A text edge is confirmed unapplied; only that edge may be replayed after recovery.");
                        throw Error("RUNTIME_UI_INPUT_VALUE_MISMATCH", "The original event's text effect is unverified; remaining input is stopped.");
                    }
                    sequence.Buffer = edge.After; sequence.Cursor = edge.Cursor; sequence.Anchor = edge.Anchor; sequence.Next++;
                    if (!IsPhasedInputFocused(binding)) throw Error("RUNTIME_UI_FOCUS_UNVERIFIED", "Focus changed after a verified input event; its receipt is retained.");
                }
                CheckCommittedPhaseContinuation(); after = Observe(binding);
                if (!after.hasText || !string.Equals(after.text, expectedValue, StringComparison.Ordinal))
                    throw Error("RUNTIME_UI_INPUT_VALUE_MISMATCH", "The dispatched native text does not match the frozen result; it will not be replayed.");
                return new RuntimeUiActionReceipt { dispatched = true, backend = binding.Backend, action = "input" };
            });
            observed = after; return receipt;
        }
        internal static RuntimeUiActionReceipt DispatchPhasedClick(RuntimeUiBinding binding, Action checkOriginalOwner,
            Action<RuntimeUiHitSample> deferBeforePointer) =>
            InCommittedPhase(checkOriginalOwner, () => Click(binding, deferBeforePointer));
    }
}
