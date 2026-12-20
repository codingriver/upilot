using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using static CodingRiver.UPilot.Flow.Core.FlowEvidenceJson;

namespace CodingRiver.UPilot.Flow.Core
{
    /// <summary>Worker-only immutable evidence storage. The caller retains the original commit and deadline.</summary>
    public static class FlowCheckpointEvidenceStore
    {
        private static readonly UTF8Encoding Utf8 = new(false, true);

        public static FlowSuiteCheckpointV2 Read(string json, string projectRoot, Action guard)
        {
            if (guard == null) throw new ArgumentNullException(nameof(guard));
            guard();
            var parent = new FlowV2PersistenceCodec().DeserializeSuiteCheckpoint(json);
            Hydrate(parent, projectRoot, guard);
            return parent;
        }

        internal static void Hydrate(FlowSuiteCheckpointV2 parent, string projectRoot, Action guard)
        {
            guard();
            if (FlowExecutionJournal.IsJournal(parent.storageFormatVersion) || parent.storageFormatVersion == 2) return;
            var manifest = Parse(ReadText(parent.acceptedPlanRef, projectRoot, guard));
            Exact(manifest, "version kind suiteRunId operationId hashFormat planHash plan sourceMap sourceMapEncoding sourceJson executionSettingsJson");
            Require(Integer(manifest, "version") == 1 && String(manifest, "kind") == "flow.accepted-plan"
                && String(manifest, "suiteRunId") == parent.suite.suiteRunId
                && String(manifest, "operationId") == parent.suite.operationId
                && String(manifest, "planHash") == parent.suite.planHash, "PLAN_IDENTITY");
            var plan = ReadReference(Property(manifest, "plan"));
            Require(plan.sha256 == parent.suite.planHash, "PLAN_HASH");
            string map = ReadText(ReadReference(Property(manifest, "sourceMap")), projectRoot, guard);
            string encoding = String(manifest, "sourceMapEncoding");
            Require(encoding == "source-map/2" || encoding == "raw-json/1", "SOURCE_MAP_ENCODING");
            parent.acceptedPlan = new FlowAcceptedPlanCheckpoint {
                canonicalJson = ReadText(plan, projectRoot, guard), sha256 = plan.sha256,
                hashFormat = String(manifest, "hashFormat"), sourceJson = String(manifest, "sourceJson", true),
                sourceMapJson = encoding == "source-map/2" ? FlowSourceMapStorage.Expand(map) : map,
                executionSettingsJson = String(manifest, "executionSettingsJson", true)
            };
            var child = parent.activeChild;
            if (child == null) return;
            child.consolePolicyJson = child.consolePolicyRef == null ? "" : ReadText(child.consolePolicyRef, projectRoot, guard);
            child.header.reportCommitJson = child.reportSummaryRef == null ? "" : ReadText(child.reportSummaryRef, projectRoot, guard);
            ValidateChildEvidence(child);
            guard();
        }

        // Only the original parent worker invokes this before Prepare/Permit/Write.
        internal static void Freeze(FlowSuiteCheckpointV2 parent, string projectRoot, Action guard)
        {
            guard();
            if (FlowExecutionJournal.IsJournal(parent.storageFormatVersion) || parent.storageFormatVersion == 2) return;
            Require(parent.storageFormatVersion == 3 && parent.acceptedPlan != null, "PLAN_REQUIRED");
            if (parent.acceptedPlanRef == null)
            {
                var accepted = parent.acceptedPlan;
                string directory = Path.Combine(parent.suite.reportDirectory, "evidence");
                var plan = Write(parent, projectRoot, guard, Path.Combine(directory, "plan.json"), "acceptedPlan.canonical", accepted.canonicalJson);
                Require(plan.sha256 == accepted.sha256 && plan.sha256 == parent.suite.planHash, "PLAN_HASH");
                // Noncanonical historical spelling is significant to the accepted-artifact validator.
                bool compact = FlowCanonicalJson.Write(Parse(accepted.sourceMapJson)) == accepted.sourceMapJson;
                string mapText = compact ? FlowSourceMapStorage.Compact(accepted.sourceMapJson) : accepted.sourceMapJson;
                var map = Write(parent, projectRoot, guard, Path.Combine(directory, "source-map.json"), "acceptedPlan.sourceMap", mapText);
                string manifest = FlowCanonicalJson.Write(Object(("version", Number(1)), ("kind", Text("flow.accepted-plan")),
                    ("suiteRunId", Text(parent.suite.suiteRunId)), ("operationId", Text(parent.suite.operationId)),
                    ("hashFormat", Text(accepted.hashFormat)), ("planHash", Text(accepted.sha256)),
                    ("plan", Reference(ToReference(plan))), ("sourceMap", Reference(ToReference(map))),
                    ("sourceMapEncoding", Text(compact ? "source-map/2" : "raw-json/1")),
                    ("sourceJson", Text(accepted.sourceJson)), ("executionSettingsJson", Text(accepted.executionSettingsJson))));
                var file = Write(parent, projectRoot, guard, Path.Combine(directory, "accepted-plan.json"), "acceptedPlan.manifest", manifest);
                parent.acceptedPlanRef = ToReference(file);
                parent.suite.artifacts = (parent.suite.artifacts ?? System.Array.Empty<FlowReportArtifact>()).Concat(new[] { plan, map, file }).ToArray();
            }
            var child = parent.activeChild;
            if (child == null) return;
            var header = child.header;
            // Safety finalization may freeze a new summary. Each intent keeps its own exact bytes;
            // the final summary artifact points to that file without making another copy.
            if (string.IsNullOrEmpty(header.reportCommitJson)) child.reportSummaryRef = null;
            else
            {
                string hash = FlowCanonicalJson.Hash(header.reportCommitJson);
                if (child.reportSummaryRef == null || child.reportSummaryRef.sha256 != hash)
                    child.reportSummaryRef = ToReference(Write(parent, projectRoot, guard,
                        Path.Combine(header.reportDirectory, "evidence", "summary-" + hash + ".json"), "summary", header.reportCommitJson));
            }
            if (string.IsNullOrEmpty(child.consolePolicyJson)) child.consolePolicyRef = null;
            else if (child.consolePolicyRef == null)
            {
                FlowConsolePolicyStorage.Validate(child.consolePolicyJson);
                FlowCaptureEvidenceReader.VerifyInventory(child.consolePolicyJson, projectRoot, guard);
                child.consolePolicyRef = ToReference(Write(parent, projectRoot, guard,
                    Path.Combine(header.reportDirectory, FlowReportWriter.ConsolePolicyFileName), "consolePolicy", child.consolePolicyJson));
            }
            ValidateChildEvidence(child);
            guard();
        }

        internal static void ValidateChildEvidence(FlowRunCheckpointV2 child)
        {
            if (child.reportSummaryRef != null)
            {
                var summary = Parse(child.header.reportCommitJson);
                Require(String(summary, "runId") == child.header.runId && String(summary, "operationId") == child.header.operationId
                    && Integer(summary, "finishedAtUtcMs") == child.header.finishedAtUtcMs
                    && String(summary, "outcome") == child.header.status, "SUMMARY_IDENTITY");
            }
            if (child.consolePolicyRef == null) return;
            Require(Utf8.GetByteCount(child.consolePolicyJson) == child.consolePolicyRef.bytes
                && FlowCanonicalJson.Hash(child.consolePolicyJson) == child.consolePolicyRef.sha256, "POLICY_BYTES_UNVERIFIED");
            FlowConsolePolicyStorage.Validate(child.consolePolicyJson);
            var policy = Parse(child.consolePolicyJson);
            Require(String(policy, "runId") == child.header.runId && String(policy, "sessionId") == child.header.captureSessionId
                && Integer(policy, "fromSequenceInclusive") == child.header.captureStartSequence
                && Integer(policy, "toSequenceExclusive") == child.header.captureEndSequence, "POLICY_IDENTITY");
            foreach (var dependency in FlowCaptureEvidenceReader.Dependencies(child.consolePolicyJson))
                Require(child.header.registeredArtifacts.Any(file => file.kind == dependency.kind
                    && file.referenceVersion == dependency.referenceVersion && file.offset == dependency.offset && file.firstLine == dependency.firstLine && file.lastLine == dependency.lastLine && file.recordId == dependency.recordId && file.runId == dependency.runId
                    && file.projectRelativePath == dependency.projectRelativePath && file.bytes == dependency.bytes && file.sha256 == dependency.sha256),
                    "CAPTURE_DEPENDENCY_UNREGISTERED");
        }

        internal static FlowReportArtifact[] PlanArtifacts(FlowSuiteCheckpointV2 parent, string root, Action guard)
        {
            if (FlowExecutionJournal.IsJournal(parent.storageFormatVersion) || parent.storageFormatVersion == 2) return System.Array.Empty<FlowReportArtifact>();
            var manifest = Parse(ReadText(parent.acceptedPlanRef, root, guard));
            return new[] { ToArtifact(parent.acceptedPlanRef, "acceptedPlan.manifest", root),
                ToArtifact(ReadReference(Property(manifest, "plan")), "acceptedPlan.canonical", root),
                ToArtifact(ReadReference(Property(manifest, "sourceMap")), "acceptedPlan.sourceMap", root) };
        }
        private static FlowReportArtifact Write(FlowSuiteCheckpointV2 parent, string root, Action guard, string path, string kind, string content)
            => FlowV2ReportFiles.Write(path, kind, content, root, parent.commitId, guard);
        internal static FlowEvidenceReference ToReference(FlowReportArtifact artifact) => new() {
            path = artifact.projectRelativePath, bytes = artifact.bytes, sha256 = artifact.sha256 };
        internal static FlowReportArtifact ToArtifact(FlowEvidenceReference reference, string kind, string root) => new() {
            kind = kind, path = Resolve(reference, root), projectRelativePath = reference.path, bytes = reference.bytes, sha256 = reference.sha256 };
        internal static string Resolve(FlowEvidenceReference reference, string root)
        {
            ValidateReference(reference);
            Require(!string.IsNullOrWhiteSpace(root) && Path.IsPathRooted(root), "TRUSTED_ROOT_REQUIRED");
            root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string path = Path.GetFullPath(Path.Combine(root, reference.path));
            var comparison = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            Require(path.StartsWith(root + Path.DirectorySeparatorChar, comparison), "PATH_OUTSIDE_PROJECT");
            UPilotOutputRetention.RequireSafePath(path);
            return path;
        }
        internal static string ReadText(FlowEvidenceReference reference, string root, Action guard)
        {
            guard();
            var bytes = new FlowCheckpointFileStore(Resolve(reference, root)).Read(guard);
            Require(bytes.Exists && bytes.ByteCount == reference.bytes && bytes.Sha256 == reference.sha256, "BYTES_UNVERIFIED");
            guard(); return Utf8.GetString(bytes.GetBytes());
        }

        // Capture segments are not checkpoint JSON and may exceed its in-memory size limit.
        // Callers retain the same read handle while consuming the verified bytes.
        internal static void VerifyStream(Stream stream, long expectedBytes, string expectedHash, Action guard, HashAlgorithm aggregate = null)
        {
            guard();
            Require(stream.Length == expectedBytes, "BYTES_UNVERIFIED");
            using var hash = SHA256.Create();
            var buffer = new byte[64 * 1024];
            long total = 0;
            while (true)
            {
                guard(); int count = stream.Read(buffer, 0, buffer.Length); guard();
                if (count == 0) break;
                total = checked(total + count);
                Require(total <= expectedBytes, "BYTES_UNVERIFIED");
                hash.TransformBlock(buffer, 0, count, buffer, 0);
                aggregate?.TransformBlock(buffer, 0, count, buffer, 0);
            }
            hash.TransformFinalBlock(System.Array.Empty<byte>(), 0, 0);
            Require(total == expectedBytes && string.Concat(hash.Hash.Select(value => value.ToString("x2"))) == expectedHash, "BYTES_UNVERIFIED");
            guard();
        }
    }
}
