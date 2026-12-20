// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace CodingRiver.UPilot.UGUILayout
{
    public static class UGUILayoutGeometry
    {
        public const float Tolerance = .01f;
        public static Rect Bounds(RectTransform target, RectTransform space)
        {
            if (!target || !space || Math.Abs(space.localToWorldMatrix.determinant) < 1e-8f)
                throw new InvalidOperationException("UGUI_SPACE_SINGULAR");
            var corners = new Vector3[4]; target.GetWorldCorners(corners);
            var min = new Vector2(float.PositiveInfinity, float.PositiveInfinity);
            var max = new Vector2(float.NegativeInfinity, float.NegativeInfinity);
            float? z = null;
            foreach (var corner in corners)
            {
                var p = space.InverseTransformPoint(corner);
                if (!Finite(p.x) || !Finite(p.y) || !Finite(p.z)) throw new InvalidOperationException("UGUI_GEOMETRY_NONFINITE");
                if (z.HasValue && Mathf.Abs(z.Value - p.z) > Tolerance) throw new InvalidOperationException("UGUI_NON_COPLANAR");
                z = p.z; min = Vector2.Min(min, p); max = Vector2.Max(max, p);
            }
            return Rect.MinMaxRect(min.x, min.y, max.x, max.y);
        }
        public static Vector3 LocalDelta(RectTransform target, RectTransform space, Vector2 delta)
        {
            if (!target.parent || Math.Abs(target.parent.localToWorldMatrix.determinant) < 1e-8f) throw new InvalidOperationException("UGUI_PARENT_SINGULAR");
            var local = target.parent.InverseTransformVector(space.TransformVector(delta));
            if (!Finite(local.x) || !Finite(local.y) || Mathf.Abs(local.z) > Tolerance) throw new InvalidOperationException("UGUI_DEPTH_CHANGE");
            return new Vector3(local.x, local.y, 0);
        }
        public static Dictionary<RectTransform, Vector3> Align(RectTransform[] targets, RectTransform space, LayoutParameters p)
        {
            Axis(p.axis); if (p.edge != "min" && p.edge != "max" && p.edge != "center") throw new ArgumentException("UGUI_EDGE_INVALID");
            var boxes = targets.ToDictionary(x => x, x => Bounds(x, space));
            Rect reference;
            if (p.reference == "selectionBounds") reference = Union(boxes.Values);
            else if (p.reference == "activeTarget" || p.reference == "explicitRect") reference = Bounds(UGUILayoutIdentity.Rect(p.referenceId), space);
            else throw new ArgumentException("UGUI_REFERENCE_INVALID");
            var result = new Dictionary<RectTransform, Vector3>();
            foreach (var target in targets)
            {
                var delta = Edge(reference, p.axis, p.edge) - Edge(boxes[target], p.axis, p.edge);
                if (p.reference == "activeTarget" && UGUILayoutIdentity.Id(target) == p.referenceId) delta = 0;
                result[target] = LocalDelta(target, space, p.axis == "x" ? new Vector2(delta, 0) : new Vector2(0, delta));
            }
            return result;
        }
        public static Dictionary<RectTransform, Vector3> Distribute(RectTransform[] targets, RectTransform space, LayoutParameters p)
        {
            Axis(p.axis);
            if (p.mode != "centers" && p.mode != "gaps" && p.mode != "fixedGap") throw new ArgumentException("UGUI_DISTRIBUTION_INVALID");
            var boxes = targets.ToDictionary(x => x, x => Bounds(x, space));
            var sorted = targets.OrderBy(x => Edge(boxes[x], p.axis, "center")).ThenBy(x => x.GetSiblingIndex()).ThenBy(UGUILayoutIdentity.Id, StringComparer.Ordinal).ToArray();
            var result = targets.ToDictionary(x => x, x => Vector3.zero);
            if (targets.Length < 3 && p.mode != "fixedGap") return result;
            if (targets.Length < 2) return result;
            float first = Edge(boxes[sorted[0]], p.axis, p.mode == "centers" ? "center" : "min");
            float last = Edge(boxes[sorted[sorted.Length - 1]], p.axis, p.mode == "centers" ? "center" : "max");
            float gap = p.mode == "centers" ? (last - first) / (sorted.Length - 1) :
                p.mode == "fixedGap" ? p.gap : (last - first - boxes.Values.Sum(x => p.axis == "x" ? x.width : x.height)) / (sorted.Length - 1);
            if (!Finite(gap) || (p.mode != "centers" && gap < 0 && !p.allowOverlap)) throw new InvalidOperationException("UGUI_NEGATIVE_GAP");
            float cursor = first;
            foreach (var target in sorted)
            {
                var d = cursor - Edge(boxes[target], p.axis, p.mode == "centers" ? "center" : "min");
                result[target] = LocalDelta(target, space, p.axis == "x" ? new Vector2(d, 0) : new Vector2(0, d));
                cursor += gap + (p.mode == "centers" ? 0 : p.axis == "x" ? boxes[target].width : boxes[target].height);
            }
            return result;
        }
        public static Rect Union(IEnumerable<Rect> values)
        {
            var boxes = values.ToArray(); if (boxes.Length == 0) return new Rect();
            return Rect.MinMaxRect(boxes.Min(x => x.xMin), boxes.Min(x => x.yMin), boxes.Max(x => x.xMax), boxes.Max(x => x.yMax));
        }
        private static float Edge(Rect r, string axis, string edge) => axis == "x" ? edge == "min" ? r.xMin : edge == "max" ? r.xMax : r.center.x : edge == "min" ? r.yMin : edge == "max" ? r.yMax : r.center.y;
        public static bool Finite(float n) => !float.IsNaN(n) && !float.IsInfinity(n);
        private static void Axis(string axis) { if (axis != "x" && axis != "y") throw new ArgumentException("UGUI_AXIS_INVALID"); }
    }
}
