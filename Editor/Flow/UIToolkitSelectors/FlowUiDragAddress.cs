using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>One pure legacy selector or non-negative integer panel-space coordinate address.</summary>
    public sealed class FlowUiDragAddress
    {
        public FlowUiSelector Selector { get; }
        public Vector2? Coordinate { get; }
        public string Literal { get; }
        public FlowUiDragAddress(string literal)
        {
            if (string.IsNullOrWhiteSpace(literal)) throw new FormatException("FLOW_UI_DRAG_ADDRESS_REQUIRED");
            Literal = literal;
            var pieces = literal.Split(',');
            if (pieces.Length == 2 && int.TryParse(pieces[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int x)
                && int.TryParse(pieces[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int y) && x >= 0 && y >= 0)
                Coordinate = new Vector2(x, y);
            else Selector = new FlowUiSelector(literal);
        }
        public void RequireCoordinateBounds(FlowUiRootBinding root)
        {
            if (!Coordinate.HasValue) return;
            root.RequireCurrent(root.Root);
            if (!root.Root.worldBound.Contains(Coordinate.Value))
                throw new InvalidOperationException("FLOW_UI_DRAG_COORDINATE_OUTSIDE_OWNED_ROOT");
        }
        public IReadOnlyList<VisualElement> Find(FlowUiRootBinding root)
        {
            if (root == null) throw new ArgumentNullException(nameof(root));
            if (Selector != null) return Selector.Find(root);
            RequireCoordinateBounds(root);
            // Pick on the original bound panel only, and never escape its exact provider root.
            var element = root.Root.panel.Pick(Coordinate.Value);
            if (element == null) return Array.Empty<VisualElement>();
            root.RequireTarget(element);
            return new[] { element };
        }
        public Vector2 Point(FlowUiRootBinding root, VisualElement target)
        {
            root.RequireTarget(target); RequireCoordinateBounds(root);
            return Coordinate ?? target.worldBound.center;
        }
    }
}
