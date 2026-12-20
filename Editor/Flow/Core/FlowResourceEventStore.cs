using System;
using System.Globalization;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Text;
using static CodingRiver.UPilot.Flow.Core.FlowEvidenceJson;

namespace CodingRiver.UPilot.Flow.Core
{
    /// <summary>原资源请求的持久事件记录；只在该资源发生变化时写入，不复制执行计划和步骤历史。</summary>
    internal static class FlowResourceEventStore
    {
        private static readonly UTF8Encoding Utf8 = new(false, true);
        private static string Location(string directory, string id) => Path.Combine(directory, "resources", Uri.EscapeDataString(id) + ".jsonl");

        internal static void Append(string directory, string id, long sequence, string json, Action guard)
        {
            guard(); string path = Location(directory, id); Directory.CreateDirectory(Path.GetDirectoryName(path));
            byte[] bytes = Utf8.GetBytes("{\"seq\":" + sequence.ToString(CultureInfo.InvariantCulture) + ",\"value\":" + json + "}\n");
            using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read))
            { stream.Write(bytes, 0, bytes.Length); stream.Flush(true); }
            guard();
        }

        internal static void AppendCombined(string directory, long sequence, List<(string id, string json)> events, Action guard)
        {
            if (events.Count == 0) return;
            guard(); Directory.CreateDirectory(directory);
            byte[] bytes = Utf8.GetBytes(string.Concat(events.Select(item => "{\"seq\":" + sequence.ToString(CultureInfo.InvariantCulture)
                + ",\"resourceId\":" + FlowCanonicalJson.Write(Text(item.id)) + ",\"value\":" + item.json + "}\n")));
            using (var stream = new FileStream(Path.Combine(directory, "resources.jsonl"), FileMode.Append, FileAccess.Write, FileShare.Read))
            { stream.Write(bytes, 0, bytes.Length); stream.Flush(true); }
            guard();
        }
        internal static Dictionary<string, string> ReadCombined(string directory, long sequence, Action guard)
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            string path = Path.Combine(directory, "resources.jsonl");
            if (!File.Exists(path)) return values;
            foreach (string line in File.ReadLines(path, Utf8))
            {
                guard(); var item = Parse(line);
                if (Integer(item, "seq") > sequence) break;
                values[String(item, "resourceId")] = FlowCanonicalJson.Write(Property(item, "value"));
            }
            guard(); return values;
        }

        internal static string Read(string directory, string id, long sequence, Action guard)
        {
            string value = null;
            foreach (var line in File.ReadLines(Location(directory, id), Utf8))
            {
                guard(); var item = Parse(line);
                if (Integer(item, "seq") > sequence) break;
                value = FlowCanonicalJson.Write(Property(item, "value"));
            }
            if (value == null) throw new InvalidDataException("FLOW_RESOURCE_REFERENCE_UNRESOLVED: " + id);
            return value;
        }
    }
}
