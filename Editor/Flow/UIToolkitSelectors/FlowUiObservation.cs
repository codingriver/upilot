using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>A bound live root/panel credential. It owns no window, simulator, resource state or timeout.</summary>
    public sealed class FlowUiRootBinding
    {
        public VisualElement Root { get; }
        private readonly IPanel _panel;
        public FlowUiRootBinding(VisualElement root)
        {
            if (root?.panel == null) throw new InvalidOperationException("FLOW_UI_ROOT_NOT_ATTACHED");
            Root = root; _panel = root.panel;
        }
        public void RequireCurrent(VisualElement currentRoot)
        {
            if (!ReferenceEquals(Root, currentRoot) || Root.panel == null || !ReferenceEquals(Root.panel, _panel))
                throw new InvalidOperationException("FLOW_UI_ROOT_OR_PANEL_STALE");
        }
        public void RequireTarget(VisualElement target)
        {
            RequireCurrent(Root);
            if (target == null || !ReferenceEquals(target.panel, _panel) || !Contains(Root, target))
                throw new InvalidOperationException("FLOW_UI_TARGET_STALE");
        }
        public VisualElement FocusedTarget()
        {
            RequireCurrent(Root);
            var focused = _panel.focusController?.focusedElement as VisualElement;
            if (focused == null) return null;
            RequireTarget(focused);
            return focused;
        }
        public bool HasFocus(VisualElement target)
        {
            RequireTarget(target); FlowUiSelector.RequireAuditedFocusTarget(target);
            // This is the original provider-bound panel, never a target's virtual controller getter.
            var focused = _panel.focusController?.focusedElement as VisualElement;
            return ReferenceEquals(focused, target) || focused != null && Contains(target, focused);
        }
        public static bool Contains(VisualElement root, VisualElement target)
        {
            for (var current = target; current != null; current = current.parent)
                if (ReferenceEquals(current, root)) return true;
            return false;
        }
    }

    /// <summary>Bounded-root selectors and audited typed reads. No global panel search, arbitrary getter, input or callback.</summary>
    public sealed class FlowUiSelector
    {
        private sealed class Group
        {
            internal SelectorCombinator Combinator;
            internal readonly List<SelectorSegment> Tokens = new();
        }
        private readonly Group[] _groups;
        private readonly string _scopeAnchor;
        public FlowUiSelector(string selector)
        {
            string anchor = selector?.Trim();
            if (anchor == ":root" || anchor == ":focused")
            {
                _scopeAnchor = anchor;
                _groups = Array.Empty<Group>();
                return;
            }
            var expression = new SelectorCompiler().Compile(selector);
            var groups = new List<Group>();
            foreach (var token in expression.Segments)
            {
                ValidateToken(token);
                if (groups.Count == 0 || token.Combinator != SelectorCombinator.Self)
                    groups.Add(new Group { Combinator = token.Combinator });
                groups[groups.Count - 1].Tokens.Add(token);
            }
            _groups = groups.ToArray();
        }
        private static string[] Attribute(SelectorSegment token)
        {
            var parts = token.TokenValue.Split(new[] { '=' }, 2);
            if (parts.Length != 2) throw new FormatException("FLOW_UI_SELECTOR_ATTRIBUTE_INVALID");
            return new[] { parts[0].Trim(), parts[1].Trim().Trim('\'', '"') };
        }
        private static void ValidateToken(SelectorSegment token)
        {
            if (token.TokenType == SelectorTokenType.Attribute)
            {
                var parts = Attribute(token);
                if (parts[0] != "name" && parts[0] != "tooltip")
                    throw new NotSupportedException("FLOW_UI_SELECTOR_ATTRIBUTE_UNSUPPORTED:" + parts[0]);
            }
            else if (token.TokenType == SelectorTokenType.Pseudo && token.TokenValue != "first-child")
                throw new NotSupportedException("FLOW_UI_SELECTOR_PSEUDO_UNSUPPORTED:" + token.TokenValue);
            if (token.TokenType == SelectorTokenType.Type && token.TokenValue.Any(c => !char.IsLetterOrDigit(c) && c != '_'))
                throw new NotSupportedException("FLOW_UI_SELECTOR_TYPE_UNSUPPORTED");
        }
        public IReadOnlyList<VisualElement> Find(FlowUiRootBinding binding)
        {
            if (binding == null) throw new ArgumentNullException(nameof(binding));
            binding.RequireCurrent(binding.Root);
            if (_scopeAnchor == ":root") return new[] { binding.Root };
            if (_scopeAnchor == ":focused")
            {
                var focused = binding.FocusedTarget();
                return focused == null ? Array.Empty<VisualElement>() : new[] { focused };
            }
            return VisualElementQueryAdapter.QueryAll(binding.Root)
                .Where(element => Matches(element, _groups.Length - 1, binding.Root)).ToArray();
        }
        private bool Matches(VisualElement element, int index, VisualElement root)
        {
            if (element == null || !FlowUiRootBinding.Contains(root, element)
                || !_groups[index].Tokens.All(token => MatchesToken(element, token))) return false;
            if (index == 0) return true;
            if (ReferenceEquals(element, root)) return false;
            if (_groups[index].Combinator == SelectorCombinator.Child) return Matches(element.parent, index - 1, root);
            for (var parent = element.parent; parent != null && FlowUiRootBinding.Contains(root, parent); parent = parent.parent)
            {
                if (Matches(parent, index - 1, root)) return true;
                if (ReferenceEquals(parent, root)) break;
            }
            return false;
        }
        private static bool MatchesToken(VisualElement element, SelectorSegment token)
        {
            switch (token.TokenType)
            {
                case SelectorTokenType.Id: return string.Equals(element.name, token.TokenValue, StringComparison.Ordinal);
                case SelectorTokenType.Class: return element.ClassListContains(token.TokenValue);
                case SelectorTokenType.Type: return string.Equals(element.GetType().Name, token.TokenValue, StringComparison.Ordinal);
                case SelectorTokenType.Pseudo: return element.parent != null && element.parent.childCount > 0 && ReferenceEquals(element.parent[0], element);
                case SelectorTokenType.Attribute:
                    var attribute = Attribute(token);
                    return string.Equals(attribute[0] == "name" ? element.name : element.tooltip, attribute[1], StringComparison.Ordinal);
                default: throw new NotSupportedException("FLOW_UI_SELECTOR_TOKEN_UNSUPPORTED");
            }
        }
        public static VisualElement Unique(IReadOnlyList<VisualElement> elements)
        {
            if (elements.Count > 1) throw new InvalidOperationException("FLOW_UI_TARGET_AMBIGUOUS");
            return elements.Count == 0 ? null : elements[0];
        }
        public static void RequireAuditedFocusTarget(VisualElement element)
        {
            if (element == null) throw new ArgumentNullException(nameof(element));
            var type = element.GetType();
            if (type != typeof(VisualElement) && type != typeof(Label) && type != typeof(Button)
                && type != typeof(TextElement) && type != typeof(TextField))
                throw new NotSupportedException("FLOW_UI_TYPED_FOCUS_TARGET_UNSUPPORTED:" + type.FullName);
        }
        public static bool IsFocusable(VisualElement element)
        {
            RequireAuditedFocusTarget(element);
            return element.focusable;
        }
        public static string ReadText(VisualElement element)
        {
            if (element == null) throw new ArgumentNullException(nameof(element));
            var type = element.GetType();
            if (type == typeof(Label) || type == typeof(Button) || type == typeof(TextElement)) return ((TextElement)element).text;
            if (type == typeof(TextField)) return ((TextField)element).value;
            throw new NotSupportedException("FLOW_UI_TYPED_TEXT_READER_UNSUPPORTED:" + type.FullName);
        }
    }
}
