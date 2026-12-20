using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>
    /// Determines whether a visual element should be treated as visible.
    /// </summary>
    public static class ElementVisibilityEvaluator
    {
        /// <summary>
        /// Evaluates basic visibility constraints for an element.
        /// </summary>
        public static bool IsVisible(VisualElement element)
        {
            if (element == null || element.panel == null)
            {
                return false;
            }

            return element.resolvedStyle.display != DisplayStyle.None
                && element.resolvedStyle.visibility != Visibility.Hidden
                && element.resolvedStyle.opacity > 0f;
        }
    }
}
