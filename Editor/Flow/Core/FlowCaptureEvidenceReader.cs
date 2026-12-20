using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using static CodingRiver.UPilot.Flow.Core.FlowEvidenceJson;

namespace CodingRiver.UPilot.Flow.Core
{
    /// <summary>Reads the declared Capture files only. Missing evidence never becomes an ignored log.</summary>
    public static class FlowCaptureEvidenceReader
    {
        internal static FlowReportArtifact[] Dependencies(string policyJson)
        {
            var root = Parse(policyJson);
            return Items(root, "captureArtifacts").Select(item => {
                var file = ReadReference(Property(item, "file"));
                var a = new FlowReportArtifact { kind = String(item, "kind"), projectRelativePath = file.path, bytes = file.bytes, sha256 = file.sha256 };
                if (a.kind == FlowUnityLogFormat.Kind) { a.referenceVersion=2; a.offset=Integer(item,"offset"); a.firstLine=Integer(item,"firstLine"); a.lastLine=Integer(item,"lastLine"); a.recordId=String(root,"sessionId"); a.runId=String(root,"runId"); } return a;
            }).ToArray();
        }

        internal static void VerifyInventory(string policyJson, string projectRoot, Action guard)
            => ReadRecords(policyJson, projectRoot, guard, false);

        public static FlowLogPolicyResult ReadPolicy(string policyJson, string projectRoot, Action guard)
        {
            if (guard == null) throw new ArgumentNullException(nameof(guard));
            FlowConsolePolicyStorage.Validate(policyJson);
            return FlowConsolePolicyStorage.Expand(policyJson, ReadRecords(policyJson, projectRoot, guard, true));
        }

        internal static void VisitRange(FlowReportArtifact range, string projectRoot, long from, long to, Action<FlowConsoleRecord> visit, Action guard)
        {
            var resolved = FlowCheckpointEvidenceStore.Resolve(FlowCheckpointEvidenceStore.ToReference(range), projectRoot);
            if (range.path != null && !string.Equals(resolved, Path.GetFullPath(range.path), Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new InvalidDataException("CAPTURE_RANGE_PATH");
            range.path ??= resolved;
            long next = 0;
            FlowUnityLogFormat.VerifyFull(range, guard, row => {
                Require(row.sequence == next++, "CAPTURE_SEQUENCE");
                if (row.sequence >= from && row.sequence < to) visit?.Invoke(row);
            }, stage: "casePolicy", reason: "independentEvidence");
            Require(from >= 0 && to >= from && next >= to, "CAPTURE_INVENTORY");
        }

        private static List<FlowConsoleRecord> ReadRecords(string policyJson, string root, Action guard, bool readRecords)
        {
            guard(); FlowConsolePolicyStorage.Validate(policyJson);
            var policy = Parse(policyJson);
            var dependencies = Dependencies(policyJson);
            if (Integer(policy,"version") == 3)
            {
                var rows = new List<FlowConsoleRecord>();
                VisitRange(dependencies.Single(),root,Integer(policy,"fromSequenceInclusive"),Integer(policy,"toSequenceExclusive"),readRecords ? rows.Add : null,guard);
                return rows;
            }
            var manifests = dependencies.Where(item => item.kind == "consoleCapture.manifest").ToArray();
            var summaries = dependencies.Where(item => item.kind == "consoleCapture.summary").ToArray();
            var segments = dependencies.Where(item => item.kind == "consoleCapture.segment")
                .OrderBy(item => Path.GetFileName(item.projectRelativePath) == "console.jsonl" ? 0 : 1)
                .ThenBy(item => Path.GetFileName(item.projectRelativePath), StringComparer.Ordinal).ToArray();
            bool complete = Bool(Property(policy, "policy"), "evidenceComplete");
            // Incomplete acquisition can legitimately have no registered files. It cannot
            // claim rehydrated records, and its frozen evidenceComplete=false is retained.
            if (dependencies.Length == 0 && !complete)
            {
                Require(!readRecords || Integer(Property(policy, "policy"), "totalCount") == 0, "CAPTURE_UNAVAILABLE");
                return new List<FlowConsoleRecord>();
            }
            Require(manifests.Length == 1 && summaries.Length == 1, "CAPTURE_INVENTORY");
            string Read(FlowReportArtifact file) => FlowCheckpointEvidenceStore.ReadText(FlowCheckpointEvidenceStore.ToReference(file), root, guard);
            var manifest = Parse(Read(manifests[0]));
            bool sharedMetadata = string.Equals(manifests[0].projectRelativePath, summaries[0].projectRelativePath, StringComparison.Ordinal);
            if (sharedMetadata) Require((Integer(manifest, "artifactLayoutVersion") == 2 || Integer(manifest, "artifactLayoutVersion") == 3)
                && manifests[0].bytes == summaries[0].bytes && manifests[0].sha256 == summaries[0].sha256, "CAPTURE_METADATA_ALIAS_INVALID");
            if (segments.Length == 0) Require(sharedMetadata && Integer(manifest, "artifactLayoutVersion") == 3
                && Integer(manifest, "nextSequence") == 0 && Integer(manifest, "totalCount") == 0 && Integer(manifest, "droppedCount") == 0
                && string.IsNullOrEmpty(String(manifest, "lastError", true)) && Integer(policy, "fromSequenceInclusive") == 0
                && Integer(policy, "toSequenceExclusive") == 0 && Integer(Property(policy, "policy"), "totalCount") == 0, "CAPTURE_INVENTORY");
            var summary = sharedMetadata ? manifest : Parse(Read(summaries[0]));
            foreach (string key in new[] { "sessionId", "ownerId", "active", "finishedAtUtcMs", "nextSequence", "segmentCount", "fileBytes", "sha256" })
                Require(Property(manifest, key) != null && XElement.DeepEquals(Property(manifest, key), Property(summary, key)), "CAPTURE_MANIFEST_MISMATCH");
            Require(String(manifest, "sessionId") == String(policy, "sessionId")
                && String(manifest, "ownerId") == String(policy, "runId") && !Bool(manifest, "active")
                && Integer(manifest, "finishedAtUtcMs") > 0 && Integer(manifest, "segmentCount") == segments.Length
                && Integer(manifest, "nextSequence") >= Integer(policy, "toSequenceExclusive"), "CAPTURE_IDENTITY");
            string directory = Path.GetDirectoryName(manifests[0].projectRelativePath);
            Require(dependencies.All(file => Path.GetDirectoryName(file.projectRelativePath) == directory)
                && segments.Select(file => Path.GetFileName(file.projectRelativePath)).Distinct(StringComparer.OrdinalIgnoreCase).Count() == segments.Length,
                "CAPTURE_SEGMENT_PATH");
            var records = new List<FlowConsoleRecord>();
            long byteCount = 0, previous = -1;
            using var digest = SHA256.Create();
            foreach (var segment in segments)
            {
                guard();
                var reference = FlowCheckpointEvidenceStore.ToReference(segment);
                using var stream = new FileStream(FlowCheckpointEvidenceStore.Resolve(reference, root), FileMode.Open,
                    FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
                FlowCheckpointEvidenceStore.VerifyStream(stream, reference.bytes, reference.sha256, guard, digest);
                byteCount = checked(byteCount + reference.bytes);
                if (!readRecords) continue;
                stream.Position = 0;
                using var reader = new StreamReader(stream, new UTF8Encoding(false, true), false, 64 * 1024, true);
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    guard();
                    var row = Parse(line);
                    long sequence = Integer(row, "sequence");
                    Require(sequence > previous, "CAPTURE_SEQUENCE"); previous = sequence;
                    if (sequence < Integer(policy, "fromSequenceInclusive") || sequence >= Integer(policy, "toSequenceExclusive")) continue;
                    records.Add(new FlowConsoleRecord { sequence = sequence, timestampUtcMs = Integer(row, "timestampUtcMs"),
                        diagnosticSource = String(row, "diagnosticSource", true), logType = String(row, "logType"),
                        message = String(row, "message", true), stackTrace = String(row, "stackTrace", true),
                        isPlaying = Bool(row, "isPlaying"), threadId = checked((int)Integer(row, "threadId")) });
                    Require(records.Count <= Integer(Property(policy, "policy"), "totalCount"), "CAPTURE_RECORD_COUNT");
                }
            }
            digest.TransformFinalBlock(System.Array.Empty<byte>(), 0, 0);
            string hash = string.Concat(digest.Hash.Select(value => value.ToString("x2")));
            Require(byteCount == Integer(manifest, "fileBytes") && hash == String(manifest, "sha256"), "CAPTURE_AGGREGATE_HASH");
            guard(); return records;
        }
    }
}
