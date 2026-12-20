using System;
using System.Collections.Generic;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>One exact bound builtin field under the original root. No inference, custom getter or setter.</summary>
    public sealed class FlowUiBoundValueAssertion
    {
        private readonly FlowUiBoundFieldBinding _field;
        private readonly FlowUiValueBinding _value;
        public string PropertyPath => _field.PropertyPath;
        private FlowUiBoundValueAssertion(FlowUiBoundFieldBinding field, string expected)
        {
            _field = field;
            _value = FlowUiValueBinding.Freeze(field.Target, "assert_value", new Dictionary<string, string> { ["expected"] = expected });
        }
        public static string ValidatePolicy(string property, string infer) => FlowUiBoundFieldBinding.ValidatePolicy(property, infer);
        public static FlowUiBoundValueAssertion Freeze(FlowUiRootBinding root, VisualElement scope, string property, string expected, string infer = null)
        {
            if (root == null || scope == null || expected == null) throw new ArgumentNullException(root == null ? nameof(root) : scope == null ? nameof(scope) : nameof(expected));
            return new FlowUiBoundValueAssertion(FlowUiBoundFieldBinding.Freeze(root, scope, property, infer), expected);
        }
        public bool Matches()
        {
            _field.RequireOriginal();
            return _value.MatchesExpected();
        }
    }
}
