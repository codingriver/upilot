// SPDX-License-Identifier: MIT
using System;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace CodingRiver.UPilot.Tests
{
    /// <summary>Current-domain, owned-object fixture for official reflection -> real MCP acceptance.</summary>
    public static class UPilotUiTraceAcceptanceFixture
    {
        private static GameObject root;
        private static Scene scene;
        private static Texture2D texture;
        private static Sprite first, second;
        private static string ownerId;
        private static int revision;
        internal static GameObject Root => root;
        internal static Sprite SecondSprite => second;

        [Serializable] private sealed class Result
        {
            public bool ok, cleaned, tracerEnabled;
            public string fixtureId, rootInstanceId, rectInstanceId, canvasGroupInstanceId, imageInstanceId;
            public int revision;
            public float alpha;
            public Vector2 sizeDelta;
            public UPilotUiTraceCapability[] capabilities;
        }

        public static string Create()
        {
            RequireMain();
            if (root != null || scene.IsValid()) throw new InvalidOperationException("UI acceptance fixture already exists; inspect/clean the original fixture.");
            if (EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isCompiling || EditorApplication.isUpdating)
                throw new InvalidOperationException("UI acceptance fixture requires stable EditMode.");
            ownerId = Guid.NewGuid().ToString("N"); revision = 0;
            try
            {
                scene = EditorSceneManager.NewPreviewScene();
                root = new GameObject("UPilot UI acceptance " + ownerId, typeof(RectTransform), typeof(Canvas), typeof(CanvasGroup));
                SceneManager.MoveGameObjectToScene(root, scene);
                root.GetComponent<Canvas>().renderMode = RenderMode.WorldSpace;
                ((RectTransform)root.transform).sizeDelta = new Vector2(100, 60);
                texture = new Texture2D(8, 8, TextureFormat.RGBA32, false);
                first = Sprite.Create(texture, new Rect(0, 0, 4, 8), Vector2.one * .5f);
                second = Sprite.Create(texture, new Rect(4, 0, 4, 8), Vector2.one * .5f);
                var image = OptionalType("UnityEngine.UI.Image");
                if (image != null) image.GetProperty("sprite").SetValue(root.AddComponent(image), first);
                var layout = OptionalType("UnityEngine.UI.LayoutElement");
                if (layout != null) root.AddComponent(layout);
                return Inspect();
            }
            catch
            {
                try { ReleaseOwned(); }
                catch (Exception cleanup) { Debug.LogException(new InvalidOperationException("UI acceptance fixture cleanup failed; the original creation failure is preserved.", cleanup)); }
                throw;
            }
        }

        public static string Change()
        {
            RequireOwned(); revision++;
            root.GetComponent<CanvasGroup>().alpha = revision % 2 == 0 ? .75f : .25f;
            ((RectTransform)root.transform).sizeDelta = new Vector2(100 + revision * 7, 60 + revision * 3);
            var image = OptionalType("UnityEngine.UI.Image");
            if (image != null && root.GetComponent(image) is Component component)
            {
                image.GetProperty("sprite").SetValue(component, revision % 2 == 0 ? first : second);
                image.GetProperty("color").SetValue(component, revision % 2 == 0 ? Color.white : Color.magenta);
            }
            return Inspect();
        }

        public static string Inspect()
        {
            RequireOwned(); var image = OptionalType("UnityEngine.UI.Image");
            return JsonUtility.ToJson(new Result { ok = true, fixtureId = ownerId, revision = revision,
                rootInstanceId = UPilotEntityIds.ToWireId(root).ToString(), rectInstanceId = UPilotEntityIds.ToWireId(root.transform).ToString(),
                canvasGroupInstanceId = UPilotEntityIds.ToWireId(root.GetComponent<CanvasGroup>()).ToString(),
                imageInstanceId = image == null ? "" : UPilotEntityIds.ToWireId(root.GetComponent(image)).ToString(),
                alpha = root.GetComponent<CanvasGroup>().alpha, sizeDelta = ((RectTransform)root.transform).sizeDelta,
                tracerEnabled = UPilotTracerSettings.instance.masterEnabled, capabilities = UPilotUiTraceCatalog.Describe() });
        }

        public static string Cleanup()
        {
            RequireMain();
            if (root != null)
                foreach (var diagnostic in new UPilotMonoHookController().GetUiDiagnostics())
                    if ((diagnostic.state == "capturing" || diagnostic.state == "installing" || diagnostic.retainedHandleCount > 0) &&
                        diagnostic.effectiveRequest.targetInstanceIds.Any(IsOwnedTarget))
                        throw new InvalidOperationException("Stop the original diagnostic and verify release before fixture cleanup: " + diagnostic.diagnosticSessionId);
            string id = ownerId; ReleaseOwned();
            return JsonUtility.ToJson(new Result { ok = true, cleaned = root == null && !scene.IsValid() && texture == null && first == null && second == null, fixtureId = id });
        }

        private static bool IsOwnedTarget(ulong id)
        {
            var value = UPilotEntityIds.ObjectFromWireId(id);
            var go = value as GameObject ?? (value as Component)?.gameObject;
            return go != null && root != null && (go == root || go.transform.IsChildOf(root.transform));
        }

        private static void RequireMain()
        {
            if (!UPilotTraceRuntime.IsMainThread) throw new InvalidOperationException("UI acceptance fixture requires the Editor main thread.");
        }
        private static void RequireOwned()
        {
            RequireMain();
            if (root == null || !scene.IsValid() || !scene.isLoaded || root.scene != scene)
                throw new InvalidOperationException("UI acceptance fixture is unavailable in this domain; no object is reconstructed.");
        }
        private static void ReleaseOwned()
        {
            if (root != null) { Object.DestroyImmediate(root); root = null; }
            if (scene.IsValid()) { EditorSceneManager.ClosePreviewScene(scene); scene = default; }
            if (first != null) { Object.DestroyImmediate(first); first = null; }
            if (second != null) { Object.DestroyImmediate(second); second = null; }
            if (texture != null) { Object.DestroyImmediate(texture); texture = null; }
            ownerId = null;
        }
        internal static Type OptionalType(string name) => AppDomain.CurrentDomain.GetAssemblies()
            .Select(assembly => assembly.GetType(name, false)).FirstOrDefault(type => type != null);
    }
}
