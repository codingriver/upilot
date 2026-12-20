using System;
using System.Globalization;
using System.Text;

namespace CodingRiver.UPilot.Flow.Core
{
    /// <summary>Allocation-bounded syntax and Unicode guard before the existing JSON/XML reader.</summary>
    internal static class FlowCheckpointJsonPreflight
    {
        internal const int MaximumUtf8Bytes = 64 * 1024 * 1024;
        internal const int MaximumDepth = 64;
        internal const int MaximumNodes = 262144;
        internal const int MaximumCollection = 65536;
        internal const int MaximumStringCharacters = 64 * 1024 * 1024;

        private const string Bytes = "FLOW_CHECKPOINT_JSON_BYTES";
        private const string Unicode = "FLOW_CHECKPOINT_JSON_UNICODE";
        private const string Syntax = "FLOW_CHECKPOINT_JSON_SYNTAX";
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        internal static void Validate(string json) => Validate(json, false);

        // Every number in the closed checkpoint DTO graph is int, long or numeric status.
        // Reject fraction/exponent source forms before the framework can normalize a lexeme.
        internal static void Validate(string json, bool integerNumbersOnly)
        {
            if (json == null) throw new FormatException(Syntax + ": Expected a JSON value.");
            // UTF8 uses at least one byte per UTF16 code unit, including valid astral pairs.
            // This cheap bound also keeps GetByteCount's int result below overflow.
            if (json.Length > MaximumUtf8Bytes)
                throw new FormatException(Bytes + ": Raw JSON exceeds the UTF8 byte limit.");
            if (json.Length > 0 && json[0] == '\uFEFF')
                throw new FormatException("FLOW_CHECKPOINT_JSON_BOM: A source BOM is not allowed.");
            int bytes;
            try { bytes = StrictUtf8.GetByteCount(json); }
            catch (EncoderFallbackException failure)
            {
                // Never let the downstream framework reader's replacement encoder rewrite source.
                throw new FormatException(Unicode + ": Source JSON is not strict UTF8 encodable.", failure);
            }
            if (bytes > MaximumUtf8Bytes)
                throw new FormatException(Bytes + ": Raw JSON exceeds the UTF8 byte limit.");
            new Scanner(json, integerNumbersOnly).Validate();
        }

        // This reader tracks only offsets and budgets. It does not construct values, names,
        // substrings, a DOM or DTOs. The existing parser still owns duplicate/property mapping.
        private sealed class Scanner
        {
            private readonly string _json;
            private readonly bool _integerNumbersOnly;
            private int _index;
            private int _nodes;
            private long _valueStringCharacters;
            private char Current => _index < _json.Length ? _json[_index] : '\0';

            internal Scanner(string json, bool integerNumbersOnly)
            { _json = json; _integerNumbersOnly = integerNumbersOnly; }

            internal void Validate()
            {
                ReadValue(0);
                SkipWhitespace();
                if (_index != _json.Length) Fail(Syntax);
            }

            private void ReadValue(int depth)
            {
                if (depth > MaximumDepth) Fail("FLOW_CHECKPOINT_JSON_DEPTH");
                if (++_nodes > MaximumNodes) Fail("FLOW_CHECKPOINT_JSON_NODES");
                SkipWhitespace();
                switch (Current)
                {
                    case '{': ReadObject(depth); return;
                    case '[': ReadArray(depth); return;
                    case '"': ReadString(true); return;
                    case 't': ReadLiteral("true"); return;
                    case 'f': ReadLiteral("false"); return;
                    case 'n': ReadLiteral("null"); return;
                    default: ReadNumber(); return;
                }
            }

            private void ReadObject(int depth)
            {
                Need('{'); SkipWhitespace();
                if (Take('}')) return;
                int entries = 0;
                while (true)
                {
                    if (++entries > MaximumCollection) Fail("FLOW_CHECKPOINT_JSON_COLLECTION");
                    // Property names are syntax strings, not graph values or value-string budget.
                    ReadString(false); SkipWhitespace(); Need(':');
                    ReadValue(depth + 1); SkipWhitespace();
                    if (Take('}')) return;
                    Need(','); SkipWhitespace();
                }
            }

            private void ReadArray(int depth)
            {
                Need('['); SkipWhitespace();
                if (Take(']')) return;
                int entries = 0;
                while (true)
                {
                    if (++entries > MaximumCollection) Fail("FLOW_CHECKPOINT_JSON_COLLECTION");
                    ReadValue(depth + 1); SkipWhitespace();
                    if (Take(']')) return;
                    Need(','); SkipWhitespace();
                }
            }

            private void ReadString(bool value)
            {
                Need('"');
                bool pendingHighSurrogate = false;
                while (_index < _json.Length)
                {
                    if (Take('"'))
                    {
                        if (pendingHighSurrogate) Fail(Unicode);
                        return;
                    }
                    char unit = ReadStringUnit();
                    // Pair decoded UTF16 units, regardless of whether each unit came from raw
                    // source or an escape. Raw-source encodability was independently checked above.
                    if (char.IsHighSurrogate(unit))
                    {
                        if (pendingHighSurrogate) Fail(Unicode);
                        pendingHighSurrogate = true;
                    }
                    else if (char.IsLowSurrogate(unit))
                    {
                        if (!pendingHighSurrogate) Fail(Unicode);
                        pendingHighSurrogate = false;
                    }
                    else if (pendingHighSurrogate) Fail(Unicode);
                    if (value && ++_valueStringCharacters > MaximumStringCharacters)
                        Fail("FLOW_CHECKPOINT_JSON_STRING");
                }
                Fail(Syntax);
            }

            private char ReadStringUnit()
            {
                char unit = _json[_index++];
                if (unit < 0x20) Fail(Syntax);
                if (unit != '\\') return unit;
                if (_index == _json.Length) Fail(Syntax);
                char escape = _json[_index++];
                switch (escape)
                {
                    case '"': return '"';
                    case '\\': return '\\';
                    case '/': return '/';
                    case 'b': return '\b';
                    case 'f': return '\f';
                    case 'n': return '\n';
                    case 'r': return '\r';
                    case 't': return '\t';
                    case 'u':
                        if (_json.Length - _index < 4) Fail(Syntax);
                        int code = 0;
                        for (int digit = 0; digit < 4; digit++)
                        {
                            int hex = Hex(_json[_index++]);
                            if (hex < 0) Fail(Syntax);
                            code = (code << 4) | hex;
                        }
                        return (char)code;
                    default: Fail(Syntax); return '\0';
                }
            }

            private void ReadNumber()
            {
                Take('-');
                if (Take('0'))
                {
                    if (IsDigit(Current)) Fail(Syntax);
                }
                else
                {
                    if (Current < '1' || Current > '9') Fail(Syntax);
                    ReadDigits();
                }
                if (_integerNumbersOnly && (Current == '.' || Current == 'e' || Current == 'E'))
                    Fail("FLOW_CHECKPOINT_JSON_INTEGER");
                if (Take('.')) ReadDigits();
                if (Take('e') || Take('E'))
                {
                    if (!Take('+')) Take('-');
                    ReadDigits();
                }
            }

            private void ReadDigits()
            {
                int start = _index;
                while (_index < _json.Length && IsDigit(_json[_index])) _index++;
                if (_index == start) Fail(Syntax);
            }

            private void ReadLiteral(string literal)
            {
                if (_json.Length - _index < literal.Length) Fail(Syntax);
                for (int index = 0; index < literal.Length; index++)
                    if (_json[_index++] != literal[index]) Fail(Syntax);
            }

            private void SkipWhitespace()
            {
                while (_index < _json.Length)
                {
                    char value = _json[_index];
                    if (value != ' ' && value != '\t' && value != '\n' && value != '\r') return;
                    _index++;
                }
            }

            private bool Take(char value)
            {
                if (_index == _json.Length || _json[_index] != value) return false;
                _index++; return true;
            }
            private void Need(char value) { if (!Take(value)) Fail(Syntax); }
            private void Fail(string code)
                => throw new FormatException(code + ": Invalid JSON or limit exceeded at UTF16 offset "
                    + _index.ToString(CultureInfo.InvariantCulture) + ".");
            private static bool IsDigit(char value) => value >= '0' && value <= '9';
            private static int Hex(char value)
                => value >= '0' && value <= '9' ? value - '0'
                    : value >= 'a' && value <= 'f' ? value - 'a' + 10
                    : value >= 'A' && value <= 'F' ? value - 'A' + 10 : -1;
        }
    }
}
