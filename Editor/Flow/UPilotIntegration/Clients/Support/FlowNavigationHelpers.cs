using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    public static partial class AdvancedActionHelpers
    {
        public static List<string> ReadBreadcrumbsOrThrow(VisualElement element, string actionName)
        {
            List<Button> buttons = element.Query<Button>().ToList();
            if (buttons.Count == 0)
            {
                throw new UPilotFlowException(ErrorCodes.ActionTargetTypeInvalid, $"Action {actionName} target does not contain breadcrumb buttons: {element.GetType().Name}");
            }

            return buttons.Select(button => button.text).ToList();
        }

        public static (Vector2 from, Vector2 to) ResolveScrollerThumbDrag(Scroller scroller, Dictionary<string, string> parameters, string actionName)
        {
            string directionLiteral = parameters.TryGetValue("direction", out string dir) && !string.IsNullOrWhiteSpace(dir)
                ? dir.Trim().ToLowerInvariant()
                : null;

            float ratio = 0.5f;
            if (parameters.TryGetValue("ratio", out string ratioLiteral) && !string.IsNullOrWhiteSpace(ratioLiteral))
            {
                if (!TryParseFloat(ratioLiteral, out ratio) || ratio < 0f || ratio > 1f)
                {
                    throw new UPilotFlowException(ErrorCodes.ActionParameterInvalid, $"Action {actionName} ratio is invalid: {ratioLiteral}");
                }
            }
            else if (!string.IsNullOrWhiteSpace(directionLiteral))
            {
                switch (directionLiteral)
                {
                    case "up":
                    case "left":
                    case "decrease":
                    case "previous":
                        ratio = 0f;
                        break;
                    case "down":
                    case "right":
                    case "increase":
                    case "next":
                        ratio = 1f;
                        break;
                    default:
                        throw new UPilotFlowException(ErrorCodes.ActionParameterInvalid, $"Action {actionName} direction is invalid: {directionLiteral}");
                }
            }

            VisualElement thumb = scroller.Q<VisualElement>(className: "unity-scroller__thumb")
                ?? scroller.Q<VisualElement>(className: "unity-base-slider__dragger")
                ?? scroller.Q<VisualElement>(className: "unity-base-slider__thumb");
            VisualElement track = scroller.Q<VisualElement>(className: "unity-scroller__track")
                ?? scroller.Q<VisualElement>(className: "unity-base-slider__tracker")
                ?? scroller.Q<VisualElement>(className: "unity-base-slider__track");
            if (thumb == null || track == null)
            {
                throw new UPilotFlowException(ErrorCodes.ActionTargetTypeInvalid, $"Action {actionName} could not locate scroller thumb or track.");
            }

            Vector2 fromPos = thumb.worldBound.center;
            Rect trackRect = track.worldBound;
            Vector2 toPos = scroller.direction == SliderDirection.Horizontal
                ? new Vector2(Mathf.Lerp(trackRect.xMin, trackRect.xMax, ratio), fromPos.y)
                : new Vector2(fromPos.x, Mathf.Lerp(trackRect.yMin, trackRect.yMax, ratio));

            return (fromPos, toPos);
        }

        public static float ResolveScrollerTargetValue(Scroller scroller, Dictionary<string, string> parameters, string actionName)
        {
            string directionLiteral = parameters.TryGetValue("direction", out string dir) && !string.IsNullOrWhiteSpace(dir)
                ? dir.Trim().ToLowerInvariant()
                : null;
            float ratio = 0.5f;
            if (parameters.TryGetValue("ratio", out string ratioLiteral) && !string.IsNullOrWhiteSpace(ratioLiteral))
            {
                if (!TryParseFloat(ratioLiteral, out ratio) || ratio < 0f || ratio > 1f)
                    throw new UPilotFlowException(ErrorCodes.ActionParameterInvalid, $"Action {actionName} ratio is invalid: {ratioLiteral}");
            }
            else if (!string.IsNullOrWhiteSpace(directionLiteral))
            {
                ratio = directionLiteral switch
                {
                    "up" or "left" or "decrease" or "previous" => 0f,
                    "down" or "right" or "increase" or "next" => 1f,
                    _ => throw new UPilotFlowException(ErrorCodes.ActionParameterInvalid, $"Action {actionName} direction is invalid: {directionLiteral}"),
                };
            }
            return Mathf.Lerp(scroller.lowValue, scroller.highValue, ratio);
        }
    }
}
