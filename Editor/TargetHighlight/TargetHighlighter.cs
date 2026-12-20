using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Highlighting
{
    public enum HighlightStatus { WaitingForPaint, Showing, Completed, Skipped, Cancelled }
    public enum HighlightSkipReason { None, Disabled, Headless, NoDrawableTarget, PaintTimeout }

    public sealed class HighlightHandle : IDisposable
    {
        private readonly List<Marker> markers = new();
        private readonly double requestedAt = EditorApplication.timeSinceStartup;
        private readonly double holdSeconds = TargetHighlighter.HoldMilliseconds / 1000d;
        public HighlightStatus Status { get; private set; } = HighlightStatus.WaitingForPaint;
        public HighlightSkipReason SkipReason { get; private set; }
        public bool IsFinished => Status == HighlightStatus.Completed || Status == HighlightStatus.Skipped || Status == HighlightStatus.Cancelled;
        public int PaintedTargetCount { get; private set; }
        private bool paintTimedOut;

        internal HighlightHandle() { }

        internal void Attach(HighlightTarget target)
        {
            if (target == null || !GameViewSurface.Visible(target.Window) || target.Layer?.panel == null) return;
            var marker = new Marker(target, () => { PaintedTargetCount++; Status = HighlightStatus.Showing; });
            if (!marker.UpdateGeometry() || IsFinished) return;
            markers.Add(marker);
            target.Layer.Add(marker);
            target.Window.Repaint();
        }

        internal void Tick(double now)
        {
            if (IsFinished) return;
            for (int i = markers.Count - 1; i >= 0; i--)
            {
                var marker = markers[i];
                bool expired = marker.PaintedAt < 0 && now - requestedAt >= 0.5;
                paintTimedOut |= expired;
                bool keep = !expired && (marker.PaintedAt < 0 || now - marker.PaintedAt < holdSeconds) &&
                    marker.panel != null && marker.UpdateGeometry();
                // A caller-supplied rectangle provider can dispose this handle.
                if (IsFinished) return;
                if (keep) continue;
                marker.RemoveFromHierarchy();
                markers.RemoveAt(i);
            }
            if (markers.Count > 0) return;
            if (PaintedTargetCount > 0) Status = HighlightStatus.Completed;
            else Skip(paintTimedOut ? HighlightSkipReason.PaintTimeout : HighlightSkipReason.NoDrawableTarget);
        }

        internal void Skip(HighlightSkipReason reason) { SkipReason = reason; Status = HighlightStatus.Skipped; }

        public void Dispose()
        {
            if (IsFinished) return;
            Status = HighlightStatus.Cancelled;
            foreach (var marker in markers) marker.RemoveFromHierarchy();
            markers.Clear();
        }

        private sealed class Marker : VisualElement
        {
            private readonly HighlightTarget target;
            internal double PaintedAt { get; private set; } = -1;
            private Rect? previous;

            internal Marker(HighlightTarget target, Action painted)
            {
                this.target = target;
                pickingMode = PickingMode.Ignore;
                style.position = Position.Absolute;
                style.backgroundColor = new Color(1, .84f, 0, .20f);
                TargetHighlighter.StyleOutline(this);
                if (!string.IsNullOrEmpty(target.Label))
                {
                    var label = new Label(target.Label) { pickingMode = PickingMode.Ignore, enableRichText = false };
                    label.style.position = Position.Absolute;
                    label.style.backgroundColor = new Color(.60f, .22f, .02f, .96f);
                    label.style.color = Color.white;
                    // Editor host overlays sit outside the window's themed content subtree.
                    if (target.Layer.panel.contextType == ContextType.Editor)
                    {
                        var textStyle = target.Window.rootVisualElement.resolvedStyle;
                        label.style.unityFontDefinition = textStyle.unityFontDefinition;
                        label.style.unityFont = textStyle.unityFont ?? EditorGUIUtility.GetBuiltinSkin(EditorSkin.Inspector).font;
                    }
                    label.style.fontSize = 11;
                    label.style.whiteSpace = WhiteSpace.NoWrap;
                    label.style.paddingLeft = label.style.paddingRight = 3;
                    label.style.top = -1;
                    label.style.right = 0;
                    Add(label);
                }
                generateVisualContent += _ => {
                    if (PaintedAt >= 0 || parent == null || panel == null || layout.width <= 0 || layout.height <= 0) return;
                    PaintedAt = EditorApplication.timeSinceStartup;
                    painted();
                };
            }

            internal bool UpdateGeometry()
            {
                if (!GameViewSurface.Visible(target.Window) || target.Layer.panel == null ||
                    target.PanelBounds() is not Rect panelRect || !(panelRect.width > 0 && panelRect.height > 0)) return false;
                var rect = target.Layer.WorldToLocal(panelRect);
                if (previous == rect) return true;
                previous = rect;
                style.left = rect.x; style.top = rect.y;
                style.width = rect.width; style.height = rect.height;
                return true;
            }
        }
    }

    public static class TargetHighlighter
    {
        internal static void StyleOutline(VisualElement marker)
        {
            var style = marker.style;
            var orange = new Color(1, .65f, 0);
            style.borderLeftColor = style.borderRightColor = style.borderTopColor = style.borderBottomColor = orange;
            style.borderLeftWidth = style.borderRightWidth = style.borderTopWidth = style.borderBottomWidth = 2;
        }

        internal static Func<bool> ReadEnabled;
        internal static Func<int> ReadDuration;
        private static readonly List<HighlightHandle> Active = new();
        public static bool IsEnabled => ReadEnabled?.Invoke() ?? true;
        public static int HoldMilliseconds => ReadDuration?.Invoke() ?? 300;

        public static HighlightHandle Show(params HighlightTarget[] targets)
        {
            if (targets == null || targets.Length == 0) throw new ArgumentException("Supply at least one highlight target.", nameof(targets));
            var handle = new HighlightHandle();
            if (!IsEnabled) handle.Skip(HighlightSkipReason.Disabled);
            else if (Application.isBatchMode || AssetDatabase.IsAssetImportWorkerProcess()) handle.Skip(HighlightSkipReason.Headless);
            else
            {
                if (Active.Count == 0) EditorApplication.update += Update;
                Active.Add(handle);
                try
                {
                    foreach (var target in targets)
                    {
                        if (handle.IsFinished) break;
                        handle.Attach(target);
                    }
                    handle.Tick(EditorApplication.timeSinceStartup);
                }
                catch (Exception error) { handle.Dispose(); PackageDiagnostics.LogException("TargetHighlight", error); }
                if (handle.IsFinished) Forget(handle);
            }
            return handle;
        }

        private static void Forget(HighlightHandle handle)
        {
            Active.Remove(handle);
            if (Active.Count == 0) EditorApplication.update -= Update;
        }

        [InitializeOnLoadMethod]
        private static void BindLifetime()
        {
            AssemblyReloadEvents.beforeAssemblyReload += CancelAll;
            EditorApplication.quitting += CancelAll;
            EditorApplication.playModeStateChanged += _ => CancelAll();
        }

        internal static void CancelAll()
        {
            foreach (var handle in Active) handle.Dispose();
            Active.Clear();
            EditorApplication.update -= Update;
        }

        private static void Update()
        {
            double now = EditorApplication.timeSinceStartup;
            foreach (var handle in Active.ToArray())
            {
                try { handle.Tick(now); }
                catch (Exception error) { handle.Dispose(); PackageDiagnostics.LogException("TargetHighlight", error); }
                if (handle.IsFinished) Forget(handle);
            }
        }
    }
}
