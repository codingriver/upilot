using System;
using UnityEngine;
using UnityEngine.UIElements;
using static CodingRiver.UPilot.RuntimeUiAutomationService;

namespace CodingRiver.UPilot
{
    internal sealed class RuntimeUiToolkitGestureAdapter : RuntimeUiGestureSession
    {
        readonly RuntimeUiBinding source, destination;
        readonly VisualElement from, to, root;
        readonly IPanel panel;
        readonly RuntimeUiGesturePlan plan;
        readonly RuntimeUiToolkitScrollAdapter scroll;
        readonly bool touch, moving;
        readonly int pointer;
        IEventHandler capture;
        VisualElement pressedElement;
        int frame = -1;
        bool down, started, done, released;
        double began, last;
        Vector2 position;
        static double Now => Time.realtimeSinceStartupAsDouble * 1000;
        public override bool NeedsRelease => !released && (down || capture != null);

        internal RuntimeUiToolkitGestureAdapter(RuntimeUiBinding binding, RuntimeUiBinding end, RuntimeUiGesturePlan gesture)
        {
            source = binding;
            destination = end;
            plan = gesture;
            from = RuntimeUiToolkitAdapter.Element(source);
            to = end == null ? from : RuntimeUiToolkitAdapter.Element(end);
            panel = from.panel;
            root = panel?.visualTree ?? throw Error("RUNTIME_UI_PANEL_UNAVAILABLE", "Expected an attached runtime panel.");
            if (to.panel != panel) throw Error("RUNTIME_UI_PANEL_MISMATCH", "Drag endpoints must share one Panel.");
            touch = plan.action == "swipe";
            moving = touch || plan.action == "drag";
            pointer = touch ? PointerId.touchPointerIdBase : PointerId.mousePointerId;
            if (from is ScrollView) scroll = new RuntimeUiToolkitScrollAdapter(source);
            Receipt.backend = "uitoolkit";
            Receipt.action = plan.action;
            Receipt.elementName = from.name;
            Receipt.destinationElementName = end == null ? null : to.name;
            Receipt.pointerType = touch ? "touch" : "mouse";
            Receipt.pointerId = pointer;
            Receipt.inputPath = plan.action == "scroll" ? "uitoolkit-wheel" : "uitoolkit-" + Receipt.pointerType;
            Receipt.start = position = Point(from, plan.start);
            Receipt.end = Point(to, plan.end);
            Receipt.plannedMoveCount = plan.steps;
            Receipt.plannedDurationMs = plan.durationMs;
            Receipt.moveIntervalsMs = new double[plan.steps];
        }

        static Vector2 Point(VisualElement element, Vector2 uv)
        {
            var area = element is ScrollView list ? list.contentViewport : element;
            if (!(area.contentRect.width > 0 && area.contentRect.height > 0))
                throw Error("RUNTIME_UI_LAYOUT_INVALID", "Gesture target has no layout area.");
            return area.LocalToWorld(Rect.NormalizedToPoint(area.contentRect, new Vector2(uv.x, 1 - uv.y)));
        }

        void Check(RuntimeUiBinding binding, VisualElement element)
        {
            if (RuntimeUiToolkitAdapter.Element(binding) != element || element.panel != panel || panel.visualTree != root ||
                !((UIDocument)binding.NativeHost).isActiveAndEnabled)
                throw Error("RUNTIME_UI_TARGET_STALE", "The gesture target or original runtime panel changed.");
        }

        void Hit(VisualElement element, Vector2 point)
        {
            var hit = panel.Pick(point);
            if (hit == null || hit != element && !element.Contains(hit) || !element.enabledInHierarchy ||
                !element.worldBound.Contains(point))
                throw Error("RUNTIME_UI_NOT_INTERACTABLE", "Expected the original enabled element at the gesture point.");
            for (var node = hit; node != null; node = node.parent)
            {
                if (!node.visible || node.resolvedStyle.opacity <= 0 || node.resolvedStyle.display == DisplayStyle.None)
                    throw Error("RUNTIME_UI_NOT_INTERACTABLE", "Gesture point is hidden.");
                if (node is ScrollView && element is ScrollView && node != element && element.Contains(node))
                    throw Error("RUNTIME_UI_SCROLL_HANDLER_MISMATCH", "A nested ScrollView owns this point.");
            }
        }

        void Capture(bool dispatch)
        {
            var current = panel.GetCapturingElement(pointer);
            if (current == null) { capture = null; return; }
            if (ReferenceEquals(current, capture)) return;
            // A sibling stealing capture from the hit element must never be adopted.
            bool originalPath = current is VisualElement owner && pressedElement != null &&
                (owner == from || from.Contains(owner) && (owner == pressedElement || owner.Contains(pressedElement)));
            if (dispatch && (capture == null && originalPath ||
                touch && from is ScrollView list && ReferenceEquals(current, list.contentContainer)))
            {
                Receipt.captureAcquired = true;
                capture = current;
                return;
            }
            throw Error(down ? "RUNTIME_UI_POINTER_CAPTURE_CHANGED" : "RUNTIME_UI_POINTER_BUSY",
                "Another interaction owns pointer capture.");
        }

        void Send(Action guard, TouchPhase phase, Vector2 next, int count = 1)
        {
            guard();
            Check(source, from);
            Capture(false);
            if (phase == TouchPhase.Began)
            {
                pressedElement = panel.Pick(next);
                down = Receipt.pointerDownDispatched = true;
            }
            if (phase == TouchPhase.Ended) { down = false; Receipt.pointerUpDispatched = true; }
            var delta = next - position;
            position = next;
            try { RuntimeUiToolkitPointer.Send(root, next, delta, phase, touch, count); }
            finally { Capture(true); }
            if (!down && capture != null)
                throw Error("RUNTIME_UI_POINTER_RELEASE_UNVERIFIED", "PointerUp did not release the original capture.");
        }

        void Click(Action guard, int count)
        {
            Hit(from, position);
            Send(guard, TouchPhase.Began, position, count);
            Check(source, from);
            Hit(from, position);
            // ClickDetector computes the count independently of the supplied mouse event.
            int observed = 0;
            void Record(ClickEvent evt) { if (evt.pointerId == pointer) observed = evt.clickCount; }
            from.RegisterCallback<ClickEvent>(Record, TrickleDown.TrickleDown);
            try { Send(guard, TouchPhase.Ended, position, count); }
            finally { from.UnregisterCallback<ClickEvent>(Record, TrickleDown.TrickleDown); }
            if (observed != count)
                throw Error("RUNTIME_UI_CLICK_UNVERIFIED", $"Expected native click {count}, observed {observed}.");
            Receipt.clickCount++;
        }

        void Move(Action guard, double now)
        {
            int i = Receipt.actualMoveCount;
            float t = (i + 1f) / plan.steps;
            if (now - began < t * plan.durationMs) return;
            t = plan.easing switch { "easeIn" => t * t, "easeOut" => t * (2 - t), _ => t };
            Receipt.moveIntervalsMs[i] = now - last;
            last = now;
            Receipt.actualMoveCount++;
            Send(guard, TouchPhase.Moved, Vector2.Lerp(Receipt.start, Receipt.end, t));
        }

        public override bool Advance(Action guard)
        {
            guard();
            if (done || released) throw Error("RUNTIME_UI_GESTURE_REPLAY", "The gesture already ended.");
            if (frame == Time.frameCount) return false;
            frame = Time.frameCount;
            Check(source, from);
            if (destination != null) Check(destination, to);
            Capture(false);
            var now = Now;
            if (!started)
            {
                Hit(from, position);
                Receipt.before = scroll?.Sample();
                began = last = now;
                started = true;
                if (plan.action == "double_click") Click(guard, 1);
                else if (plan.action != "scroll") Send(guard, TouchPhase.Began, position);
                if (plan.action != "scroll") return false;
            }
            if (moving)
            {
                if (Receipt.actualMoveCount < plan.steps) { Move(guard, now); return false; }
                if (destination != null) Hit(to, position);
                Send(guard, TouchPhase.Ended, position);
            }
            else if (plan.action == "scroll")
            {
                if (Receipt.scrollCount > 0 && now - last < plan.intervalMs) return false;
                Hit(from, position);
                guard();
                last = now;
                RuntimeUiToolkitPointer.Wheel(root, position, plan.delta);
                if (++Receipt.scrollCount < plan.repeat) return false;
            }
            else if (plan.action == "long_press")
            {
                if (now - began < plan.durationMs) return false;
                if (!plan.dispatchClick) Release(guard);
                else
                {
                    Hit(from, position);
                    Send(guard, TouchPhase.Ended, position);
                    Receipt.clickCount++;
                }
            }
            else
            {
                if (now - began < plan.intervalMs) return false;
                Receipt.clickIntervalMs = now - began;
                if (Receipt.clickIntervalMs >= 300)
                    throw Error("RUNTIME_UI_DOUBLE_CLICK_INTERVAL", "Second press missed the 300ms window.");
                Click(guard, 2);
            }
            done = true;
            Receipt.dispatched = true;
            Receipt.actualDurationMs = Now - began;
            Receipt.after = scroll?.Sample();
            Receipt.captureReleased = Receipt.captureAcquired && capture == null;
            Receipt.releaseVerified = !NeedsRelease;
            return true;
        }

        public override void Release(Action guard)
        {
            if (!NeedsRelease) return;
            released = true;
            Receipt.releaseUnverified = true;
            guard();
            Check(source, from);
            Capture(false);
            try
            {
                if (down)
                {
                    down = false;
                    var receiver = capture as VisualElement ?? pressedElement;
                    if (receiver == null || receiver.panel != panel || receiver != from && !from.Contains(receiver))
                        throw Error("RUNTIME_UI_POINTER_RELEASE_UNVERIFIED", "The original cancel target was detached.");
                    Receipt.pointerCancelDispatched = true;
                    RuntimeUiToolkitPointer.Send(root, position, default, TouchPhase.Canceled, touch, cancelTarget: receiver);
                }
            }
            finally
            {
                if (capture != null && ReferenceEquals(panel.GetCapturingElement(pointer), capture))
                {
                    guard();
                    Check(source, from);
                    panel.ReleasePointer(pointer);
                }
            }
            Capture(false);
            if (capture != null) throw Error("RUNTIME_UI_POINTER_RELEASE_UNVERIFIED", "Pointer capture is still active.");
            Receipt.captureReleased = Receipt.captureAcquired;
            Receipt.releaseVerified = true;
            Receipt.releaseUnverified = false;
        }
    }
}
