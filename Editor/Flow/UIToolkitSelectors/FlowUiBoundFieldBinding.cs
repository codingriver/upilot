using System;
using System.Collections.Generic;
using UnityEditor.UIElements;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Shared exact bound-field identity for assertions and mutations; no getter, setter or inference.</summary>
    internal sealed class FlowUiBoundFieldBinding
    {
        private const int MaximumElements = 4096;
        private readonly FlowUiRootBinding _root;
        private readonly VisualElement _scope;
        internal VisualElement Target { get; }
        internal string PropertyPath { get; }
        private FlowUiBoundFieldBinding(FlowUiRootBinding root, VisualElement scope, VisualElement target, string path)
        { _root = root; _scope = scope; Target = target; PropertyPath = path; }
        internal static string ValidatePolicy(string property, string infer)
        {
            // The legacy truthy infer path picked the first matching value or invoked arbitrary getters.
            if (infer != null && !string.Equals(infer, "false", StringComparison.OrdinalIgnoreCase))
                throw new NotSupportedException("FLOW_UI_BOUND_VALUE_INFERENCE_UNSUPPORTED");
            return string.IsNullOrWhiteSpace(property) ? null : property.Trim();
        }
        private static bool AuditedType(Type type) => type == typeof(TextField) || type == typeof(IntegerField)
            || type == typeof(LongField) || type == typeof(FloatField) || type == typeof(DoubleField)
            || type == typeof(Toggle) || type == typeof(Foldout) || type == typeof(Slider)
            || type == typeof(SliderInt) || type == typeof(MinMaxSlider);
        private static bool NonValueBuiltin(Type type) => type == typeof(BindableElement) || type == typeof(PropertyField)
            || type == typeof(Label) || type == typeof(Button) || type == typeof(TextElement);

        private static VisualElement Resolve(VisualElement scope, string path)
        {
            var pending = new Stack<VisualElement>(); pending.Push(scope);
            VisualElement selected = null; int count = 0;
            while (pending.Count != 0)
            {
                if (++count > MaximumElements) throw new NotSupportedException("FLOW_UI_BOUND_VALUE_SEARCH_LIMIT");
                var current = pending.Pop();
                // BindableElement.bindingPath is the concrete non-virtual base string property.
                // Custom IBindable implementations are never called through that interface.
                if (current is BindableElement bindable)
                {
                    if (string.Equals(bindable.bindingPath, path, StringComparison.Ordinal))
                    {
                        var type = current.GetType();
                        if (AuditedType(type))
                        {
                            if (selected != null) throw new InvalidOperationException("FLOW_UI_BOUND_VALUE_AMBIGUOUS");
                            selected = current;
                        }
                        else if (!NonValueBuiltin(type)) throw new NotSupportedException("FLOW_UI_BOUND_VALUE_TARGET_UNSUPPORTED");
                    }
                }
                else if (current is IBindable) throw new NotSupportedException("FLOW_UI_BOUND_VALUE_CUSTOM_BINDABLE_UNSUPPORTED");
                for (int i = current.hierarchy.childCount - 1; i >= 0; i--) pending.Push(current.hierarchy[i]);
            }
            return selected ?? throw new InvalidOperationException("FLOW_UI_BOUND_VALUE_NOT_FOUND");
        }
        internal static FlowUiBoundFieldBinding Freeze(FlowUiRootBinding root, VisualElement scope, string property, string infer)
        {
            if (root == null || scope == null) throw new ArgumentNullException(root == null ? nameof(root) : nameof(scope));
            string path = ValidatePolicy(property, infer); root.RequireTarget(scope);
            if (path == null)
            {
                // Only this exact bound scope supplies an omitted property; never infer from children.
                if (!(scope is BindableElement bindable) || string.IsNullOrWhiteSpace(bindable.bindingPath))
                    throw new NotSupportedException("FLOW_UI_BOUND_VALUE_PROPERTY_REQUIRED");
                path = bindable.bindingPath;
            }
            var target = Resolve(scope, path); root.RequireTarget(target);
            return new FlowUiBoundFieldBinding(root, scope, target, path);
        }
        internal void RequireOriginal()
        {
            _root.RequireTarget(_scope); _root.RequireTarget(Target);
            if (!ReferenceEquals(Resolve(_scope, PropertyPath), Target))
                throw new InvalidOperationException("FLOW_UI_BOUND_VALUE_ORIGINAL_TARGET_CHANGED");
        }
    }
}
