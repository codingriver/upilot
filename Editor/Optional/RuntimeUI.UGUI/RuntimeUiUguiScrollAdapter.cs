using System;
using UnityEngine;
using UnityEngine.UI;
using static CodingRiver.UPilot.RuntimeUiAutomationService;

namespace CodingRiver.UPilot
{
    public sealed partial class RuntimeUiUguiAdapter : IRuntimeUiScrollAdapter, IRuntimeUiGestureAdapter
    {
        public RuntimeUiScrollSample ReadScroll(GameObject owner, GameObject item) =>
            new RuntimeUiUguiScrollAdapter(owner, item).Sample();

        public RuntimeUiGestureSession BindGesture(GameObject owner, GameObject destination, RuntimeUiGesturePlan plan) =>
            plan.action == "scroll_to" ? new RuntimeUiUguiScrollAdapter(owner, destination, plan)
                : new RuntimeUiUguiGestureAdapter(owner, destination, plan);
    }

    internal sealed class RuntimeUiUguiScrollAdapter : RuntimeUiGestureSession
    {
        readonly ScrollRect scroll;
        readonly RectTransform content, view, item;
        readonly RuntimeUiGesturePlan plan;
        readonly bool hasItem;
        readonly Vector3[] corners = new Vector3[4];
        int writtenFrame = -1;
        Vector2 expected;
        bool moved;
        public override bool NeedsRelease => false;
        public override void Release(Action guard) { }

        public RuntimeUiUguiScrollAdapter(GameObject owner, GameObject child, RuntimeUiGesturePlan request = null)
        {
            scroll = owner.GetComponent<ScrollRect>();
            if (!scroll || !scroll.content) throw Error("RUNTIME_UI_COMPONENT_MISSING", "Expected ScrollRect with Content.");
            content = scroll.content;
            view = scroll.viewport ? scroll.viewport : (RectTransform)scroll.transform;
            hasItem = child != null;
            item = child ? child.transform as RectTransform : null;
            plan = request;
            Receipt.action = "scroll_to";
            Receipt.inputPath = "semanticPositioning";
            Check();
        }

        void Check()
        {
            if (!scroll || !scroll.isActiveAndEnabled || !content || !view || scroll.content != content ||
                (scroll.viewport ? scroll.viewport : scroll.transform) != view ||
                hasItem && (!item || item == content || !item.IsChildOf(content)))
                throw Error("RUNTIME_UI_TARGET_STALE", "The original ScrollRect, viewport, Content or item is invalid.");
            var canvas = view.GetComponentInParent<Canvas>();
            if (!canvas || !canvas.isActiveAndEnabled || canvas.targetDisplay != 0 ||
                canvas.renderMode != RenderMode.ScreenSpaceOverlay && (!canvas.worldCamera || !canvas.worldCamera.isActiveAndEnabled))
                throw Error("RUNTIME_UI_CANVAS_MISSING", "Expected active Display 0 Canvas and camera.");
            if (view.rect.width <= 0 || view.rect.height <= 0)
                throw Error("RUNTIME_UI_LAYOUT_INVALID", "The viewport has no layout area.");
        }

        Rect Bounds(RectTransform rect)
        {
            rect.GetWorldCorners(corners);
            Vector2 min = view.InverseTransformPoint(corners[0]), max = min;
            for (int i = 1; i < corners.Length; i++)
            {
                Vector2 p = view.InverseTransformPoint(corners[i]);
                min = Vector2.Min(min, p);
                max = Vector2.Max(max, p);
            }
            return Rect.MinMaxRect(min.x, min.y, max.x, max.y);
        }

        public RuntimeUiScrollSample Sample()
        {
            Check();
            var sample = new RuntimeUiScrollSample { position = scroll.normalizedPosition, velocity = scroll.velocity,
                contentOrigin = view.InverseTransformPoint(content.position) };
            if (hasItem && item.gameObject.activeInHierarchy)
            {
                var r = Bounds(item);
                var v = view.rect;
                sample.inViewport = r.width > 0 && r.height > 0 && v.Overlaps(r);
                sample.fullyInViewport = sample.inViewport && r.xMin >= v.xMin && r.xMax <= v.xMax &&
                    r.yMin >= v.yMin && r.yMax <= v.yMax;
            }
            return sample;
        }

        // Positive displacement of the item reduces the normalized ScrollRect coordinate.
        float Destination(int axis, float current, Rect target, float range)
        {
            if (!hasItem) return (axis == 0 ? plan.horizontal : plan.vertical) ?? current;
            if (range <= 0) return current;
            Rect v = view.rect;
            float low = v.min[axis] - target.min[axis], high = v.max[axis] - target.max[axis];
            float shift = plan.alignment switch {
                "start" => axis == 0 ? low : high,
                "end" => axis == 0 ? high : low,
                "center" => (low + high) * .5f,
                _ => low * high <= 0 ? 0 : Mathf.Abs(low) < Mathf.Abs(high) ? low : high
            };
            return Mathf.Clamp01(current - shift / range);
        }

        bool Enabled(int axis) => axis == 0 ? scroll.horizontal : scroll.vertical;
        bool Requested(int axis) => hasItem ? Enabled(axis) : (axis == 0 ? plan.horizontal : plan.vertical).HasValue;

        public override bool Advance(Action guard)
        {
            guard();
            var sample = Sample();
            Rect target = hasItem ? Bounds(item) : default;
            var range = Bounds(content).size - view.rect.size;
            if (writtenFrame < 0)
            {
                Receipt.before = sample;
                for (int i = 0; i < 2; i++)
                {
                    if (Requested(i) && !Enabled(i))
                        throw Error("RUNTIME_UI_SCROLL_AXIS_DISABLED", "Requested scroll axis is disabled.");
                    expected[i] = Destination(i, sample.position[i], target, range[i]);
                    moved |= Requested(i) && expected[i] != sample.position[i];
                }
                writtenFrame = Time.frameCount;
                if (moved || scroll.velocity != Vector2.zero)
                {
                    guard(); scroll.StopMovement();
                    Receipt.dispatched = true;
                    for (int i = 0; i < 2; i++)
                    {
                        if (!Requested(i) || expected[i] == sample.position[i]) continue;
                        guard(); Check();
                        if (i == 0) scroll.horizontalNormalizedPosition = expected.x;
                        else scroll.verticalNormalizedPosition = expected.y;
                    }
                }
                return false;
            }
            if (writtenFrame == Time.frameCount) return false;
            Receipt.after = sample;
            bool valid = !hasItem || sample.inViewport;
            for (int i = 0; i < 2; i++)
            {
                if (!Requested(i)) continue;
                float error = Mathf.Abs(sample.position[i] - expected[i]);
                if (hasItem)
                {
                    float residual = Mathf.Abs(Destination(i, sample.position[i], target, range[i]) - sample.position[i]);
                    valid &= Mathf.Max(error, residual) * Mathf.Max(0, range[i]) <= 1;
                }
                else valid &= error <= .001f;
            }
            if (!valid) throw Error("RUNTIME_UI_SCROLL_POSITION_MISMATCH", "Scroll position or item alignment did not match after layout.");
            Receipt.releaseVerified = true;
            return true;
        }
    }
}
