using System.Collections.Generic;
using System;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace CodingRiver.UPilot.Acceptance
{
    public static class UPilotRuntimeUiTmpFixture
    {
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterAssembliesLoaded)]
        private static void Register() => UPilotRuntimeUiFixtureOwner.Factories["tmp"] = Create;
        public static UPilotRuntimeUiFixtureOwner Create(string runId)
        {
            if (TMP_Settings.instance == null || TMP_Settings.defaultFontAsset == null || TMP_Settings.defaultFontAsset.material == null)
                throw new InvalidOperationException("Import the installed TMP package's official Essential Resources and default font before runtime UI acceptance.");
            var font = TMP_Settings.defaultFontAsset; // Imported shared resources are observed, never destroyed by this run.
            var owner = UPilotRuntimeUiUguiFixture.CreateCanvas(runId, "tmp");
            var inputObject = UPilotRuntimeUiUguiFixture.Control(owner.transform, "input", 120, true);
            var input = inputObject.AddComponent<TMP_InputField>();
            var viewport = UPilotRuntimeUiUguiFixture.Control(inputObject.transform, "viewport", 0, false);
            UPilotRuntimeUiUguiFixture.Stretch((RectTransform)viewport.transform); viewport.AddComponent<RectMask2D>();
            var inputText = Text(viewport.transform, "text", "original", font);
            UPilotRuntimeUiUguiFixture.Stretch(inputText.rectTransform);
            input.textViewport = (RectTransform)viewport.transform; input.textComponent = inputText;
            input.targetGraphic = inputObject.GetComponent<Image>(); input.text = "original";
            var saved = Text(owner.transform, "saved", owner.Saved, font); UPilotRuntimeUiUguiFixture.Position(saved.rectTransform, -60);
            var save = UPilotRuntimeUiUguiFixture.Button(owner.transform, "save", "Save", 60, () => { owner.SaveClicks++; owner.Saved = input.text; saved.text = owner.Saved; });
            input.onValueChanged.AddListener(value => { if (owner.ConsumeFocusInterference(value)) UnityEngine.EventSystems.EventSystem.current.SetSelectedGameObject(save.gameObject); });
            UPilotRuntimeUiUguiFixture.Button(owner.transform, "no-effect", "No effect", 0, () => owner.NoEffectClicks++);
            var counter = Text(owner.transform, "changes", "0", font);
            UPilotRuntimeUiUguiFixture.Position(counter.rectTransform, 180);
            int changes = 0;
            input.onValueChanged.AddListener(_ => counter.text = (++changes).ToString());
            var receipt = Text(owner.transform, "receipt", RuntimeUiPages.Receipt(owner), font);
            UPilotRuntimeUiUguiFixture.Position(receipt.rectTransform, -115);
            save.onClick.AddListener(() => receipt.text = RuntimeUiPages.Receipt(owner));
            UPilotRuntimeUiUguiFixture.Button(owner.transform, "arm", "Interrupt focus", -170,
                () => owner.InterruptNextInput = true);
            return owner;
        }
        private static TextMeshProUGUI Text(Transform parent, string name, string value, TMP_FontAsset font)
        {
            var go = UPilotRuntimeUiUguiFixture.Control(parent, name, 0, false); var text = go.AddComponent<TextMeshProUGUI>();
            text.font = font; text.fontSize = 20; text.color = Color.white; text.text = value; text.raycastTarget = false;
            text.alignment = TextAlignmentOptions.MidlineLeft;
            return text;
        }
    }
}
