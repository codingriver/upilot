// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace CodingRiver.UPilot
{
    internal static partial class UPilotMacServerBundle
    {
        internal const string RootDirectory = "upilot-mcp-server";
        internal const int MaximumEntries = 20000;
        internal const long MaximumExpandedBytes = 2L * 1024 * 1024 * 1024;
        internal const long MaximumFileBytes = 512L * 1024 * 1024;
        internal const int MaximumPathBytes = 1024;
        internal const int MaximumMetadataBytes = 4 * 1024 * 1024;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        internal sealed class Metadata
        {
            internal int schemaVersion;
            internal string format, platform, rootDirectory, architecture, minOsVersion;
            internal string serverVersion, upmVersion, channel, commitSha, protocolVersion;
            internal string workerPath, versionOutput, archiveSha256;
            internal byte[] rawJson;
            internal List<Entry> inventory;
        }

        internal sealed class Entry
        {
            internal string path, type, sha256, target;
            internal int mode;
            internal long sizeBytes;
        }

        private static Metadata ParseMetadata(byte[] bytes)
        {
            if (bytes.Length == 0 || bytes.Length > MaximumMetadataBytes)
                throw Invalid("Metadata size is invalid.");
            // Strict UTF-8 first; the XML JSON reader must not guess UTF-16/32.
            var text = Utf8.GetString(bytes);
            if (text.Length == 0 || text[0] == '\uFEFF') throw Invalid("Metadata UTF-8 BOM is unsupported.");
            var quotas = new XmlDictionaryReaderQuotas {
                MaxDepth = 64, MaxStringContentLength = MaximumMetadataBytes,
                MaxArrayLength = MaximumEntries, MaxBytesPerRead = 65536,
                MaxNameTableCharCount = MaximumMetadataBytes,
            };
            XElement root;
            using (var reader = JsonReaderWriterFactory.CreateJsonReader(bytes, 0, bytes.Length, Utf8, quotas, null))
            {
                root = XElement.Load(reader);
                if (reader.Read()) throw Invalid("Trailing JSON content is forbidden.");
            }
            ValidateJson(root);
            RequireType(root, "object");
            var result = new Metadata {
                schemaVersion = checked((int)Number(root, "schemaVersion")),
                format = String(root, "format"), platform = String(root, "platform"),
                rootDirectory = String(root, "rootDirectory"), architecture = String(root, "architecture"),
                minOsVersion = String(root, "minOsVersion"), serverVersion = String(root, "serverVersion"),
                upmVersion = String(root, "upmVersion"), channel = String(root, "channel"),
                commitSha = String(root, "commitSha"), protocolVersion = String(root, "protocolVersion"),
                workerPath = String(root, "workerPath"), versionOutput = String(root, "versionOutput"),
                rawJson = (byte[])bytes.Clone(), inventory = new List<Entry>(),
            };
            var inventory = Property(root, "inventory");
            RequireType(inventory, "array");
            foreach (var item in inventory.Elements())
            {
                RequireType(item, "object");
                var entry = new Entry {
                    path = String(item, "path"), type = String(item, "type"),
                    mode = checked((int)Number(item, "mode")), sizeBytes = Number(item, "sizeBytes"),
                };
                if (entry.type == "file") entry.sha256 = String(item, "sha256");
                if (entry.type == "symlink") entry.target = String(item, "target");
                result.inventory.Add(entry);
            }
            ValidateMetadata(result);
            return result;
        }

        private static string JsonName(XElement element) => (string)element.Attribute("item") ?? element.Name.LocalName;

        private static void ValidateJson(XElement node)
        {
            var kind = (string)node.Attribute("type");
            if (kind == "object")
            {
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var child in node.Elements())
                {
                    if (!names.Add(JsonName(child))) throw Invalid("Duplicate JSON property.");
                    ValidateJson(child);
                }
            }
            else if (kind == "array")
            {
                foreach (var child in node.Elements()) ValidateJson(child);
            }
            else if (kind != "string" && kind != "number" && kind != "boolean" && kind != "null")
                throw Invalid("Unsupported JSON node.");
            else if (node.HasElements) throw Invalid("JSON scalar contains children.");
        }

        private static void RequireType(XElement node, string type)
        {
            if (node == null || (string)node.Attribute("type") != type) throw Invalid("JSON value must be " + type + ".");
        }

        private static XElement Property(XElement node, string name)
        {
            var found = node.Elements().Where(item => JsonName(item) == name).ToArray();
            if (found.Length != 1) throw Invalid("Missing or duplicate JSON property: " + name);
            return found[0];
        }

        private static string String(XElement parent, string name)
        {
            var item = Property(parent, name);
            RequireType(item, "string");
            return item.Value;
        }

        private static long Number(XElement parent, string name)
        {
            var item = Property(parent, name);
            RequireType(item, "number");
            if (!Regex.IsMatch(item.Value, @"\A(?:0|[1-9][0-9]*)\z") ||
                !long.TryParse(item.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
                throw Invalid("JSON property requires a nonnegative integer: " + name);
            return value;
        }

        private static Dictionary<string, Entry> ValidateMetadata(Metadata metadata)
        {
            if (metadata == null || metadata.schemaVersion != 1 || metadata.format != "zip-directory-v1" ||
                metadata.platform != "macos" || metadata.rootDirectory != RootDirectory ||
                (metadata.architecture != "arm64" && metadata.architecture != "x64"))
                throw Invalid("Unsupported Mac bundle format or architecture.");
            foreach (var value in new[] { metadata.serverVersion, metadata.upmVersion, metadata.channel,
                metadata.commitSha, metadata.protocolVersion, metadata.minOsVersion, metadata.versionOutput })
                if (string.IsNullOrWhiteSpace(value) || value.IndexOfAny(new[] { '\0', '\r', '\n' }) >= 0)
                    throw Invalid("Bundle identity is missing or malformed.");
            if (metadata.serverVersion != metadata.upmVersion ||
                !Regex.IsMatch(metadata.commitSha, @"\A[0-9a-f]{40}\z") ||
                metadata.versionOutput != "upilot-mcp " + metadata.serverVersion + " channel=" + metadata.channel +
                " commit=" + metadata.commitSha + " protocol=" + metadata.protocolVersion)
                throw Invalid("Bundle release identities disagree.");
            ParseVersion(metadata.minOsVersion);
            SafePath(metadata.workerPath);
            if (metadata.inventory == null || metadata.inventory.Count == 0 || metadata.inventory.Count + 2 > MaximumEntries)
                throw Invalid("Bundle inventory count is invalid.");
            var entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { CollisionKey("bundle.json") };
            long total = 0;
            foreach (var entry in metadata.inventory)
            {
                if (entry == null) throw Invalid("Null inventory member.");
                SafePath(entry.path);
                if (!keys.Add(CollisionKey(entry.path))) throw Invalid("Duplicate or normalized path collision.");
                if (entry.sizeBytes < 0 || entry.sizeBytes > MaximumFileBytes) throw Invalid("Member size exceeds its limit.");
                if (entry.type == "file")
                {
                    if ((entry.mode != 420 && entry.mode != 493) || !Digest(entry.sha256)) throw Invalid("Invalid file mode or SHA256.");
                }
                else if (entry.type == "directory")
                {
                    if (entry.mode != 493 || entry.sizeBytes != 0) throw Invalid("Invalid directory mode or data.");
                }
                else if (entry.type == "symlink")
                {
                    if (entry.mode != 511 || string.IsNullOrEmpty(entry.target) || entry.target[0] == '/' ||
                        entry.target.IndexOfAny(new[] { '\0', '\\', ':' }) >= 0 ||
                        Utf8.GetByteCount(entry.target) > MaximumPathBytes || Utf8.GetByteCount(entry.target) != entry.sizeBytes)
                        throw Invalid("Unsafe symlink target or permissions.");
                }
                else throw Invalid("Unsupported payload type.");
                total = checked(total + entry.sizeBytes);
                if (total > MaximumExpandedBytes) throw Invalid("Bundle expanded size exceeds its limit.");
                entries.Add(entry.path, entry);
            }
            foreach (var name in entries.Keys)
            {
                var parent = name;
                while (parent.LastIndexOf('/') >= 0)
                {
                    parent = parent.Substring(0, parent.LastIndexOf('/'));
                    if (!entries.TryGetValue(parent, out var entry) || entry.type != "directory")
                        throw Invalid("Payload parent must be an explicit real directory.");
                }
            }
            if (!entries.TryGetValue(metadata.workerPath, out var worker) || worker.type != "file" || worker.mode != 493)
                throw Invalid("Bundle worker must be an executable regular file.");
            foreach (var entry in entries.Values)
                if (entry.type == "symlink") ResolveLink(entry.path, entries);
            return entries;
        }

        private static string ResolveLink(string name, Dictionary<string, Entry> entries)
        {
            var pending = new LinkedList<string>(name.Split('/'));
            var resolved = new List<string>();
            var traversed = new HashSet<string>(StringComparer.Ordinal);
            while (pending.Count != 0)
            {
                var component = pending.First.Value;
                pending.RemoveFirst();
                if (component == "" || component == ".") continue;
                if (component == "..")
                {
                    if (resolved.Count == 0) throw Invalid("Symlink escapes bundle root.");
                    resolved.RemoveAt(resolved.Count - 1);
                    continue;
                }
                var current = string.Join("/", resolved.Concat(new[] { component }));
                if (!entries.TryGetValue(current, out var item)) throw Invalid("Dangling symlink.");
                if (item.type == "symlink")
                {
                    var state = current + "\0" + string.Join("/", pending);
                    if (traversed.Count >= 128 || !traversed.Add(state)) throw Invalid("Symlink cycle or excessive traversal.");
                    foreach (var part in item.target.Split('/').Reverse()) pending.AddFirst(part);
                }
                else
                {
                    if (pending.Count != 0 && item.type != "directory") throw Invalid("Symlink traverses a regular file.");
                    resolved.Add(component);
                }
            }
            if (resolved.Count == 0) throw Invalid("Symlink to the bundle root is unsupported.");
            return string.Join("/", resolved);
        }

        private static string SafePath(string path)
        {
            if (string.IsNullOrEmpty(path) || Utf8.GetByteCount(path) > MaximumPathBytes ||
                path.IndexOfAny(new[] { '\0', '\\', ':' }) >= 0 ||
                path.Split('/').Any(part => part == "" || part == "." || part == ".."))
                throw Invalid("Unsafe bundle path.");
            return path;
        }

        // Deliberately conservative: compatibility decomposition also rejects
        // ambiguous spelling pairs on normalization-sensitive filesystems. Sharp
        // S has a multi-character fold that invariant uppercasing doesn't expand.
        // Exclusive creation additionally prevents any OS-specific alias overwrite.
        private static string CollisionKey(string path) => path.Normalize(NormalizationForm.FormKD)
            .Replace("ß", "ss").Replace("ẞ", "ss").ToUpperInvariant().Normalize(NormalizationForm.FormD);

        private static bool Digest(string value) => value != null && Regex.IsMatch(value, @"\A[0-9a-f]{64}\z");
        private static Version ParseVersion(string value)
        {
            if (value == null || !Regex.IsMatch(value, @"\A[0-9]+(?:\.[0-9]+){0,2}\z")) throw Invalid("Invalid macOS version.");
            var parts = value.Split('.');
            return new Version(int.Parse(parts[0], CultureInfo.InvariantCulture),
                parts.Length > 1 ? int.Parse(parts[1], CultureInfo.InvariantCulture) : 0,
                parts.Length > 2 ? int.Parse(parts[2], CultureInfo.InvariantCulture) : 0);
        }
        private static InvalidDataException Invalid(string message) => new InvalidDataException("Mac Server bundle: " + message);
    }
}
