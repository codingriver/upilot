using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>A detached immutable ordered string snapshot. Holds no native target, mutable array or shared bag.</summary>
    public sealed class FlowUiBreadcrumbSnapshot
    {
        public IReadOnlyList<string> Values { get; }
        private FlowUiBreadcrumbSnapshot(string[] values) { Values = Array.AsReadOnly((string[])values.Clone()); }

        /// <summary>Called on the original owner main thread within a committed observation ticket.</summary>
        public static FlowUiBreadcrumbSnapshot Read(FlowUiRootBinding binding, VisualElement target)
        {
            if (binding == null) throw new ArgumentNullException(nameof(binding));
            binding.RequireTarget(target);
            var buttons = target.Query<Button>().ToList().ToArray();
            if (buttons.Length == 0) throw new InvalidOperationException("FLOW_UI_BREADCRUMBS_BUTTONS_REQUIRED");
            // Check all types before reading any text. A custom Button's hidden/virtual getter
            // is never called, and no reflection, object formatter or callback is used.
            foreach (var button in buttons)
            {
                binding.RequireTarget(button);
                if (button.GetType() != typeof(Button)) throw new NotSupportedException("FLOW_UI_BREADCRUMBS_BUTTON_TYPE_UNSUPPORTED");
            }
            var values = new string[buttons.Length];
            for (int index = 0; index < buttons.Length; index++)
            {
                values[index] = FlowUiSelector.ReadText(buttons[index]);
                if (values[index] == null) throw new NotSupportedException("FLOW_UI_BREADCRUMBS_NULL_TEXT_UNSUPPORTED");
            }
            binding.RequireTarget(target);
            return new FlowUiBreadcrumbSnapshot(values);
        }
    }
}
