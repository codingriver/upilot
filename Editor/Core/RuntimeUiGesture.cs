using System;
using UnityEngine;

namespace CodingRiver.UPilot
{
    public sealed class RuntimeUiGesturePlan
    {
        public string action, easing, alignment;
        internal string elementName, endElementName, itemElementName;
        public Vector2 start = Vector2.one * .5f, end = Vector2.one * .5f, delta;
        public int durationMs, steps, intervalMs, repeat;
        public bool dispatchClick;
        public float? horizontal, vertical;
    }

    [Serializable]
    public sealed class RuntimeUiScrollSample
    {
        public Vector2 position, velocity, contentOrigin;
        public string velocitySource;
        public bool inViewport, fullyInViewport;
    }

    [Serializable]
    public sealed class RuntimeUiGestureReceipt
    {
        public string backend = "ugui", action, inputPath;
        public string elementName, destinationElementName, pointerType;
        public int pointerId;
        public bool pointerCancelDispatched, captureAcquired, captureReleased;
        public int plannedDurationMs, plannedMoveCount, actualMoveCount, scrollCount, clickCount;
        public double actualDurationMs, clickIntervalMs;
        public double[] moveIntervalsMs;
        public Vector2 start, end;
        public bool dispatched, businessEffectVerified, pointerDownDispatched, pointerUpDispatched,
            beginDragDispatched, endDragDispatched, dropDispatched, releaseVerified, releaseUnverified;
        public RuntimeUiScrollSample before, after;
    }

    public interface IRuntimeUiScrollAdapter
    {
        RuntimeUiScrollSample ReadScroll(GameObject owner, GameObject item);
    }

    public interface IRuntimeUiGestureAdapter
    {
        RuntimeUiGestureSession BindGesture(GameObject owner, GameObject destination, RuntimeUiGesturePlan plan);
    }

    // One occurrence only. The executor owns scheduling, cancellation and the deadline.
    public abstract class RuntimeUiGestureSession
    {
        public readonly RuntimeUiGestureReceipt Receipt = new();
        public abstract bool NeedsRelease { get; }
        public abstract bool Advance(Action guard);
        public abstract void Release(Action guard);
    }

    public static partial class RuntimeUiAutomationService
    {
        internal static RuntimeUiGestureSession BindGesture(string backend, GameObject owner, GameObject destination,
            RuntimeUiGesturePlan plan)
        {
            if (backend == "ugui") return Gestures.BindGesture(owner, destination, plan);
            if (backend != "uitoolkit") throw Error("RUNTIME_UI_BACKEND_UNAVAILABLE", "Unsupported gesture backend.");
            var source = Bind(owner, backend, plan.elementName);
            if (plan.action == "scroll_to")
                return new RuntimeUiToolkitScrollAdapter(source, null, plan);
            var end = plan.endElementName == null ? null : Bind(destination ?? owner, backend, plan.endElementName);
            return new RuntimeUiToolkitGestureAdapter(source, end, plan);
        }

        public static IRuntimeUiScrollAdapter ScrollAdapter => Adapter("ugui") as IRuntimeUiScrollAdapter
            ?? throw Error("RUNTIME_UI_BACKEND_UNAVAILABLE", "The uGUI scroll adapter is unavailable.");
        public static IRuntimeUiGestureAdapter Gestures => Adapter("ugui") as IRuntimeUiGestureAdapter
            ?? throw Error("RUNTIME_UI_BACKEND_UNAVAILABLE", "The uGUI gesture adapter is unavailable.");
    }
}
