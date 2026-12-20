// -----------------------------------------------------------------------
// UPilot - https://github.com/codingriver/upilot
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using YamlDotNet.Serialization;

namespace CodingRiver.UPilot.Flow.Yaml
{
    /// <summary>
    /// Owns the YAML dependency used by Flow source import and legacy JSON artifacts.
    /// It has no Unity, file, execution, or reporting lifecycle responsibilities.
    /// Parser exceptions propagate unchanged so callers retain their original evidence.
    /// </summary>
    public sealed class FlowYamlCodec
    {
        private readonly IDeserializer _deserializer = new DeserializerBuilder().Build();
        private readonly ISerializer _jsonSerializer = new SerializerBuilder().JsonCompatible().Build();

        public object DeserializeObject(string text) => _deserializer.Deserialize<object>(text);

        public T Deserialize<T>(string text) => _deserializer.Deserialize<T>(text);

        public string SerializeJsonCompatible(object value) => NormalizeJsonOutput(_jsonSerializer.Serialize(value));

        // YamlDotNet 16.3's JSON style still passes through the YAML scalar emitter. That emitter
        // writes YAML-only \N/\L/\P and short control escapes. Convert actual escape tokens only;
        // a literal backslash followed by N, x, etc. must keep its original text and key identity.
        private static string NormalizeJsonOutput(string text)
        {
            var result = new StringBuilder(text.Length);
            var containers = new Stack<char>();
            bool quoted = false;
            char previousToken = '\0';
            for (int index = 0; index < text.Length; index++)
            {
                char character = text[index];
                if (character == '"')
                {
                    quoted = !quoted; result.Append(character);
                    if (!quoted) previousToken = '"';
                    continue;
                }
                if (!quoted)
                {
                    // The YAML emitter marks multiline or long flow-map scalar keys with '?'
                    // even in JSON mode. Remove only that emitted indicator immediately before
                    // a quoted object key. Complex keys and other non-JSON output stay rejected.
                    if (character == '?' && containers.Count > 0 && containers.Peek() == '{'
                        && (previousToken == '{' || previousToken == ',') && NextToken(text, index + 1) == '"') continue;
                    if (character == '{' || character == '[') containers.Push(character);
                    else if ((character == '}' || character == ']') && containers.Count > 0) containers.Pop();
                    if (!JsonWhitespace(character)) previousToken = character;
                    result.Append(character); continue;
                }
                if (character != '\\') { result.Append(character); continue; }
                if (++index >= text.Length) throw new FormatException("YAML JSON scalar has an incomplete escape token.");
                char escape = text[index];
                switch (escape)
                {
                    case '0': result.Append("\\u0000"); break;
                    case 'a': result.Append("\\u0007"); break;
                    case 'v': result.Append("\\u000b"); break;
                    case 'e': result.Append("\\u001b"); break;
                    case 'N': result.Append("\\u0085"); break;
                    case '_': result.Append("\\u00a0"); break;
                    case 'L': result.Append("\\u2028"); break;
                    case 'P': result.Append("\\u2029"); break;
                    case 'x':
                        result.Append("\\u00").Append(Hex(text, ref index, 2));
                        break;
                    case 'U':
                        string scalar = Hex(text, ref index, 8);
                        if (!uint.TryParse(scalar, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint codePoint)
                            || codePoint > 0x10ffff || codePoint >= 0xd800 && codePoint <= 0xdfff)
                            throw new FormatException("YAML JSON scalar has an invalid Unicode code point.");
                        foreach (char unit in char.ConvertFromUtf32((int)codePoint))
                            result.Append("\\u").Append(((int)unit).ToString("x4", CultureInfo.InvariantCulture));
                        break;
                    default:
                        // Standard JSON escapes, including escaped quotes and backslashes, consume
                        // both characters together. They cannot toggle quote state or expose \N.
                        result.Append('\\').Append(escape);
                        break;
                }
            }
            return result.ToString();
        }

        private static char NextToken(string text, int index)
        {
            while (index < text.Length && JsonWhitespace(text[index])) index++;
            return index < text.Length ? text[index] : '\0';
        }
        private static bool JsonWhitespace(char value) => value == ' ' || value == '\r' || value == '\n' || value == '\t';

        private static string Hex(string text, ref int index, int count)
        {
            if (index + count >= text.Length) throw new FormatException("YAML JSON scalar has an incomplete hexadecimal escape.");
            string digits = text.Substring(index + 1, count);
            foreach (char digit in digits)
                if (!(digit >= '0' && digit <= '9' || digit >= 'a' && digit <= 'f' || digit >= 'A' && digit <= 'F'))
                    throw new FormatException("YAML JSON scalar has an invalid hexadecimal escape.");
            index += count;
            return digits;
        }
    }
}
