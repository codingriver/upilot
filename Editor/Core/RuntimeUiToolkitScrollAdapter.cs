using System;
using UnityEngine;
using UnityEngine.UIElements;
using static CodingRiver.UPilot.RuntimeUiAutomationService;

namespace CodingRiver.UPilot
{
    // One sampler per occurrence. The first position is a baseline, never a velocity measurement.
    internal sealed class RuntimeUiToolkitScrollAdapter : RuntimeUiGestureSession
    {
        readonly RuntimeUiBinding source, child;
        readonly ScrollView list;
        readonly VisualElement view, content, item;
        readonly RuntimeUiGesturePlan plan;
        int frame = -1, intervals, written = -1;
        double timestamp, started;
        Vector2 lastOrigin, expected;
        bool stable;
        internal bool VelocityReady => intervals > 0;
        internal bool WindowReady => intervals >= 2;
        internal bool Settled { get; private set; }
        public override bool NeedsRelease => false;
        public override void Release(Action guard) { }

        internal RuntimeUiToolkitScrollAdapter(RuntimeUiBinding binding, RuntimeUiBinding itemBinding = null,
            RuntimeUiGesturePlan gesture = null)
        {
            source = binding;
            child = itemBinding;
            plan = gesture;
            var element = RuntimeUiToolkitAdapter.Element(binding);
            if (element is BaseVerticalCollectionView || element.GetFirstAncestorOfType<BaseVerticalCollectionView>() != null)
                throw Error("RUNTIME_UI_LIST_UNSUPPORTED", "Virtualized collections are unsupported.");
            list = element as ScrollView ?? throw Error("RUNTIME_UI_LIST_UNSUPPORTED", "Expected a ScrollView.");
            view = list.contentViewport;
            content = list.contentContainer;
            if (child != null) item = RuntimeUiToolkitAdapter.Element(child);
            if (plan?.itemElementName != null)
            {
                var matches = content.Query<VisualElement>(name: plan.itemElementName).ToList();
                if (matches.Count != 1)
                    throw Error(matches.Count == 0 ? "RUNTIME_UI_ELEMENT_MISSING" : "RUNTIME_UI_ELEMENT_AMBIGUOUS",
                        "Expected one named item in the original ScrollView content.");
                item = matches[0];
            }
            if (item != null && (item == content || !content.Contains(item) ||
                item.GetFirstAncestorOfType<ScrollView>() != list ||
                item.GetFirstAncestorOfType<BaseVerticalCollectionView>() != null))
                throw Error("RUNTIME_UI_SCROLL_HANDLER_MISMATCH", "The item must belong to the selected ScrollView.");
            Receipt.backend = "uitoolkit";
            Receipt.action = "scroll_to";
            Receipt.inputPath = "semanticPositioning";
            Receipt.elementName = list.name;
            Receipt.destinationElementName = item?.name;
        }

        void Check()
        {
            if (RuntimeUiToolkitAdapter.Element(source) != list || list.panel == null ||
                !((UIDocument)source.NativeHost).isActiveAndEnabled ||
                view != list.contentViewport || content != list.contentContainer ||
                child != null && RuntimeUiToolkitAdapter.Element(child) != item ||
                item != null && (!content.Contains(item) || item.panel != list.panel ||
                    item.GetFirstAncestorOfType<ScrollView>() != list))
                throw Error("RUNTIME_UI_TARGET_STALE", "ScrollView, viewport, content or bound item was detached.");
        }

        static float Range(Scroller axis) => Mathf.Max(0, axis.highValue - axis.lowValue);
        Vector2 Ranges => new(Range(list.horizontalScroller), Range(list.verticalScroller));
        Vector2 Minimum => new(list.horizontalScroller.lowValue, list.verticalScroller.lowValue);
        Rect Bounds => item.ChangeCoordinatesTo(view, new Rect(Vector2.zero, item.layout.size));
        static bool Valid(Rect r) => r.width > 0 && r.height > 0 && float.IsFinite(r.x) && float.IsFinite(r.y)
            && float.IsFinite(r.width) && float.IsFinite(r.height);

        internal RuntimeUiScrollSample Sample()
        {
            Check();
            if (!Valid(view.contentRect)) return null;
            Vector2 delta = list.scrollOffset - Minimum, range = Ranges;
            var sample = new RuntimeUiScrollSample {
                position = new Vector2(range.x > 0 ? Mathf.Clamp01(delta.x / range.x) : 0,
                    range.y > 0 ? 1 - Mathf.Clamp01(delta.y / range.y) : 1),
                contentOrigin = content.ChangeCoordinatesTo(view, Vector2.zero),
                velocitySource = "frameDelta"
            };
            if (item != null)
            {
                var r = Bounds;
                var v = view.contentRect;
                sample.inViewport = Valid(r) && v.Overlaps(r);
                sample.fullyInViewport = sample.inViewport && r.xMin >= v.xMin && r.xMax <= v.xMax &&
                    r.yMin >= v.yMin && r.yMax <= v.yMax;
            }
            double now = Time.realtimeSinceStartupAsDouble;
            if (frame == Time.frameCount || frame >= 0 && now <= timestamp) return null;
            if (frame >= 0)
            {
                Vector2 difference = sample.contentOrigin - lastOrigin;
                sample.velocity = new Vector2(difference.x, -difference.y) / (float)(now - timestamp);
                bool current = difference.magnitude <= .5f && sample.velocity.magnitude <= 1;
                Settled = current && stable;
                stable = current;
                intervals++;
            }
            frame = Time.frameCount;
            lastOrigin = sample.contentOrigin;
            timestamp = now;
            return sample;
        }

        bool Enabled(int axis) => axis == 0 ? list.mode != ScrollViewMode.Vertical : list.mode != ScrollViewMode.Horizontal;
        bool Requested(int axis) => item != null ? Enabled(axis) : (axis == 0 ? plan.horizontal : plan.vertical).HasValue;

        float Destination(int axis)
        {
            float min = Minimum[axis], range = Ranges[axis];
            if (item == null)
                return min + range * (axis == 0 ? plan.horizontal.Value : 1 - plan.vertical.Value);
            Rect bounds = Bounds;
            float start = bounds.min[axis] - view.contentRect.min[axis], end = bounds.max[axis] - view.contentRect.max[axis];
            float shift = plan.alignment switch {
                "start" => start, "end" => end, "center" => (start + end) * .5f,
                _ => start * end <= 0 ? 0 : Mathf.Abs(start) < Mathf.Abs(end) ? start : end
            };
            return Mathf.Clamp(list.scrollOffset[axis] + shift, min, min + range);
        }

        public override bool Advance(Action guard)
        {
            guard();
            if (started == 0) started = Time.realtimeSinceStartupAsDouble;
            var sample = Sample();
            if (sample == null) return false;
            if (written < 0)
            {
                if (!Settled || item != null && !Valid(Bounds)) return false;
                Receipt.before = sample;
                expected = list.scrollOffset;
                for (int i = 0; i < 2; i++)
                {
                    if (!Requested(i)) continue;
                    if (!Enabled(i)) throw Error("RUNTIME_UI_SCROLL_AXIS_DISABLED", "Requested ScrollView axis is disabled.");
                    expected[i] = Destination(i);
                }
                written = frame;
                if (expected != list.scrollOffset)
                {
                    guard();
                    Check();
                    Receipt.dispatched = true;
                    list.scrollOffset = expected;
                }
                return false;
            }
            Receipt.after = sample;
            bool valid = item == null || sample.inViewport;
            for (int i = 0; i < 2; i++)
            {
                if (!Requested(i)) continue;
                if (item == null)
                    valid &= Mathf.Abs(sample.position[i] - (i == 0 ? plan.horizontal.Value : plan.vertical.Value)) <= .001f;
                else
                    valid &= Mathf.Max(Mathf.Abs(expected[i] - list.scrollOffset[i]),
                        Mathf.Abs(Destination(i) - list.scrollOffset[i])) <= 1;
            }
            if (!valid) throw Error("RUNTIME_UI_SCROLL_POSITION_MISMATCH", "ScrollView readback did not match its reachable destination.");
            Receipt.actualDurationMs = (Time.realtimeSinceStartupAsDouble - started) * 1000;
            Receipt.releaseVerified = true;
            return true;
        }
    }
}
