using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;

namespace CodingRiver.UPilot
{
    // Exact Unity Editor input only. No Flow, MCP routing, project types, window creation or OS injection.
    internal sealed class UPilotEditorDragGesture : IDisposable
    {
        internal sealed class End
        {
            internal EditorWindow Window;
            internal VisualElement Root, Region, Hit;
            internal IMGUIContainer Imgui;
            internal Vector2 Point, PanelPoint;
            internal static End Bind(EditorWindow w, string element, Vector2? point)
            {
                if (!w || w.rootVisualElement.panel == null)
                    throw new InvalidOperationException("FLOW_DROP_WINDOW_MISSING");
                var root = w.rootVisualElement;
                VisualElement region = root;
                if (element != null)
                {
                    var all = root.Query<VisualElement>(name: element).ToList();
                    if (all.Count != 1)
                        throw new InvalidOperationException("FLOW_DROP_REGION_AMBIGUOUS");
                    region = all[0];
                }
                var p = point.HasValue ? root.LocalToWorld(point.Value) : region.worldBound.center;
                if (!root.worldBound.Contains(p) || !region.worldBound.Contains(p))
                    throw new InvalidOperationException("FLOW_DROP_POINT_OUTSIDE");
                var hit = root.panel.Pick(p);
                if (hit == null || !region.Contains(hit) && region != hit || !hit.enabledInHierarchy)
                    throw new InvalidOperationException("FLOW_DROP_REGION_NOT_HIT");
                var img = hit as IMGUIContainer ?? hit.GetFirstAncestorOfType<IMGUIContainer>();
                return new End { Window = w,
                                 Root = root,
                                 Region = region,
                                 Hit = hit,
                                 Imgui = img,
                                 PanelPoint = p,
                                 Point = root.WorldToLocal(p) };
            }
            internal void Check()
            {
                if (!Window || !ReferenceEquals(Window.rootVisualElement, Root) || Root.panel == null ||
                    Hit.panel != Root.panel || Region.panel != Root.panel ||
                    !ReferenceEquals(Root.panel.Pick(PanelPoint), Hit))
                    throw new InvalidOperationException("FLOW_DROP_ENDPOINT_CHANGED");
            }
        }
        internal static Object[] ResolvePayload(string[] paths, ulong[] ids)
        {
            return paths != null ? paths.Select(AssetDatabase.LoadMainAssetAtPath).ToArray()
                                 : ids.Select(id => (Object)UPilotEntityIds.GameObjectFromWireId(id)).ToArray();
        }
        // Unity's public empty paths setter may retain native OS path entries (2022 / 6000).
        // Call the version-checked native cleanup only for the exact observed payload of this gesture.
        private static readonly MethodInfo NativeCleanup =
            typeof(DragAndDrop)
                .GetMethod("Cleanup", BindingFlags.NonPublic | BindingFlags.Static, null, Type.EmptyTypes, null);
        // Unity has no public enumeration of generic drag entries. Fail closed on an unknown editor shape.
        // Read only the presence of foreign entries; native cleanup must never remove another caller's data.
        private static readonly FieldInfo GenericData = typeof(DragAndDrop).GetField("s_GenericData",
            BindingFlags.NonPublic | BindingFlags.Static);
        private static bool HasForeignData()
        {
            if (GenericData == null || !typeof(IDictionary).IsAssignableFrom(GenericData.FieldType))
                throw new InvalidOperationException("FLOW_DROP_OWNERSHIP_UNVERIFIED");
            if (!(GenericData.GetValue(null) is IDictionary table)) return false;
            foreach (DictionaryEntry entry in table)
                if (!Equals(entry.Key, OwnerKey) && entry.Value != null) return true;
            return false;
        }
        internal static void Send(EditorWindow window, Event evt) => window.SendEvent(evt);
        private const string OwnerKey = "io.github.codingriver.upilot.editor-drag-owner";
        private static UPilotEditorDragGesture active;
        private readonly End from, to;
        private readonly string[] paths;
        private readonly Object[] objects;
        private readonly Action guard;
        private readonly Action<string> checkpoint;
        private string[] nativePaths = Array.Empty<string>();
        private readonly object owner = new object();
        private bool down, ownsPayload, started, disposed;
        internal int Updates { get; private set; }
        internal int Performs { get; private set; }
        internal string Mode { get; private set; } = "None";
        internal string Edge { get; private set; } = "prepared";
        internal UPilotEditorDragGesture(End from, End to, string[] paths, Object[] objects, Action guard,
                                         Action<string> checkpoint)
        {
            this.from = from;
            this.to = to;
            this.paths = paths ?? Array.Empty<string>();
            this.objects = objects;
            this.guard = guard;
            this.checkpoint = checkpoint;
            if (from.Window == to.Window)
                throw new InvalidOperationException("FLOW_DROP_DIFFERENT_WINDOWS_REQUIRED");
            if (active != null || HasForeignData() || DragAndDrop.activeControlID != 0 || DragAndDrop.GetGenericData(OwnerKey) != null ||
                DragAndDrop.objectReferences.Length != 0 || DragAndDrop.paths.Length != 0)
                throw new InvalidOperationException("FLOW_DROP_ALREADY_ACTIVE");
            if (objects.Any(x => !x) || objects.Distinct().Count() != objects.Length)
                throw new InvalidOperationException("FLOW_DROP_PAYLOAD_INVALID");
            active = this;
        }
        private void Record(string edge)
        {
            Edge = edge;
            checkpoint(edge);
        }
        private bool SamePayload() => objects.All(x => x) && DragAndDrop.objectReferences.SequenceEqual(objects);
        private void CheckPayload()
        {
            if (!ownsPayload || HasForeignData() || !SamePayload() || !DragAndDrop.paths.SequenceEqual(nativePaths) ||
                !ReferenceEquals(DragAndDrop.GetGenericData(OwnerKey), owner))
                throw new InvalidOperationException("FLOW_DROP_PAYLOAD_CHANGED");
        }
        private static Event Native(End e, EventType type,
                                    Vector2? at = null) => new Event { type = type, mousePosition = at ?? e.Point,
                                                                       button = 0 };
        private void BeginAtSource(Event current)
        {
            if (started)
                return;
            guard();
            if (HasForeignData()) throw new InvalidOperationException("FLOW_DROP_FOREIGN_PAYLOAD");
            if (DragAndDrop.objectReferences.Length != 0 || DragAndDrop.paths.Length != 0)
            {
                if (!SamePayload())
                    throw new InvalidOperationException("FLOW_DROP_FOREIGN_PAYLOAD");
                DragAndDrop.SetGenericData(OwnerKey, owner);
                ownsPayload = started = true;
                nativePaths = DragAndDrop.paths;
                return;
            }
            if (current == null || current.rawType != EventType.MouseDrag && current.rawType != EventType.MouseDown)
                return;
            DragAndDrop.PrepareStartDrag();
            DragAndDrop.SetGenericData(OwnerKey, owner);
            ownsPayload = true;
            // The Editor-local transport deliberately does not enter the OS DoDragDrop loop:
            // that loop can wait indefinitely for a physical mouse release while the Flow owner is blocked.
            DragAndDrop.paths = paths;
            DragAndDrop.objectReferences = objects;
            nativePaths = DragAndDrop.paths;
            started = true;
        }
        private void Source()
        {
            var src = from.Window;
            var img = from.Imgui;
            bool inSend = false;
            Exception failure = null;
            Action before = img?.onGUIHandler;
            void Begin(Event current)
            {
                try
                {
                    if (inSend && !started)
                        BeginAtSource(current);
                }
                catch (Exception e)
                {
                    failure = e;
                }
            }
            void SourceGui()
            {
                if (inSend && Event.current.type == EventType.MouseDrag)
                {
                    Begin(Event.current);
                    if (started)
                        Event.current.Use();
                }
                before?.Invoke();
            }
            void Mouse(MouseMoveEvent e)
            {
                if (e.pressedButtons != 0 && e.imguiEvent?.rawType == EventType.MouseDrag)
                {
                    Begin(e.imguiEvent);
                    if (started)
                        e.StopImmediatePropagation();
                }
            }
            void Pointer(PointerMoveEvent e)
            {
                if (e.pressedButtons != 0 && e.imguiEvent?.rawType == EventType.MouseDrag)
                {
                    Begin(e.imguiEvent);
                    if (started)
                        e.StopPropagation();
                }
            }
            if (img != null)
                img.onGUIHandler = SourceGui;
            else
            {
                from.Hit.RegisterCallback<PointerMoveEvent>(Pointer, TrickleDown.TrickleDown);
                from.Hit.RegisterCallback<MouseMoveEvent>(Mouse, TrickleDown.TrickleDown);
            }
            try
            {
                Record("source-down-attempted");
                down = true;
                Send(src, Native(from, EventType.MouseDown));
                guard();
                from.Check();
                Record("source-drag-attempted");
                inSend = true;
                var e = Native(from, EventType.MouseDrag);
                e.delta = new Vector2(7, 0);
                Send(src, e);
                inSend = false;
                if (failure != null)
                    throw new InvalidOperationException("FLOW_DROP_SOURCE_FAILED", failure);
                if (!started && SamePayload())
                    BeginAtSource(null);
                if (!started)
                    throw new InvalidOperationException("FLOW_DROP_SOURCE_RECEIPT_MISSING");
                CheckPayload();
            }
            finally
            {
                inSend = false;
                if (img != null)
                {
                    if (img.onGUIHandler == (Action)SourceGui)
                        img.onGUIHandler = before;
                }
                else
                {
                    from.Hit.UnregisterCallback<PointerMoveEvent>(Pointer, TrickleDown.TrickleDown);
                    from.Hit.UnregisterCallback<MouseMoveEvent>(Mouse, TrickleDown.TrickleDown);
                }
            }
        }
        private void Target(bool perform)
        {
            guard();
            to.Check();
            CheckPayload();
            var type = perform ? EventType.DragPerform : EventType.DragUpdated;
            Record(perform ? "perform-attempted" : "update-attempted");
            int received = 0;
            void Seen()
            {
                guard();
                CheckPayload();
                received++;
                if (perform)
                    Performs++;
                else
                    Updates++;
            }
            if (to.Imgui != null)
            {
                var img = to.Imgui;
                var prev = img.onGUIHandler;
                Action wrapper = () =>
                {
                    if (Event.current.rawType == type)
                        Seen();
                    prev?.Invoke();
                };
                img.onGUIHandler = wrapper;
                try
                {
                    Send(to.Window, Native(to, type));
                }
                finally
                {
                    if (img.onGUIHandler == wrapper)
                        img.onGUIHandler = prev;
                }
            }
            else if (perform)
            {
                using var evt = DragPerformEvent.GetPooled(Native(to, type, to.PanelPoint));
                evt.target = to.Hit;
                void Observe(DragPerformEvent e)
                {
                    if (ReferenceEquals(e, evt) && ReferenceEquals(e.target, to.Hit))
                        Seen();
                }
                to.Hit.RegisterCallback<DragPerformEvent>(Observe, TrickleDown.TrickleDown);
                try
                {
                    to.Root.panel.visualTree.SendEvent(evt);
                }
                finally
                {
                    to.Hit.UnregisterCallback<DragPerformEvent>(Observe, TrickleDown.TrickleDown);
                }
            }
            else
            {
                using var evt = DragUpdatedEvent.GetPooled(Native(to, type, to.PanelPoint));
                evt.target = to.Hit;
                void Observe(DragUpdatedEvent e)
                {
                    if (ReferenceEquals(e, evt) && ReferenceEquals(e.target, to.Hit))
                        Seen();
                }
                to.Hit.RegisterCallback<DragUpdatedEvent>(Observe, TrickleDown.TrickleDown);
                try
                {
                    to.Root.panel.visualTree.SendEvent(evt);
                }
                finally
                {
                    to.Hit.UnregisterCallback<DragUpdatedEvent>(Observe, TrickleDown.TrickleDown);
                }
            }
            guard();
            if (received != 1)
                throw new InvalidOperationException("FLOW_DROP_TARGET_RECEIPT_UNVERIFIED");
            Record(perform ? "perform-received" : "update-received");
        }
        internal void Execute(bool requirePerform)
        {
            if (Edge != "prepared" || active != this)
                throw new InvalidOperationException("FLOW_DROP_REPLAY_FORBIDDEN");
            guard();
            from.Check();
            to.Check();
            Source();
            guard();
            DragAndDrop.visualMode = DragAndDropVisualMode.None;
            Target(false);
            var mode = DragAndDrop.visualMode;
            Mode = mode.ToString();
            bool offered = mode != DragAndDropVisualMode.None && mode != DragAndDropVisualMode.Rejected;
            if (offered != requirePerform)
                throw new InvalidOperationException("FLOW_DROP_UNEXPECTED_OFFER");
            if (offered)
                Target(true);
        }
        public void Dispose()
        {
            if (disposed)
                return;
            try
            {
                if (down && from.Window)
                    Send(from.Window, Native(from, EventType.MouseUp));
            }
            finally
            {
                down = false;
                try
                {
                    if (ownsPayload)
                        ReleasePayload();
                    disposed = true;
                }
                finally
                {
                    if (active == this)
                        active = null;
                }
            }
        }

        private void ReleasePayload()
        {
            var marker = DragAndDrop.GetGenericData(OwnerKey);
            var refs = DragAndDrop.objectReferences;
            var livePaths = DragAndDrop.paths;
            if (marker == null && refs.Length == 0 && livePaths.Length == 0)
                return;
            if (!ReferenceEquals(marker, owner) || HasForeignData() || DragAndDrop.activeControlID != 0 ||
                refs.Length > 0 && !refs.SequenceEqual(objects) ||
                livePaths.Length > 0 && !livePaths.SequenceEqual(nativePaths))
                throw new InvalidOperationException("FLOW_DROP_RELEASE_UNVERIFIED");

            DragAndDrop.objectReferences = Array.Empty<Object>();
            DragAndDrop.paths = Array.Empty<string>();
            var residual = DragAndDrop.paths;
            if (residual.Length != 0)
            {
                if (!residual.SequenceEqual(nativePaths) || NativeCleanup == null ||
                    !ReferenceEquals(DragAndDrop.GetGenericData(OwnerKey), owner))
                    throw new InvalidOperationException("FLOW_DROP_RELEASE_UNVERIFIED");
                NativeCleanup.Invoke(null, null);
            }
            DragAndDrop.visualMode = DragAndDropVisualMode.None;
            DragAndDrop.SetGenericData(OwnerKey, null);
            if (DragAndDrop.objectReferences.Length != 0 || DragAndDrop.paths.Length != 0 ||
                DragAndDrop.GetGenericData(OwnerKey) != null || DragAndDrop.activeControlID != 0)
                throw new InvalidOperationException("FLOW_DROP_RELEASE_UNVERIFIED");
        }
    }
}
