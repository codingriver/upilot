using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using static CodingRiver.UPilot.RuntimeUiAutomationService;

namespace CodingRiver.UPilot
{
    internal static class RuntimeUiGesturePath
    {
        public static Vector2 At(Vector2 start, Vector2 end, int index, int steps, string easing)
        {
            float t = (float)index / steps;
            if (easing == "easeIn") t *= t;
            else if (easing == "easeOut") t *= 2 - t;
            return Vector2.Lerp(start, end, t);
        }
    }

    // Owned by one committed Flow occurrence. No update subscription or timer.
    internal sealed class RuntimeUiUguiGestureAdapter : RuntimeUiGestureSession
    {
        readonly RuntimeUiGesturePlan plan;
        readonly EventSystem system;
        readonly GameObject owner, destination;
        readonly RectTransform area;
        readonly Canvas canvas;
        readonly PointerEventData pointer;
        readonly List<RaycastResult> hits = new();
        readonly RuntimeUiUguiScrollAdapter scroll;
        readonly Component[] handlers, dropHandlers;
        readonly bool moving, dropping;
        readonly Camera camera;
        readonly RenderMode mode;
        GameObject press, drag;
        Component[] pressHandlers;
        bool started, done, pendingUp, pendingEnd, uncertain, releaseAttempted;
        int frame = -1;
        double began, last;
        static double Now => Time.realtimeSinceStartupAsDouble * 1000;
        public override bool NeedsRelease => pendingUp || pendingEnd || pointer.hovered.Count != 0 || uncertain;

        public RuntimeUiUguiGestureAdapter(GameObject target, GameObject endTarget, RuntimeUiGesturePlan request)
        {
            plan = request;
            owner = target;
            destination = endTarget;
            moving = plan.action == "swipe" || plan.action == "drag";
            dropping = destination != null;
            system = EventSystem.current;
            if (!system) throw Error("RUNTIME_UI_EVENT_SYSTEM_MISSING", "Expected an existing EventSystem.");
            pointer = new PointerEventData(system) { pointerId = -1, button = PointerEventData.InputButton.Left };
            var list = owner.GetComponent<ScrollRect>();
            if (list) scroll = new RuntimeUiUguiScrollAdapter(owner, null);
            area = list && list.viewport ? list.viewport : owner.transform as RectTransform;
            canvas = area ? area.GetComponentInParent<Canvas>() : null;
            if (canvas) { mode = canvas.renderMode; camera = canvas.worldCamera; }
            Receipt.start = ScreenPoint(area, plan.start);
            Receipt.end = moving ? ScreenPoint(dropping ? destination.transform as RectTransform : area, plan.end) : Receipt.start;
            Receipt.action = plan.action;
            Receipt.inputPath = "unity-component-pointer-events";
            Receipt.plannedDurationMs = plan.durationMs;
            Receipt.plannedMoveCount = moving ? plan.steps : 0;
            Receipt.moveIntervalsMs = new double[Receipt.plannedMoveCount];
            handlers = Handlers(owner);
            if (dropping) dropHandlers = Handlers(destination);
        }

        static Component[] Handlers(GameObject go) => go.GetComponents<Component>()
            .Where(c => c is IEventSystemHandler && (c is not Behaviour b || b.isActiveAndEnabled)).ToArray();

        static void Verify(GameObject go, Component[] original)
        {
            if (!go || !go.activeInHierarchy || !original.SequenceEqual(Handlers(go)))
                throw Error("RUNTIME_UI_TARGET_STALE", "Original pointer receiver was removed, disabled or replaced.");
        }

        static Vector2 ScreenPoint(RectTransform rect, Vector2 uv)
        {
            var c = rect ? rect.GetComponentInParent<Canvas>() : null;
            if (!c || !c.isActiveAndEnabled || c.targetDisplay != 0 || rect.rect.width <= 0 || rect.rect.height <= 0)
                throw Error("RUNTIME_UI_CANVAS_MISSING", "Expected laid-out controls on an active Display 0 Canvas.");
            bool overlay = c.renderMode == RenderMode.ScreenSpaceOverlay;
            if (!overlay && (!c.worldCamera || !c.worldCamera.isActiveAndEnabled))
                throw Error("RUNTIME_UI_CAMERA_MISSING", "Expected an active Canvas camera.");
            return RectTransformUtility.WorldToScreenPoint(overlay ? null : c.worldCamera,
                rect.TransformPoint(Rect.NormalizedToPoint(rect.rect, uv)));
        }

        void RequireSystem()
        {
            if (!system || system != EventSystem.current || !system.isActiveAndEnabled)
                throw Error("RUNTIME_UI_TARGET_STALE", "The bound EventSystem changed.");
        }

        GameObject Hit(Vector2 point, GameObject required = null)
        {
            pointer.delta = point - pointer.position;
            pointer.position = point;
            hits.Clear();
            system.RaycastAll(pointer, hits);
            pointer.pointerCurrentRaycast = hits.Count > 0 ? hits[0] : default;
            var hit = pointer.pointerCurrentRaycast.gameObject;
            if (required)
            {
                var targetCanvas = required.GetComponentInParent<Canvas>();
                if (!hit || !hit.transform.IsChildOf(required.transform) || !targetCanvas ||
                    !targetCanvas.isActiveAndEnabled || targetCanvas.targetDisplay != 0 ||
                    !RuntimeUiUguiAdapterBase.Viewport(targetCanvas, new Rect(0, 0, Screen.width, Screen.height)).Contains(point))
                    throw Error("RUNTIME_UI_OCCLUDED", "Raycast missed the original control.");
                var selectable = required.GetComponent<Selectable>();
                var graphic = required.GetComponent<Graphic>();
                if (selectable && (!selectable.isActiveAndEnabled || !selectable.IsInteractable()) ||
                    graphic && (graphic.color.a <= 0 || graphic.canvasRenderer.GetInheritedAlpha() <= 0) ||
                    required.GetComponentsInParent<CanvasGroup>().Any(g => g.alpha <= 0))
                    throw Error("RUNTIME_UI_NOT_INTERACTABLE", "The original control is disabled or hidden.");
            }
            return hit;
        }

        void Hover(GameObject hit, Action guard)
        {
            var next = new List<GameObject>();
            for (var t = hit ? hit.transform : null; t; t = t.parent) next.Add(t.gameObject);
            foreach (var previous in pointer.hovered.ToArray())
            {
                if (next.Contains(previous)) continue;
                guard();
                pointer.hovered.Remove(previous);
                if (previous) ExecuteEvents.Execute(previous, pointer, ExecuteEvents.pointerExitHandler);
            }
            pointer.pointerEnter = hit;
            foreach (var go in next)
            {
                if (pointer.hovered.Contains(go)) continue;
                guard();
                pointer.hovered.Add(go);
                ExecuteEvents.Execute(go, pointer, ExecuteEvents.pointerEnterHandler);
            }
        }

        void Press(Action guard)
        {
            var hit = Hit(Receipt.start, owner);
            Hover(hit, guard);
            guard();
            hit = Hit(Receipt.start, owner);
            drag = moving ? ExecuteEvents.GetEventHandler<IDragHandler>(hit) : null;
            if (moving && drag != owner)
                throw Error("RUNTIME_UI_DRAG_HANDLER_MISSING", "Expected the selected control to own the drag route.");
            var click = ExecuteEvents.GetEventHandler<IPointerClickHandler>(hit);
            bool needsClick = plan.dispatchClick || plan.action == "double_click";
            var down = ExecuteEvents.GetEventHandler<IPointerDownHandler>(hit);
            if ((needsClick && click != owner) || (plan.action == "long_press" && down != owner))
                throw Error("RUNTIME_UI_CLICK_HANDLER_MISMATCH", "The press/click route does not belong to the selected control.");
            press = down ? down : click;
            if (press && !press.transform.IsChildOf(owner.transform))
                throw Error("RUNTIME_UI_CLICK_HANDLER_MISMATCH", "The press receiver is outside the selected control.");
            pointer.delta = Vector2.zero;
            pointer.pressPosition = pointer.position;
            pointer.pointerPressRaycast = pointer.pointerCurrentRaycast;
            pointer.eligibleForClick = needsClick;
            pointer.clickCount = Receipt.clickCount + 1;
            pointer.useDragThreshold = true;
            guard();
            if (Receipt.clickCount == 1)
            {
                Receipt.clickIntervalMs = Now - began;
                if (Receipt.clickIntervalMs >= 300)
                    throw Error("RUNTIME_UI_DOUBLE_CLICK_INTERVAL_EXCEEDED", "Second press missed the 300 ms window.");
            }
            else began = last = Now;
            pointer.clickTime = Time.unscaledTime;
            if (press)
            {
                pressHandlers = Handlers(press);
                pendingUp = ExecuteEvents.CanHandleEvent<IPointerUpHandler>(press);
                if (down)
                {
                    Receipt.pointerDownDispatched = ExecuteEvents.Execute(press, pointer, ExecuteEvents.pointerDownHandler);
                }
            }
            pointer.pointerPress = press;
            pointer.rawPointerPress = hit;
            pointer.pointerDrag = drag;
            if (moving)
            {
                guard();
                ExecuteEvents.Execute(drag, pointer, ExecuteEvents.initializePotentialDrag);
            }
        }

        void Up(Action guard)
        {
            if (pendingUp)
            {
                guard();
                Verify(press, pressHandlers);
                pendingUp = false;
                uncertain = true;
                if (!ExecuteEvents.Execute(press, pointer, ExecuteEvents.pointerUpHandler))
                    throw Error("RUNTIME_UI_GESTURE_RELEASE_UNVERIFIED", "The original pointer-up receiver was lost.");
                Receipt.pointerUpDispatched = true;
                uncertain = false;
            }
            if (!pointer.eligibleForClick) pointer.pointerPress = pointer.rawPointerPress = null;
        }

        void End(Action guard)
        {
            if (pendingEnd)
            {
                guard();
                Verify(drag, handlers);
                pendingEnd = false;
                uncertain = true;
                if (!ExecuteEvents.Execute(drag, pointer, ExecuteEvents.endDragHandler))
                    throw Error("RUNTIME_UI_GESTURE_RELEASE_UNVERIFIED", "The original end-drag receiver was lost.");
                Receipt.endDragDispatched = true;
                uncertain = false;
            }
            pointer.dragging = false;
            pointer.pointerDrag = null;
        }

        void Click(Action guard)
        {
            Up(guard);
            if (!pointer.eligibleForClick)
            {
                if (plan.dispatchClick || plan.action == "double_click")
                    throw Error("RUNTIME_UI_CLICK_HANDLER_MISMATCH", "Press no longer eligible for click.");
                return;
            }
            guard();
            var hit = Hit(Receipt.start, owner);
            guard();
            if (ExecuteEvents.GetEventHandler<IPointerClickHandler>(hit) != owner ||
                !ExecuteEvents.Execute(owner, pointer, ExecuteEvents.pointerClickHandler))
                throw Error("RUNTIME_UI_CLICK_HANDLER_MISMATCH", "Click did not reach the original target.");
            pointer.eligibleForClick = false;
            pointer.pointerPress = pointer.rawPointerPress = null;
            Receipt.clickCount++;
        }

        void Move(Action guard)
        {
            int index = Receipt.actualMoveCount + 1;
            if (Now - began < (double)plan.durationMs * index / plan.steps) return;
            Vector2 p = RuntimeUiGesturePath.At(Receipt.start, Receipt.end, index, plan.steps, plan.easing);
            var hit = Hit(p);
            Hover(hit, guard);
            guard();
            Receipt.moveIntervalsMs[index - 1] = Now - last;
            last = Now;
            Receipt.actualMoveCount = index;
            if (!pointer.dragging)
            {
                if ((pointer.useDragThreshold && Vector2.Distance(p, pointer.pressPosition) < system.pixelDragThreshold) ||
                    index == plan.steps || p == pointer.pressPosition)
                {
                    if (index == plan.steps)
                        throw Error("RUNTIME_UI_DRAG_THRESHOLD_NOT_REACHED", "No movement remains after the drag threshold.");
                    return;
                }
                pendingEnd = ExecuteEvents.CanHandleEvent<IEndDragHandler>(drag);
                Receipt.beginDragDispatched = ExecuteEvents.Execute(drag, pointer, ExecuteEvents.beginDragHandler);
                pointer.dragging = true;
                if (press != drag) Up(guard);
            }
            guard();
            if (!ExecuteEvents.Execute(drag, pointer, ExecuteEvents.dragHandler))
                throw Error("RUNTIME_UI_DRAG_HANDLER_MISSING", "Original drag handler unavailable.");
        }

        void FinishDrag(Action guard)
        {
            Up(guard);
            if (dropping)
            {
                guard();
                Verify(destination, dropHandlers);
                var hit = Hit(Receipt.end, destination);
                guard();
                Verify(destination, dropHandlers);
                if (ExecuteEvents.GetEventHandler<IDropHandler>(hit) != destination ||
                    !ExecuteEvents.Execute(destination, pointer, ExecuteEvents.dropHandler))
                    throw Error("RUNTIME_UI_DROP_TARGET_MISMATCH", "Drop requires the exact declared receiver.");
                Receipt.dropDispatched = true;
            }
            End(guard);
        }

        public override bool Advance(Action authorize)
        {
            void Guard()
            {
                authorize();
                RequireSystem();
                Verify(owner, handlers);
                if (!area || !canvas || !canvas.isActiveAndEnabled || canvas.targetDisplay != 0 ||
                    area.GetComponentInParent<Canvas>() != canvas || canvas.renderMode != mode ||
                    mode != RenderMode.ScreenSpaceOverlay && (!camera || !camera.isActiveAndEnabled || canvas.worldCamera != camera))
                    throw Error("RUNTIME_UI_TARGET_STALE", "Original gesture geometry was lost.");
            }
            Guard();
            if (done || releaseAttempted) throw Error("RUNTIME_UI_GESTURE_REPLAY", "The gesture already terminated.");
            if (frame == Time.frameCount) return false;
            frame = Time.frameCount;
            if (!started)
            {
                Receipt.before = scroll?.Sample();
                began = last = Now;
                started = true;
                if (plan.action != "scroll")
                {
                    Press(Guard);
                    if (plan.action == "double_click") Click(Guard);
                    return false;
                }
            }
            if (moving)
            {
                if (Receipt.actualMoveCount < plan.steps) { Move(Guard); return false; }
                FinishDrag(Guard);
            }
            else if (plan.action == "scroll")
            {
                if (Receipt.scrollCount > 0 && Now - last < plan.intervalMs) return false;
                var hit = Hit(Receipt.start, owner);
                pointer.pointerEnter = hit;
                pointer.scrollDelta = plan.delta;
                Guard();
                if (ExecuteEvents.GetEventHandler<IScrollHandler>(hit) != owner ||
                    !ExecuteEvents.Execute(owner, pointer, ExecuteEvents.scrollHandler))
                    throw Error("RUNTIME_UI_SCROLL_HANDLER_MISMATCH", "Wrong scroll handler.");
                last = Now;
                if (++Receipt.scrollCount < plan.repeat) return false;
            }
            else if (plan.action == "long_press")
            {
                if (Now - began < plan.durationMs) return false;
                Click(Guard);
            }
            else
            {
                if (Now - began < plan.intervalMs) return false;
                Press(Guard);
                Click(Guard);
            }
            done = true;
            Receipt.actualDurationMs = Now - began;
            Receipt.dispatched = true;
            Receipt.after = scroll?.Sample();
            Hover(null, authorize);
            Receipt.releaseVerified = !NeedsRelease;
            return true;
        }

        public override void Release(Action authorize)
        {
            if (releaseAttempted) return;
            releaseAttempted = true;
            void Guard() { authorize(); RequireSystem(); }
            try
            {
                Guard();
                pointer.eligibleForClick = false;
                // The press receiver may be a destroyed child of an otherwise live ScrollRect.
                // Preserve every release failure even when another receiver still needs its notification.
                var failures = new List<Exception>();
                void Attempt(Action action)
                {
                    try { action(); }
                    catch (Exception error) { failures.Add(error); }
                }
                if (pendingUp) Attempt(() => Up(Guard));
                if (pendingEnd) Attempt(() => End(Guard));
                if (pointer.hovered.Count > 0) Attempt(() => Hover(null, Guard));
                if (failures.Count == 1) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
                if (failures.Count > 1) throw new AggregateException(failures);
            }
            finally
            {
                Receipt.releaseUnverified = NeedsRelease;
                Receipt.releaseVerified = !NeedsRelease;
            }
        }
    }
}
