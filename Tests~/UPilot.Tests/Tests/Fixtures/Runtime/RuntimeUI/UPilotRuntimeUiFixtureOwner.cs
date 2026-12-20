using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Acceptance
{
    /// <summary>Real player UI, carrying only the creating Step run's ownership.</summary>
    public sealed class UPilotRuntimeUiFixtureOwner : MonoBehaviour
    {
        public const string RootName = "UPilot Runtime UI Acceptance";
        public string OwnerRunId, Backend, Saved = "original";
        [Serializable] public sealed class GestureEvidence
        {
            public List<string> item = new(), slot = new();
            public string beforeReload, afterReload;
        }
        public GestureEvidence gestures;
        public int SaveClicks, NoEffectClicks;
        public Action<string> PrepareScenario;
        public bool InterruptNextInput;
        public int FocusLosses;
        public bool ConsumeFocusInterference(string value)
        {
            if (!InterruptNextInput || string.IsNullOrEmpty(value)) return false;
            InterruptNextInput = false; FocusLosses++; return true;
        }
        public UnityEngine.Object[] OwnedResources = Array.Empty<UnityEngine.Object>();
        public static readonly Dictionary<string, Func<string, UPilotRuntimeUiFixtureOwner>> Factories =
            new Dictionary<string, Func<string, UPilotRuntimeUiFixtureOwner>>(StringComparer.Ordinal)
            { { "uitoolkit", CreateToolkit }, { "gestures-toolkit", ToolkitGestureFixture.Create } };

        public static UPilotRuntimeUiFixtureOwner CreateToolkit(string runId)
            => CreateToolkit(runId, false);

        public static UPilotRuntimeUiFixtureOwner CreateToolkit(string runId, bool onScreen)
        {
            if (!Application.isPlaying) throw new InvalidOperationException("Runtime UI fixtures require PlayMode.");
            var theme = Resources.Load<ThemeStyleSheet>("UPilotRuntimeUiAcceptanceTheme");
            if (theme == null)
                throw new InvalidOperationException("The canonical runtime UI acceptance theme must be imported before creating its UIDocument.");
            var go = new GameObject(RootName);
            var owner = go.AddComponent<UPilotRuntimeUiFixtureOwner>();
            owner.OwnerRunId = runId; owner.Backend = "uitoolkit";
            var panel = ScriptableObject.CreateInstance<PanelSettings>();
            panel.themeStyleSheet = theme;
            panel.scaleMode = PanelScaleMode.ConstantPixelSize;
            owner.OwnedResources = new UnityEngine.Object[] { panel };
            if (!onScreen)
            {
                var texture = new RenderTexture(512, 384, 0);
                texture.Create();
                panel.targetTexture = texture;
                owner.OwnedResources = new UnityEngine.Object[] { panel, texture };
            }
            var document = go.AddComponent<UIDocument>(); document.panelSettings = panel;
            var root = document.rootVisualElement;
            root.style.width = 512; root.style.height = 384;
            BuildForm(owner, root);
            return owner;
        }

        internal static void BuildForm(UPilotRuntimeUiFixtureOwner owner, VisualElement root)
        {
            var input = new TextField { name = "input", value = "original" };
            var saved = new Label(owner.Saved) { name = "saved" };
            var save = new Button(() => { owner.SaveClicks++; owner.Saved = input.value; saved.text = owner.Saved; }) { name = "save", text = "Save" };
            var noEffect = new Button(() => owner.NoEffectClicks++) { name = "no-effect", text = "No effect" };
            Layout(input, 10); Layout(save, 70); Layout(noEffect, 130); Layout(saved, 190);
            root.Add(input); root.Add(save); root.Add(noEffect); root.Add(saved);
            input.RegisterValueChangedCallback(change => { if (owner.ConsumeFocusInterference(change.newValue)) save.Focus(); });
        }

        private static void Layout(VisualElement element, float top)
        { element.style.position = Position.Absolute; element.style.left = 10; element.style.top = top; element.style.width = 300; element.style.height = 40; }

        private void OnDestroy()
        {
            foreach (var resource in OwnedResources)
            {
                if (resource == null) continue;
                if (resource is RenderTexture texture) texture.Release();
                Destroy(resource);
            }
        }
    }
}
