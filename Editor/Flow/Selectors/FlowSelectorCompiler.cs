using System;

namespace CodingRiver.UPilot.Flow
{
    public sealed class SelectorCompiler
    {
        /// <summary>
        /// Compiles a selector string.
        /// </summary>
        public SelectorExpression Compile(string selector)
        {
            if (string.IsNullOrWhiteSpace(selector))
            {
                throw new UPilotFlowException(ErrorCodes.SelectorEmpty, "Selector cannot be empty.");
            }

            string text = selector.Trim();
            var expression = new SelectorExpression { Raw = text };
            int index = 0;
            SelectorCombinator pendingCombinator = SelectorCombinator.Self;
            bool sawToken = false;

            while (index < text.Length)
            {
                if (char.IsWhiteSpace(text[index]))
                {
                    index++;
                    if (sawToken)
                    {
                        pendingCombinator = SelectorCombinator.Descendant;
                    }

                    continue;
                }

                if (text[index] == '>')
                {
                    if (!sawToken || index == text.Length - 1)
                    {
                        throw new UPilotFlowException(ErrorCodes.SelectorSyntaxInvalid, $"閫夋嫨鍣ㄨ娉曢敊璇細{selector}");
                    }

                    pendingCombinator = SelectorCombinator.Child;
                    index++;
                    sawToken = false;
                    continue;
                }

                SelectorSegment segment = ParseToken(text, ref index, pendingCombinator);
                expression.Segments.Add(segment);
                pendingCombinator = SelectorCombinator.Self;
                sawToken = true;
            }

            if (expression.Segments.Count == 0)
            {
                throw new UPilotFlowException(ErrorCodes.SelectorSyntaxInvalid, $"閫夋嫨鍣ㄨ娉曢敊璇細{selector}");
            }

            return expression;
        }

        private static SelectorSegment ParseToken(string text, ref int index, SelectorCombinator combinator)
        {
            char prefix = text[index];
            switch (prefix)
            {
                case '#':
                    index++;
                    return new SelectorSegment
                    {
                        Combinator = combinator,
                        TokenType = SelectorTokenType.Id,
                        TokenValue = ReadIdentifier(text, ref index),
                    };
                case '.':
                    index++;
                    return new SelectorSegment
                    {
                        Combinator = combinator,
                        TokenType = SelectorTokenType.Class,
                        TokenValue = ReadIdentifier(text, ref index),
                    };
                case '[':
                    return ParseAttribute(text, ref index, combinator);
                case ':':
                    index++;
                    return new SelectorSegment
                    {
                        Combinator = combinator,
                        TokenType = SelectorTokenType.Pseudo,
                        TokenValue = ReadIdentifier(text, ref index),
                    };
                default:
                    return new SelectorSegment
                    {
                        Combinator = combinator,
                        TokenType = SelectorTokenType.Type,
                        TokenValue = ReadIdentifier(text, ref index),
                    };
            }
        }

        private static SelectorSegment ParseAttribute(string text, ref int index, SelectorCombinator combinator)
        {
            int start = index;
            index++;
            int end = text.IndexOf(']', index);
            if (end < 0)
            {
                throw new UPilotFlowException(ErrorCodes.SelectorSyntaxInvalid, $"閫夋嫨鍣ㄨ娉曢敊璇細{text.Substring(start)}");
            }

            string content = text.Substring(index, end - index);
            string[] parts = content.Split(new[] { '=' }, 2);
            if (parts.Length != 2)
            {
                throw new UPilotFlowException(ErrorCodes.SelectorSyntaxInvalid, $"閫夋嫨鍣ㄨ娉曢敊璇細[{content}]");
            }

            index = end + 1;
            return new SelectorSegment
            {
                Combinator = combinator,
                TokenType = SelectorTokenType.Attribute,
                TokenValue = parts[0].Trim() + "=" + parts[1].Trim(),
            };
        }

        private static string ReadIdentifier(string text, ref int index)
        {
            int start = index;
            while (index < text.Length)
            {
                char ch = text[index];
                if (char.IsWhiteSpace(ch) || ch == '>' || ch == '#' || ch == '.' || ch == '[' || ch == ':')
                {
                    break;
                }

                index++;
            }

            string value = text.Substring(start, index - start);
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new UPilotFlowException(ErrorCodes.SelectorSyntaxInvalid, $"閫夋嫨鍣ㄨ娉曢敊璇細{text}");
            }

            return value;
        }
    }

}
