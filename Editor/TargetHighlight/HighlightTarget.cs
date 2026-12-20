using System;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("UPilot.Editor.Tests")]
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("UPilot.RuntimeUI.PlayMode.Tests")]
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("UPilot.Flow.Editor")]
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("UPilot.Flow.Tools.Editor")]
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("UPilot.RuntimeUI.UGUI.Editor")]

namespace CodingRiver.UPilot.Highlighting
{
    /// <summary>A live view of an already located target. Window rectangles use client-area GUI points.</summary>
    public sealed class HighlightTarget
    {
        internal readonly EditorWindow Window;
        internal readonly VisualElement Layer;
        internal readonly string Label;
        internal readonly Func<Rect?> PanelBounds;
        private static readonly PropertyInfo WorldClip = typeof(VisualElement).GetProperty("worldClip",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        internal static Func<RectTransform, Canvas, Rect, Rect> ClipCanvas;

        private HighlightTarget(EditorWindow window, VisualElement layer, Func<Rect?> bounds, string label)
        {
            Window = window;
            Layer = layer;
            PanelBounds = bounds;
            Label = label ?? "";
        }

        internal static Rect Clip(Rect a, Rect b) => Rect.MinMaxRect(Mathf.Max(a.xMin, b.xMin),
            Mathf.Max(a.yMin, b.yMin), Mathf.Min(a.xMax, b.xMax), Mathf.Min(a.yMax, b.yMax));

        private static Rect? VisibleElement(VisualElement root, VisualElement element)
        {
            if (root?.panel == null || element?.panel != root.panel || element != root && !root.Contains(element)) return null;
            for (var node = element; node != null; node = node.parent)
                if (!node.visible || node.resolvedStyle.display == DisplayStyle.None || node.resolvedStyle.opacity <= 0) return null;
            if (WorldClip?.GetValue(element) is not Rect clip) return null;
            return Clip(element.worldBound, clip);
        }

        private static VisualElement WindowLayer(EditorWindow window) =>
            window ? window.rootVisualElement.parent ?? window.rootVisualElement.panel?.visualTree : null;

        public static HighlightTarget EditorElement(EditorWindow host, VisualElement element, string label)
        {
            var root = host ? host.rootVisualElement : null;
            return new HighlightTarget(host, WindowLayer(host), () => VisibleElement(root, element), label);
        }

        public static HighlightTarget WindowRect(EditorWindow host, Rect visibleRect, string label) =>
            WindowRect(host, () => visibleRect, label);

        public static HighlightTarget WindowRect(EditorWindow host, Func<Rect?> readVisibleRect, string label)
        {
            if (readVisibleRect == null) throw new ArgumentNullException(nameof(readVisibleRect));
            var root = host ? host.rootVisualElement : null;
            Rect? Bounds() => root?.panel != null && readVisibleRect() is Rect rect && rect.width > 0 && rect.height > 0
                ? Clip(root.LocalToWorld(rect), root.worldBound) : (Rect?)null;
            return new HighlightTarget(host, WindowLayer(host), Bounds, label);
        }

        public static HighlightTarget RuntimeElement(UIDocument document, VisualElement element, string label)
        {
            var panel = element?.panel;
            var settings = document ? document.panelSettings : null;
            var window = settings && !settings.targetTexture ? GameViewSurface.Find(settings.targetDisplay) : null;
            Rect? Bounds() => Application.isPlaying && document && document.isActiveAndEnabled && settings &&
                document.panelSettings == settings && !settings.targetTexture && element?.panel == panel &&
                GameViewSurface.Matches(window, settings.targetDisplay)
                    ? VisibleElement(document.rootVisualElement, element) : null;
            return new HighlightTarget(window, panel?.visualTree, Bounds, label);
        }

        public static HighlightTarget CanvasControl(RectTransform control, string label)
        {
            var canvas = control ? control.GetComponentInParent<Canvas>()?.rootCanvas : null;
            var window = canvas && canvas.targetDisplay == 0 ? GameViewSurface.Find(0) : null;
            var corners = new Vector3[4];
            Rect? Bounds()
            {
                if (!Application.isPlaying || !control || !canvas || !control.gameObject.activeInHierarchy ||
                    !canvas.isActiveAndEnabled || canvas.targetDisplay != 0 || !GameViewSurface.Matches(window, 0) ||
                    control.GetComponentInParent<Canvas>()?.rootCanvas != canvas) return null;
                var camera = canvas.renderMode == RenderMode.ScreenSpaceOverlay ? null : canvas.worldCamera;
                if (canvas.renderMode != RenderMode.ScreenSpaceOverlay && (!camera || !camera.isActiveAndEnabled || camera.targetTexture)) return null;
                control.GetWorldCorners(corners);
                var min = new Vector2(float.PositiveInfinity, float.PositiveInfinity);
                var max = new Vector2(float.NegativeInfinity, float.NegativeInfinity);
                foreach (var corner in corners)
                {
                    var point = camera ? camera.WorldToScreenPoint(corner) : corner;
                    if (camera && point.z <= 0) return null;
                    min = Vector2.Min(min, point);
                    max = Vector2.Max(max, point);
                }
                var pixels = Rect.MinMaxRect(min.x, min.y, max.x, max.y);
                if (ClipCanvas != null) pixels = ClipCanvas(control, canvas, pixels);
                return GameViewSurface.ToPanel(window, pixels);
            }
            return new HighlightTarget(window, WindowLayer(window), Bounds, label);
        }
    }

    internal static class GameViewSurface
    {
        private static readonly Type GameView = typeof(EditorWindow).Assembly.GetType("UnityEditor.GameView");
        private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private static readonly PropertyInfo DisplayIndex = GameView?.GetProperty("targetDisplay", Members);
        private static readonly PropertyInfo Image = GameView?.GetProperty("targetInView", Members);
        private static readonly PropertyInfo View = GameView?.GetProperty("viewInWindow", Members);
        private static readonly FieldInfo Parent = typeof(EditorWindow).GetField("m_Parent", Members);
        private static readonly PropertyInfo Selected = Parent?.FieldType.GetProperty("actualView", Members);

        internal static bool Visible(EditorWindow window)
        {
            if (!window || window.rootVisualElement.panel == null) return false;
            var host = Parent?.GetValue(window);
            return host != null && ReferenceEquals(Selected?.GetValue(host), window);
        }

        internal static bool Matches(EditorWindow window, int display) =>
            window && DisplayIndex?.GetValue(window) is int index && index == display;

        internal static EditorWindow Find(int display)
        {
            if (!Application.isPlaying || Application.isBatchMode || GameView == null) return null;
            foreach (var candidate in Resources.FindObjectsOfTypeAll(GameView))
                if (candidate is EditorWindow window && Matches(window, display) && Visible(window)) return window;
            return null;
        }

        internal static Rect? ToPanel(EditorWindow window, Rect pixels)
        {
            if (pixels.width <= 0 || pixels.height <= 0 || Screen.width <= 0 || Screen.height <= 0 ||
                Image?.GetValue(window) is not Rect image || View?.GetValue(window) is not Rect viewport) return null;
            image.position += viewport.position;
            var mapped = Rect.MinMaxRect(image.x + image.width * pixels.xMin / Screen.width,
                image.yMax - image.height * pixels.yMax / Screen.height,
                image.x + image.width * pixels.xMax / Screen.width, image.yMax - image.height * pixels.yMin / Screen.height);
            var visible = HighlightTarget.Clip(mapped, viewport);
            return visible.width > 0 && visible.height > 0 ? window.rootVisualElement.LocalToWorld(visible) : (Rect?)null;
        }
    }
}
