using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>
    /// Finds and waits for UI Toolkit elements.
    /// </summary>
    public sealed class ElementFinder
    {
        public bool EnableVerboseLog
        {
            get => FlowJournal.EffectiveLevel == FlowDiagnosticLevel.Debug;
            [System.Obsolete("Set the project log level in UPilot maintenance settings.")] set { }
        }

        private static string RootInfo(VisualElement root)
        {
            if (root == null) return "(null)";
            string name = string.IsNullOrEmpty(root.name) ? "" : $"#{root.name}";
            return $"{root.GetType().Name}{name}";
        }

        /// <summary>
        /// Finds the first matching element within the supplied root, without searching other panels.
        /// </summary>
        public FindResult Find(SelectorExpression selector, VisualElement root, bool requireVisible = true)
        {
            if (selector == null)
            {
                throw new UPilotFlowException(ErrorCodes.SelectorEmpty, "选择器不能为空");
            }

            if (root == null)
            {
                throw new UPilotFlowException(ErrorCodes.RootElementMissing, $"根节点不存在，无法查找 {selector.Raw}");
            }

            if (EnableVerboseLog)
                Codingriver.Logger.Debug($"[UPilot Flow][Locators] 查找元素 选择器={selector.Raw} 范围={RootInfo(root)} 要求可见={requireVisible}");

            VisualElement element = TryFastPath(selector, root, requireVisible);
            if (element == null)
            {
                foreach (VisualElement candidate in VisualElementQueryAdapter.QueryAll(root))
                {
                    if (!Matches(selector, candidate, root))
                    {
                        continue;
                    }

                    if (requireVisible && !ElementVisibilityEvaluator.IsVisible(candidate))
                    {
                        continue;
                    }

                    element = candidate;
                    break;
                }
            }

            if (element != null)
            {
                if (EnableVerboseLog)
                    Codingriver.Logger.Debug($"[UPilot Flow][Locators] 找到元素 {element.GetType().Name + "#" + element.name} 选择器={selector.Raw}");
                return new FindResult
                {
                    Element = element,
                    FoundAtMs = 0,
                };
            }

            if (EnableVerboseLog)
                Codingriver.Logger.Debug($"[UPilot Flow][Locators] 未找到元素 选择器={selector.Raw} 范围={RootInfo(root)}");
            return new FindResult();
        }

        /// <summary>
        /// Waits for the first matching element to appear.
        /// </summary>
        public Task<FindResult> WaitForElementAsync(SelectorExpression selector, VisualElement root, WaitOptions options, CancellationToken cancellationToken)
        {
            if (root == null)
            {
                throw new UPilotFlowException(ErrorCodes.RootElementMissing, $"根节点不存在，无法查找 {selector?.Raw}");
            }

            if (selector == null)
            {
                throw new UPilotFlowException(ErrorCodes.SelectorEmpty, "选择器不能为空");
            }

            if (options == null || options.TimeoutMs < 100 || options.TimeoutMs > 600000)
            {
                throw new UPilotFlowException(ErrorCodes.FlowRunOptionsInvalid, $"等待超时值非法：{options?.TimeoutMs}");
            }

            if (options.PollIntervalMs < 16 || options.PollIntervalMs > 1000)
            {
                throw new UPilotFlowException(ErrorCodes.FlowRunOptionsInvalid, "轮询间隔不能小于 16ms");
            }

            return WaitForElementCoreAsync(selector, root, options, cancellationToken);
        }

        private async Task<FindResult> WaitForElementCoreAsync(SelectorExpression selector, VisualElement root, WaitOptions options, CancellationToken cancellationToken)
        {
            DateTimeOffset startedAt = DateTimeOffset.UtcNow;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (root.panel == null)
                {
                    throw new UPilotFlowException(ErrorCodes.ElementDisposedDuringQuery, $"元素树已释放：{selector.Raw}");
                }

                FindResult result = Find(selector, root, options.RequireVisible);
                if (result.Element != null)
                {
                    result.FoundAtMs = UPilotFlowUtility.DurationMs(startedAt, DateTimeOffset.UtcNow);
                    return result;
                }

                int elapsedMs = UPilotFlowUtility.DurationMs(startedAt, DateTimeOffset.UtcNow);
                if (elapsedMs >= options.TimeoutMs)
                {
                    throw new UPilotFlowException(ErrorCodes.ElementWaitTimeout, $"等待元素超时：{selector.Raw}，超时 {options.TimeoutMs}ms");
                }

                await EditorAsyncUtility.DelayAsync(options.PollIntervalMs, cancellationToken);
            }
        }

        /// <summary>
        /// Checks whether the selector currently matches an element.
        /// </summary>
        public bool Exists(SelectorExpression selector, VisualElement root, bool requireVisible = true)
        {
            bool exists = Find(selector, root, requireVisible).Element != null;
            if (EnableVerboseLog)
                Codingriver.Logger.Debug($"[UPilot Flow][Locators] 检查存在 选择器={selector?.Raw} => {exists}");
            return exists;
        }

        private static VisualElement TryFastPath(SelectorExpression selector, VisualElement root, bool requireVisible)
        {
            if (selector.Segments.Count != 1)
            {
                return null;
            }

            SelectorSegment segment = selector.Segments[0];
            VisualElement candidate = null;
            switch (segment.TokenType)
            {
                case SelectorTokenType.Id:
                    if (root.name == segment.TokenValue)
                    {
                        candidate = root;
                    }
                    else
                    {
                        candidate = root.Q(segment.TokenValue);
                    }

                    break;
                case SelectorTokenType.Class:
                    if (root.ClassListContains(segment.TokenValue))
                    {
                        candidate = root;
                    }
                    else
                    {
                        candidate = root.Query<VisualElement>(className: segment.TokenValue).First();
                    }

                    break;
                case SelectorTokenType.Type:
                    foreach (VisualElement element in VisualElementQueryAdapter.QueryAll(root))
                    {
                        if (MatchesType(element, segment.TokenValue))
                        {
                            candidate = element;
                            break;
                        }
                    }

                    break;
            }

            if (candidate != null && (!requireVisible || ElementVisibilityEvaluator.IsVisible(candidate)))
            {
                return candidate;
            }

            return null;
        }

        private static bool Matches(SelectorExpression expression, VisualElement candidate, VisualElement root)
        {
            List<SelectorGroup> groups = SelectorGroup.Create(expression);
            if (groups.Count == 0 || !MatchesGroup(candidate, groups[groups.Count - 1]))
            {
                return false;
            }

            VisualElement cursor = candidate;
            for (int groupIndex = groups.Count - 2; groupIndex >= 0; groupIndex--)
            {
                if (cursor == root) return false;
                SelectorCombinator relation = groups[groupIndex + 1].CombinatorFromPrevious;
                if (relation == SelectorCombinator.Child)
                {
                    cursor = cursor.parent;
                    if (cursor == null || !MatchesGroup(cursor, groups[groupIndex]))
                    {
                        return false;
                    }

                    continue;
                }

                VisualElement ancestor = cursor.parent;
                VisualElement matchedAncestor = null;
                while (ancestor != null)
                {
                    if (MatchesGroup(ancestor, groups[groupIndex]))
                    {
                        matchedAncestor = ancestor;
                        break;
                    }

                    if (ancestor == root) break;
                    ancestor = ancestor.parent;
                }

                if (matchedAncestor == null)
                {
                    return false;
                }

                cursor = matchedAncestor;
            }

            return true;
        }

        private static bool MatchesGroup(VisualElement element, SelectorGroup group)
        {
            foreach (SelectorSegment token in group.Tokens)
            {
                switch (token.TokenType)
                {
                    case SelectorTokenType.Id:
                        if (!string.Equals(element.name, token.TokenValue, StringComparison.Ordinal))
                        {
                            return false;
                        }

                        break;
                    case SelectorTokenType.Class:
                        if (!element.ClassListContains(token.TokenValue))
                        {
                            return false;
                        }

                        break;
                    case SelectorTokenType.Type:
                        if (!MatchesType(element, token.TokenValue))
                        {
                            return false;
                        }

                        break;
                    case SelectorTokenType.Attribute:
                        if (!MatchesAttribute(element, token.TokenValue))
                        {
                            return false;
                        }

                        break;
                    case SelectorTokenType.Pseudo:
                        if (!MatchesPseudo(element, token.TokenValue))
                        {
                            return false;
                        }

                        break;
                }
            }

            return true;
        }

        private static bool MatchesType(VisualElement element, string typeName)
        {
            Type type = element.GetType();
            while (type != null)
            {
                if (string.Equals(type.Name, typeName, StringComparison.Ordinal))
                {
                    return true;
                }

                type = type.BaseType;
            }

            return false;
        }

        private static bool MatchesAttribute(VisualElement element, string tokenValue)
        {
            string[] parts = tokenValue.Split(new[] { '=' }, 2);
            if (parts.Length != 2)
            {
                return false;
            }

            string attribute = parts[0];
            string expected = parts[1];
            switch (attribute)
            {
                case "name":
                    return string.Equals(element.name, expected, StringComparison.Ordinal);
                case "tooltip":
                    return string.Equals(element.tooltip, expected, StringComparison.Ordinal);
                default:
                    if (attribute.StartsWith("data-", StringComparison.Ordinal))
                    {
                        if (element.userData is IDictionary<string, object> objectMap && objectMap.TryGetValue(attribute, out object objectValue))
                        {
                            return string.Equals(objectValue?.ToString(), expected, StringComparison.Ordinal);
                        }

                        if (element.userData is IDictionary<string, string> stringMap && stringMap.TryGetValue(attribute, out string stringValue))
                        {
                            return string.Equals(stringValue, expected, StringComparison.Ordinal);
                        }
                    }

                    return false;
            }
        }

        private static bool MatchesPseudo(VisualElement element, string tokenValue)
        {
            if (string.Equals(tokenValue, "first-child", StringComparison.Ordinal))
            {
                return element.parent != null && element.parent.IndexOf(element) == 0;
            }

            return false;
        }

        private sealed class SelectorGroup
        {
            public SelectorCombinator CombinatorFromPrevious = SelectorCombinator.Self;
            public List<SelectorSegment> Tokens = new List<SelectorSegment>();

            public static List<SelectorGroup> Create(SelectorExpression expression)
            {
                var groups = new List<SelectorGroup>();
                SelectorGroup current = null;
                foreach (SelectorSegment segment in expression.Segments)
                {
                    if (current == null || segment.Combinator != SelectorCombinator.Self)
                    {
                        current = new SelectorGroup
                        {
                            CombinatorFromPrevious = groups.Count == 0 ? SelectorCombinator.Self : segment.Combinator,
                        };
                        groups.Add(current);
                    }

                    current.Tokens.Add(segment);
                }

                return groups;
            }
        }
    }
}
