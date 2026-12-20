using UnityEditor;
using UnityEngine;
using TMPro;

namespace CodingRiver.UPilot
{
    [InitializeOnLoad]
    public sealed class RuntimeUiTmpAdapter : RuntimeUiUguiAdapterBase, IRuntimeUiTextSetter
    {
        static RuntimeUiTmpAdapter() => RuntimeUiAutomationService.RegisterAdapter(new RuntimeUiTmpAdapter());
        public void SetText(RuntimeUiBinding binding, string value)
        {
            Verify(binding);
            var control = binding.Control;
            if (!(control is TMP_InputField field))
                throw RuntimeUiAutomationService.Error("RUNTIME_UI_NOT_TEXT_INPUT", "The bound control must be a TMP_InputField.");
            if (field.readOnly) throw RuntimeUiAutomationService.Error("RUNTIME_UI_READ_ONLY", "The field is read-only.");
            RuntimeUiAutomationService.CheckCommittedPhaseContinuation();
            field.text = value;
        }

        public override string Backend => "tmp";
        protected override Component FindControl(GameObject owner)
        {
            var inputs = owner.GetComponents<TMP_InputField>();
            var texts = owner.GetComponents<TMP_Text>();
            if (inputs.Length > 1 || texts.Length > 1)
                throw RuntimeUiAutomationService.Error("RUNTIME_UI_COMPONENT_AMBIGUOUS", "The target has multiple TMP controls.");
            return inputs.Length == 1 ? (Component)inputs[0] : texts.Length == 1 ? texts[0] : FindSelectableOrGraphic(owner);
        }
        protected override IRuntimeUiTextInput TextInput(GameObject owner)
        { var field = owner.GetComponent<TMP_InputField>(); return field == null ? null : new TextInputEvents(field); }
        protected override void ReadValue(GameObject owner, RuntimeUiObservation observation)
        {
            var input = owner.GetComponent<TMP_InputField>();
            if (input != null) { observation.hasValue = observation.hasText = true; observation.value = observation.text = input.text; }
            else
            {
                var text = owner.GetComponent<TMP_Text>(); observation.hasText = text != null;
                observation.text = text?.text ?? "";
            }
        }
        private sealed class TextInputEvents : IRuntimeUiTextInput
        {
            private readonly TMP_InputField _field;
            internal TextInputEvents(TMP_InputField field) => _field = field;
            public bool ReadOnly => _field.readOnly;
            public bool Focused => _field.isFocused;
            public void ProcessEvent(Event input) => _field.ProcessEvent(input);
            public void RestoreSelection(int cursor, int anchor)
            {
                _field.selectionStringAnchorPosition = anchor; _field.selectionStringFocusPosition = cursor;
                if (_field.selectionStringAnchorPosition != anchor || _field.selectionStringFocusPosition != cursor)
                    throw RuntimeUiAutomationService.Error("RUNTIME_UI_SELECTION_UNVERIFIED", "The original TMP text selection could not be restored.");
            }
        }
    }
}
