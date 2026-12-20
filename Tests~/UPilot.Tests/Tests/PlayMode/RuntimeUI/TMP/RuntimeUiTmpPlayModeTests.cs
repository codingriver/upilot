#if UNITY_EDITOR
using TMPro;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.UI;

namespace CodingRiver.UPilot.Tests
{
    public sealed class RuntimeUiTmpPlayModeTests : RuntimeUiCanvasPlayModeFixture
    {
        protected override string Backend => "tmp";
        protected override void SetLengthLimit(int limit) => InputObject.GetComponent<TMP_InputField>().characterLimit = limit;
        protected override void SetAlphanumericValidation() => InputObject.GetComponent<TMP_InputField>().characterValidation = TMP_InputField.CharacterValidation.Alphanumeric;
        protected override void CreateInputs()
        {
            Assert.That(TMP_Settings.instance, Is.Not.Null, "Import the installed TMP package's official Essential Resources in the test project.");
            var font = TMP_Settings.defaultFontAsset;
            Assert.That(font, Is.Not.Null, "TMP Essential Resources must provide a real default font asset.");
            Assert.That(font.material, Is.Not.Null, "The shared TMP default font must have its imported material/shader.");
            var input = CreateInput("input", 120, "original", font); var other = CreateInput("other", 60, "other-original", font);
            InputObject = input.gameObject; OtherObject = other.gameObject; InputComponent = input;
            ReadInput = () => input.text; ReadOther = () => other.text;
            OnInputChanged = callback => input.onValueChanged.AddListener(value => callback(value));
        }
        private TMP_InputField CreateInput(string name, float y, string value, TMP_FontAsset font)
        {
            var go = Control(name, y); var image = go.AddComponent<Image>(); var input = go.AddComponent<TMP_InputField>();
            var viewport = Control("viewport", 0, go.transform); Stretch((RectTransform)viewport.transform); viewport.AddComponent<RectMask2D>();
            var textObject = Control("text", 0, viewport.transform); var text = textObject.AddComponent<TextMeshProUGUI>();
            text.font = font; text.fontSize = 20; text.color = Color.black; text.raycastTarget = false; Stretch(text.rectTransform);
            input.textComponent = text; input.textViewport = (RectTransform)viewport.transform; input.targetGraphic = image; input.text = value; return input;
        }
    }
}
#endif
