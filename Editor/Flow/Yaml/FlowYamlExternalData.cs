using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using CodingRiver.UPilot.Flow.Core;

namespace CodingRiver.UPilot.Flow.Yaml
{
    /// <summary>Caller-supplied bytes and their explicit identity. This is not proof of a disk read or file freshness.</summary>
    public sealed class FlowYamlExternalDataReceipt
    {
        private readonly byte[] _bytes;
        public string ResolvedPath { get; }
        public string ExpectedSha256 { get; }
        public byte[] GetBytes() => (byte[])_bytes.Clone();
        public FlowYamlExternalDataReceipt(string resolvedPath, byte[] bytes, string expectedSha256)
        {
            ResolvedPath = resolvedPath;
            ExpectedSha256 = expectedSha256;
            _bytes = (byte[])(bytes ?? throw new ArgumentNullException(nameof(bytes))).Clone();
        }
    }

    /// <summary>Exact accepted content identity. Raw bytes, including a BOM, are detached and retained.</summary>
    public sealed class FlowYamlFrozenExternalData
    {
        private readonly byte[] _bytes;
        public string Format { get; }
        public string AuthoredPath { get; }
        public string ResolvedPath { get; }
        public string RawSha256 { get; }
        public int ByteLength => _bytes.Length;
        public byte[] GetBytes() => (byte[])_bytes.Clone();
        internal FlowYamlFrozenExternalData(string format, string authoredPath, string resolvedPath, byte[] bytes, string hash)
        {
            Format = format; AuthoredPath = authoredPath; ResolvedPath = resolvedPath; RawSha256 = hash;
            _bytes = (byte[])bytes.Clone();
        }
    }

    internal static class FlowYamlExternalData
    {
        internal const int MaxBytes = 4 * 1024 * 1024;

        internal static FlowYamlFrozenExternalData Freeze(string sourcePath, string authoredPath, string format,
            string yamlPath, FlowYamlExternalDataReceipt receipt)
        {
            string resolved;
            try
            {
                if (string.IsNullOrWhiteSpace(authoredPath) || authoredPath.IndexOf('\0') >= 0)
                    throw new ArgumentException("External data path must be nonempty and contain no NUL.");
                if (Absolute(authoredPath)) resolved = Path.GetFullPath(authoredPath);
                else
                {
                    // Root-relative and drive-relative forms are not relative to the YAML document.
                    if (Path.IsPathRooted(authoredPath) || HasDrivePrefix(authoredPath) || !Absolute(sourcePath))
                        throw new ArgumentException("Relative data requires a fully qualified YAML sourcePath; root/drive-relative forms are unsupported.");
                    string fullSource = Path.GetFullPath(sourcePath);
                    if (string.IsNullOrEmpty(Path.GetFileName(fullSource)))
                        throw new ArgumentException("sourcePath must identify a document rather than a directory root.");
                    resolved = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(fullSource), authoredPath));
                }
                if (!Absolute(receipt.ResolvedPath)
                    || !string.Equals(resolved, Path.GetFullPath(receipt.ResolvedPath), StringComparison.Ordinal))
                    throw new ArgumentException("Frozen receipt path does not match the exact source-relative data identity.");
            }
            catch (Exception exception)
            {
                throw new FlowYamlImportFailure("FLOW_YAML_EXTERNAL_PATH_INVALID", yamlPath,
                    "External path identity is missing or mismatched; no CWD lookup is performed.", inner: exception);
            }
            var bytes = receipt.GetBytes();
            if (bytes.Length > MaxBytes)
                throw new FlowYamlImportFailure("FLOW_YAML_EXTERNAL_INPUT_LIMIT", yamlPath, "External content exceeds 4 MiB.");
            string actual = Hash(bytes);
            if (receipt.ExpectedSha256 == null || receipt.ExpectedSha256.Length != 64
                || !receipt.ExpectedSha256.All(Uri.IsHexDigit)
                || !string.Equals(actual, receipt.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                throw new FlowYamlImportFailure("FLOW_YAML_EXTERNAL_HASH_MISMATCH", yamlPath,
                    "An explicit SHA256 matching the exact supplied bytes is required.");
            return new FlowYamlFrozenExternalData(format, authoredPath, resolved, bytes, actual);
        }

        internal static List<Dictionary<string, string>> Rows(FlowYamlFrozenExternalData frozen, string yamlPath)
        {
            try
            {
                var bytes = frozen.GetBytes();
                // Reuse the existing BOM-aware StreamReader contract, but reject malformed input.
                // Explicit strict decoders avoid replacement characters and retain exact raw bytes separately.
                string text = Decode(bytes);
                if (frozen.Format == "csv")
                {
                    using var reader = new StringReader(text);
                    var lines = new List<string>();
                    string line;
                    while ((line = reader.ReadLine()) != null) lines.Add(line);
                    return TestDataResolver.ParseCsvLines(lines.ToArray(), frozen.ResolvedPath);
                }
                JsonBounds(text);
                UnicodeEscapes(text, yamlPath);
                FlowJsonCodec.ValidateArtifactJson(text);
                var root = FlowJsonCodec.ParseJson(text);
                FlowJsonCodec.RequireType(root, "array");
                var items = root.Elements().ToArray();
                if (items.Length > 1024) throw new FormatException("External JSON exceeds 1024 rows.");
                foreach (var row in items)
                {
                    FlowJsonCodec.RequireType(row, "object");
                    var cells = row.Elements().ToArray();
                    if (cells.Length > 1024) throw new FormatException("External JSON exceeds 1024 columns.");
                    foreach (var cell in cells)
                    {
                        string type = (string)cell.Attribute("type");
                        if (string.IsNullOrWhiteSpace(FlowJsonSchema.Name(cell))
                            || type != "string" && type != "number" && type != "boolean" && type != "null")
                            throw new FormatException("External JSON rows require nonempty keys and scalar cells.");
                    }
                }
                // Do not canonicalize JSON numbers into values here. This is the original parser,
                // which retains scalar lexemes (e.g. 1.00e+2 / true) and maps null to an empty string.
                return TestDataResolver.ParseJsonRows(text);
            }
            catch (FlowYamlImportFailure) { throw; }
            catch (Exception exception)
            {
                throw new FlowYamlImportFailure(frozen.Format == "csv" ? "FLOW_YAML_EXTERNAL_CSV_INVALID" : "FLOW_YAML_EXTERNAL_JSON_INVALID",
                    yamlPath, "Frozen external data is invalid; original parse/decoder exception is retained.", inner: exception);
            }
        }

        private static bool HasDrivePrefix(string value) => value?.Length >= 2 && value[1] == ':';
        private static bool Absolute(string value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.IndexOf('\0') >= 0) return false;
            if (Path.DirectorySeparatorChar != '\\') return value[0] == '/';
            string path = value.Replace('/', '\\');
            if (path.Length >= 3 && char.IsLetter(path[0]) && path[1] == ':' && path[2] == '\\') return true;
            if (!path.StartsWith("\\\\", StringComparison.Ordinal)) return false;
            var parts = path.Substring(2).Split('\\');
            return parts.Length >= 2 && !string.IsNullOrWhiteSpace(parts[0]) && !string.IsNullOrWhiteSpace(parts[1])
                && parts[0] != "." && parts[0] != ".." && parts[0] != "?" && parts[1] != "." && parts[1] != "..";
        }

        private static string Decode(byte[] bytes)
        {
            int offset = 0;
            Encoding encoding = new UTF8Encoding(false, true);
            if (bytes.Length >= 4 && bytes[0] == 0 && bytes[1] == 0 && bytes[2] == 254 && bytes[3] == 255)
            { encoding = new UTF32Encoding(true, false, true); offset = 4; }
            else if (bytes.Length >= 4 && bytes[0] == 255 && bytes[1] == 254 && bytes[2] == 0 && bytes[3] == 0)
            { encoding = new UTF32Encoding(false, false, true); offset = 4; }
            else if (bytes.Length >= 3 && bytes[0] == 239 && bytes[1] == 187 && bytes[2] == 191) offset = 3;
            else if (bytes.Length >= 2 && bytes[0] == 254 && bytes[1] == 255)
            { encoding = new UnicodeEncoding(true, false, true); offset = 2; }
            else if (bytes.Length >= 2 && bytes[0] == 255 && bytes[1] == 254)
            { encoding = new UnicodeEncoding(false, false, true); offset = 2; }
            return encoding.GetString(bytes, offset, bytes.Length - offset);
        }

        private static void JsonBounds(string text)
        {
            int depth = 0, rows = 0, fields = 0;
            bool quoted = false;
            for (int index = 0; index < text.Length; index++)
            {
                char value = text[index];
                if (quoted)
                {
                    if (value == '\\') index++;
                    else if (value == '"') quoted = false;
                    continue;
                }
                if (depth == 1 && !char.IsWhiteSpace(value) && value != '{' && value != ']' && value != ',')
                    throw new FormatException("External JSON rows must be objects.");
                if (value == '"') { quoted = true; continue; }
                if (value == '[' || value == '{')
                {
                    if (++depth > 2 || depth == 2 && value == '{' && ++rows > 1024)
                        throw new FormatException("External JSON exceeds scalar-row structural bounds.");
                    if (depth == 2) fields = 0;
                }
                if (depth == 2 && value == ':' && ++fields > 1024)
                    throw new FormatException("External JSON exceeds 1024 columns.");
                if (value == ']' || value == '}') depth--;
            }
        }

        private static void UnicodeEscapes(string text, string yamlPath)
        {
            int index = 0;
            bool quoted = false;
            while (index < text.Length)
            {
                char value = text[index++];
                if (!quoted) { if (value == '"') quoted = true; continue; }
                if (value == '"') { quoted = false; continue; }
                // YamlDotNet folds a literal NEL in quoted JSON to a space, including keys.
                // Reject only that confirmed lossy form; an escaped \u0085 remains supported.
                if (value == '\u0085')
                    throw new FlowYamlImportFailure("FLOW_YAML_EXTERNAL_JSON_RAW_NEL_UNSUPPORTED", yamlPath,
                        "Raw U+0085 in JSON strings would be folded by the shared parser; use the JSON escape \\u0085 to preserve it.");
                if (value != '\\' || index == text.Length) continue;
                if (text[index++] != 'u') continue;
                int unit = Hex(text, ref index);
                if (unit >= 0xd800 && unit <= 0xdbff)
                {
                    if (index + 2 > text.Length || text[index] != '\\' || text[index + 1] != 'u')
                        throw new FormatException("Unpaired high surrogate in JSON escape.");
                    index += 2;
                    int low = Hex(text, ref index);
                    if (low < 0xdc00 || low > 0xdfff) throw new FormatException("Unpaired high surrogate in JSON escape.");
                }
                else if (unit >= 0xdc00 && unit <= 0xdfff)
                    throw new FormatException("Unpaired low surrogate in JSON escape.");
            }
        }
        private static int Hex(string text, ref int index)
        {
            if (index + 4 > text.Length) throw new FormatException("Incomplete JSON Unicode escape.");
            int result = int.Parse(text.Substring(index, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
            index += 4;
            return result;
        }
        private static string Hash(byte[] bytes)
        { using var hash = SHA256.Create(); return string.Concat(hash.ComputeHash(bytes).Select(value => value.ToString("x2", CultureInfo.InvariantCulture))); }
    }
}
