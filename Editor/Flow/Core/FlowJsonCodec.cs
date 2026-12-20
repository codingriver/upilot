using System;
using System.IO;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;


namespace CodingRiver.UPilot.Flow.Core
{
    /// <summary>The shared strict JSON/XML codec; no Unity APIs or alternate parser path.</summary>
    public static class FlowJsonCodec
    {
        // Cache syntax only by exact immutable text; every caller receives its own tree.
        // Owner identity, schema, provenance, hashes and deadlines remain caller-side checks.
        private const int ArtifactCacheEntries = 256, ArtifactCacheCharacters = 262144, ArtifactCacheItemCharacters = 65536;
        private static readonly object ArtifactCacheLock = new();
        private static readonly Dictionary<string, XElement> ArtifactCache = new(StringComparer.Ordinal);
        private static readonly Queue<string> ArtifactCacheOrder = new();
        private static int _artifactCacheCharacters;

        public static XElement ParseJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) throw new FormatException("Expected nonempty JSON.");
            RequireSingleValue(json);
            try
            {
                using var reader = JsonReaderWriterFactory.CreateJsonReader(Encoding.UTF8.GetBytes(json), XmlDictionaryReaderQuotas.Max);
                var root = ReadTree(reader);
                foreach (var element in root.DescendantsAndSelf())
                {
                    if ((string)element.Attribute("type") == "object")
                    {
                        var names = new HashSet<string>(StringComparer.Ordinal);
                        foreach (var property in element.Elements())
                            if (!names.Add(PropertyName(property))) throw new FormatException("Duplicate JSON property.");
                    }
                    if ((string)element.Attribute("type") == "number"
                        && (element.Value == "NaN" || element.Value.Contains("Infinity")))
                        throw new FormatException("Non-finite JSON number.");
                    // Unity's framework reader materializes null as text, which its writer rejects.
                    if ((string)element.Attribute("type") == "null") element.RemoveNodes();
                }
                return root;
            }
            catch (XmlException ex) { throw new FormatException("Invalid JSON.", ex); }
        }

        // The framework JSON reader emits long escaped strings in many text chunks.
        // Adding each chunk to XElement repeatedly copies the accumulated string.
        private static XElement ReadTree(XmlReader reader)
        {
            XElement root = null;
            var parents = new System.Collections.Generic.Stack<XElement>();
            string firstText = null;
            StringBuilder text = null;
            void FlushText()
            {
                if (firstText == null) return;
                parents.Peek().Add(text == null ? firstText : text.ToString());
                firstText = null; text = null;
            }
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.Element)
                {
                    FlushText();
                    var element = new XElement(XName.Get(reader.LocalName, reader.NamespaceURI));
                    if (reader.MoveToFirstAttribute())
                    {
                        do { element.Add(new XAttribute(XName.Get(reader.LocalName, reader.NamespaceURI), reader.Value)); }
                        while (reader.MoveToNextAttribute());
                        reader.MoveToElement();
                    }
                    if (parents.Count == 0) root = element;
                    else parents.Peek().Add(element);
                    if (!reader.IsEmptyElement) parents.Push(element);
                }
                else if (reader.NodeType == XmlNodeType.EndElement)
                {
                    FlushText();
                    parents.Pop();
                }
                else if (reader.NodeType == XmlNodeType.Text || reader.NodeType == XmlNodeType.CDATA
                    || reader.NodeType == XmlNodeType.Whitespace || reader.NodeType == XmlNodeType.SignificantWhitespace)
                {
                    if (firstText == null) firstText = reader.Value;
                    else (text ??= new StringBuilder(firstText)).Append(reader.Value);
                }
            }
            return root ?? throw new FormatException("Expected a JSON value.");
        }
        public static void ValidateArtifactJson(string json)
            => ParseArtifactJson(json);

        // Return the strictly checked tree so callers can inspect it without reparsing.
        internal static XElement ParseArtifactJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) throw new FormatException("Expected nonempty JSON.");
            bool cacheable = json.Length <= ArtifactCacheItemCharacters;
            if (cacheable)
            {
                XElement cached;
                lock (ArtifactCacheLock) ArtifactCache.TryGetValue(json, out cached);
                // Stored trees are never exposed or mutated, so cloning does not hold the lock.
                if (cached != null) return new XElement(cached);
            }
            new ArtifactSyntax(json).Validate();
            var root = ParseJson(json);
            foreach (var element in root.DescendantsAndSelf().Where(e => (string)e.Attribute("type") == "number"))
                if (!Regex.IsMatch(element.Value, @"\A-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?\z")
                    || !double.TryParse(element.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
                    || !(!double.IsNaN(value) && !double.IsInfinity(value)))
                    throw new FormatException("Invalid or non-finite JSON number.");
            if (cacheable)
            {
                var retained = new XElement(root);
                lock (ArtifactCacheLock)
                {
                    if (!ArtifactCache.ContainsKey(json))
                    {
                        while (ArtifactCache.Count >= ArtifactCacheEntries || _artifactCacheCharacters + json.Length > ArtifactCacheCharacters)
                        {
                            string expired = ArtifactCacheOrder.Dequeue();
                            ArtifactCache.Remove(expired); _artifactCacheCharacters -= expired.Length;
                        }
                        ArtifactCache.Add(json, retained); ArtifactCacheOrder.Enqueue(json);
                        _artifactCacheCharacters += json.Length;
                    }
                }
            }
            return root;
        }

        // The framework XML reader tolerates trailing commas and malformed numeric tokens.
        // Keep strict grammar local to the new artifact entry; existing wire contracts stay unchanged.
        private sealed class ArtifactSyntax
        {
            private readonly string _json;
            private readonly System.Collections.Generic.List<char> _containers = new();
            private int _index;
            private char Current => _index < _json.Length ? _json[_index] : '\0';
            internal ArtifactSyntax(string json) => _json = json;

            internal void Validate()
            {
                ReadValue();
                while (_containers.Count > 0)
                {
                    SkipWhitespace();
                    int top = _containers.Count - 1;
                    char state = _containers[top];
                    bool isObject = state == 'o' || state == 'O';
                    if (Take(isObject ? '}' : ']')) { _containers.RemoveAt(top); continue; }
                    if (state == 'O' || state == 'A') { Need(','); SkipWhitespace(); }
                    _containers[top] = isObject ? 'O' : 'A';
                    if (isObject) { ReadString(); SkipWhitespace(); Need(':'); }
                    ReadValue();
                }
                SkipWhitespace();
                if (_index != _json.Length) Fail();
            }

            private void ReadValue()
            {
                SkipWhitespace();
                if (Take('{')) { _containers.Add('o'); return; }
                if (Take('[')) { _containers.Add('a'); return; }
                if (Current == '"') { ReadString(); return; }
                if (Current == 't') { ReadLiteral("true"); return; }
                if (Current == 'f') { ReadLiteral("false"); return; }
                if (Current == 'n') { ReadLiteral("null"); return; }
                Take('-');
                if (!Take('0')) ReadDigits();
                if (Take('.')) ReadDigits();
                if (Take('e') || Take('E'))
                {
                    if (!Take('+')) Take('-');
                    ReadDigits();
                }
            }

            private void ReadString()
            {
                Need('"');
                while (_index < _json.Length)
                {
                    char value = _json[_index++];
                    if (value == '"') return;
                    if (value < ' ') Fail();
                    if (value != '\\') continue;
                    if (_index == _json.Length) Fail();
                    char escape = _json[_index++];
                    if (escape == 'u')
                    {
                        for (int digit = 0; digit < 4; digit++)
                        {
                            char hex = Current;
                            if (!(IsDigit(hex) || hex >= 'a' && hex <= 'f' || hex >= 'A' && hex <= 'F')) Fail();
                            _index++;
                        }
                    }
                    else if ("\"\\/bfnrt".IndexOf(escape) < 0) Fail();
                }
                Fail();
            }

            private void ReadDigits()
            {
                if (!IsDigit(Current)) Fail();
                do { _index++; } while (IsDigit(Current));
            }
            private void ReadLiteral(string literal)
            {
                if (_json.Length - _index < literal.Length
                    || string.CompareOrdinal(_json, _index, literal, 0, literal.Length) != 0) Fail();
                _index += literal.Length;
            }
            private void SkipWhitespace()
            { while (Current == ' ' || Current == '\t' || Current == '\r' || Current == '\n') _index++; }
            private bool Take(char token)
            {
                if (Current != token) return false;
                _index++; return true;
            }
            private void Need(char token) { if (!Take(token)) Fail(); }
            private static bool IsDigit(char value) => value >= '0' && value <= '9';
            private void Fail() => throw new FormatException("Invalid artifact JSON at position " + _index + ".");
        }

        private static void RequireSingleValue(string json)
        {
            // The framework reader stops at the first root. Check its input boundary, leaving
            // object/array syntax and escaping validation to that reader.
            string text = json.Trim(' ', '\t', '\r', '\n');
            if (text.Length == 0) throw new FormatException("Empty JSON.");
            if (text[0] != '{' && text[0] != '[' && text[0] != '"')
            {
                if (text != "true" && text != "false" && text != "null"
                    && !Regex.IsMatch(text, @"\A-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?\z"))
                    throw new FormatException("Invalid JSON scalar or trailing content.");
                return;
            }
            int depth = 0;
            bool quoted = false, escaped = false;
            for (int i = 0; i < text.Length; i++)
            {
                char value = text[i];
                if (quoted)
                {
                    if (escaped) { escaped = false; continue; }
                    if (value == '\\') { escaped = true; continue; }
                    if (value != '"') continue;
                    quoted = false;
                }
                else if (value == '"') { quoted = true; continue; }
                else if (value == '{' || value == '[') depth++;
                else if (value == '}' || value == ']') depth--;
                if (depth == 0 && !quoted && i != text.Length - 1)
                    throw new FormatException("Trailing content after JSON value.");
            }
            if (quoted || depth != 0) throw new FormatException("Incomplete JSON.");
        }
        public static XElement ParseObject(string json)
        {
            var root = ParseJson(json);
            RequireType(root, "object");
            return root;
        }
        public static string WriteJson(XElement element)
        {
            return FlowJsonValue.WriteNode(element);
        }
        private static string PropertyName(XElement element) => (string)element.Attribute("item") ?? element.Name.LocalName;
        public static void SetProperty(XElement root, string key, XElement value)
        {
            foreach (var old in root.Elements().Where(e => PropertyName(e) == key).ToArray()) old.Remove();
            // The framework JSON/XML mapping supports keys that are not valid XML names.
            var property = new XElement(XName.Get("item", "item"), new XAttribute("item", key),
                new XAttribute("type", (string)value.Attribute("type") ?? "string"), value.Nodes());
            root.Add(property);
        }
        public static void RequireType(XElement element, string type)
        {
            if (element == null || (string)element.Attribute("type") != type)
                throw new FormatException("Expected JSON " + type + ".");
        }
        public static string RequiredString(XElement root, string field, bool nonempty = true)
        {
            var value = root.Element(field);
            RequireType(value, "string");
            if (nonempty && string.IsNullOrWhiteSpace(value.Value)) throw new FormatException(field + " must be nonempty.");
            return value.Value;
        }
    }
}
