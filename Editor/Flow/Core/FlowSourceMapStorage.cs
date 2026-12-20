using System;
using System.Linq;
using System.Xml.Linq;
using static CodingRiver.UPilot.Flow.Core.FlowEvidenceJson;

namespace CodingRiver.UPilot.Flow.Core
{
    /// <summary>Lossless storage of a canonical source map; source coordinates and authored keys are retained.</summary>
    public static class FlowSourceMapStorage
    {
        // One bounded immutable-text pair per domain. This memoizes only the pure expansion;
        // evidence IO, byte/hash checks, manifest identity and owner deadlines remain per read.
        private const int ExpansionCacheCharacters = 1024 * 1024;
        private static readonly object ExpansionGate = new();
        private static string _compactText, _expandedText;

        public static string Compact(string sourceMapJson)
        {
            var source = Parse(sourceMapJson);
            Require(FlowCanonicalJson.Write(source) == sourceMapJson, "SOURCE_MAP_NONCANONICAL");
            var paths = source.Elements().Select(item => String(item, "sourcePath")).Distinct(StringComparer.Ordinal)
                .OrderBy(item => item, StringComparer.Ordinal).ToArray();
            var indices = paths.Select((path, index) => (path, index))
                .ToDictionary(item => item.path, item => item.index, StringComparer.Ordinal);
            var entries = Object();
            foreach (var entry in source.Elements())
            {
                Exact(entry, "sourcePath", "line column");
                int index = indices[String(entry, "sourcePath")];
                var coordinate = Object();
                CopyCoordinates(entry, coordinate);
                if (index != 0) FlowJsonCodec.SetProperty(coordinate, "sourceIndex", Number(index));
                AppendValidatedEntry(entries, FlowJsonSchema.Name(entry), coordinate);
            }
            return FlowCanonicalJson.Write(Object(("version", Number(2)), ("sourcePaths", Array(paths.Select(Text))),
                ("defaultSourceIndex", Number(0)), ("entries", entries), ("expandedSha256", Text(FlowCanonicalJson.Hash(sourceMapJson)))));
        }

        public static string Expand(string compactJson)
        {
            string previous, previousExpansion;
            lock (ExpansionGate) { previous = _compactText; previousExpansion = _expandedText; }
            if (previous != null && string.Equals(previous, compactJson, StringComparison.Ordinal)) return previousExpansion;
            var root = Parse(compactJson);
            Exact(root, "version sourcePaths defaultSourceIndex entries expandedSha256");
            Require(Integer(root, "version") == 2 && Integer(root, "defaultSourceIndex") == 0, "SOURCE_MAP_VERSION");
            var paths = Items(root, "sourcePaths").Select(item => {
                Require(Kind(item) == "string", "SOURCE_PATH_REQUIRED"); return item.Value;
            }).ToArray();
            Require(paths.Distinct(StringComparer.Ordinal).Count() == paths.Length, "SOURCE_MAP_DUPLICATE_PATH");
            var entries = Property(root, "entries"); Require(Kind(entries) == "object", "SOURCE_MAP_ENTRIES");
            var expanded = Object();
            foreach (var entry in entries.Elements())
            {
                Exact(entry, "", "line column sourceIndex");
                long index = Property(entry, "sourceIndex") == null ? 0 : Integer(entry, "sourceIndex");
                Require(index >= 0 && index < paths.Length, "SOURCE_MAP_COORDINATE");
                var coordinate = Object(("sourcePath", Text(paths[index])));
                CopyCoordinates(entry, coordinate);
                AppendValidatedEntry(expanded, FlowJsonSchema.Name(entry), coordinate);
            }
            string result = FlowCanonicalJson.Write(expanded);
            Require(FlowCanonicalJson.Hash(result) == String(root, "expandedSha256"), "SOURCE_MAP_HASH_MISMATCH");
            if (compactJson.Length <= ExpansionCacheCharacters && result.Length <= ExpansionCacheCharacters - compactJson.Length)
                lock (ExpansionGate) { _compactText = compactJson; _expandedText = result; }
            return result;
        }

        // Parse has already rejected duplicate property names. Each source entry is visited
        // once and the destination starts empty, so replacement scans would only add O(n^2)
        // work. Keep the shared JSON/XML property mapping for arbitrary authored keys.
        private static void AppendValidatedEntry(XElement target, string key, XElement coordinate)
            => target.Add(new XElement(XName.Get("item", "item"), new XAttribute("item", key),
                new XAttribute("type", "object"), coordinate.Nodes()));

        private static void CopyCoordinates(XElement source, XElement target)
        {
            foreach (string name in new[] { "line", "column" })
            {
                if (Property(source, name) == null) continue;
                long value = Integer(source, name);
                Require(value >= 0, "SOURCE_MAP_COORDINATE");
                FlowJsonCodec.SetProperty(target, name, Number(value));
            }
        }
    }
}
