using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace CodingRiver.UPilot.Flow.Core
{
    /// <summary>Append-only evidence writer. It never resumes or drives business execution.</summary>
    public sealed class FlowReportWriter : IFlowReportWriter
    {
        internal const string ConsolePolicyFileName = UPilotOutputPaths.Files.ConsolePolicy;
        internal const string TextReportFileName = UPilotOutputPaths.Files.Report;
        internal const string TimingFileName = UPilotOutputPaths.Files.Timing;
        internal const int BlockingSampleLimit = 10;
        internal const int RuleSummaryLimit = 10;
        internal const int DiagnosticLimit = 10;
        internal const int MessageLimit = 2048;
        private const int LabelLimit = 256;
        private static readonly UTF8Encoding Utf8NoBom = new(false);
        private readonly IFlowReportCodec _codec;
        private readonly string _projectRoot;
        private readonly string _directory;
        private readonly string _eventsPath;
        private readonly string _summaryPath;
        private readonly string _runId;
        private readonly long _startedAtUtcMs;
        private long _nextSequence;
        private string _completedSummaryJson;
        private byte[] _completedSummaryBytes;

        private FlowReportWriter(
            string projectRoot,
            string directory,
            string runId,
            long startedAtUtcMs,
            long nextSequence,
            string completedSummaryJson,
            byte[] completedSummaryBytes,
            IFlowReportCodec codec)
        {
            _codec = codec ?? throw new ArgumentNullException(nameof(codec));
            _projectRoot = projectRoot;
            _directory = directory;
            _eventsPath = Path.Combine(directory, UPilotOutputPaths.Files.Events);
            _summaryPath = Path.Combine(directory, UPilotOutputPaths.Files.Summary);
            _runId = runId;
            _startedAtUtcMs = startedAtUtcMs;
            _nextSequence = nextSequence;
            _completedSummaryJson = completedSummaryJson;
            _completedSummaryBytes = completedSummaryBytes;
        }

        public string RunId => _runId;
        public string DirectoryPath => _directory;
        public bool IsComplete => !string.IsNullOrEmpty(_completedSummaryJson);

        public static FlowReportWriter Create(FlowReportCreateRequest request, string projectRoot, IFlowReportCodec codec)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (codec == null) throw new ArgumentNullException(nameof(codec));
            projectRoot = Path.GetFullPath(projectRoot ?? throw new ArgumentNullException(nameof(projectRoot)));
            string directory = ResolveContainedDirectory(projectRoot, request.outputDirectory);
            string runId = string.IsNullOrWhiteSpace(request.runId) ? Guid.NewGuid().ToString("N") : request.runId.Trim();
            if (Directory.Exists(directory) && Directory.EnumerateFileSystemEntries(directory).Any())
                throw new InvalidOperationException("Report directory already contains files.");
            Directory.CreateDirectory(directory);
            string eventsPath = Path.Combine(directory, UPilotOutputPaths.Files.Events);
            File.WriteAllText(eventsPath, string.Empty, Utf8NoBom);
            var writer = new FlowReportWriter(
                projectRoot,
                directory,
                runId,
                request.startedAtUtcMs > 0 ? request.startedAtUtcMs : UtcNowMs(),
                0,
                null,
                null,
                codec);
            writer.Append(new FlowReportEvent
            {
                eventType = "report.created",
                timestampUtcMs = writer._startedAtUtcMs,
            });
            return writer;
        }

        public static FlowReportWriter OpenExisting(string outputDirectory, string expectedRunId, string projectRoot, IFlowReportCodec codec)
        {
            if (codec == null) throw new ArgumentNullException(nameof(codec));
            projectRoot = Path.GetFullPath(projectRoot ?? throw new ArgumentNullException(nameof(projectRoot)));
            string directory = ResolveContainedDirectory(projectRoot, outputDirectory);
            string eventsPath = Path.Combine(directory, UPilotOutputPaths.Files.Events);
            if (!File.Exists(eventsPath))
                throw new InvalidDataException("events.jsonl is missing.");
            if (string.IsNullOrWhiteSpace(expectedRunId))
                throw new ArgumentException("Expected run identity is required.", nameof(expectedRunId));

            long nextSequence = 0;
            long startedAtUtcMs = 0;
            foreach (string line in File.ReadLines(eventsPath, Encoding.UTF8))
            {
                if (string.IsNullOrWhiteSpace(line))
                    throw new InvalidDataException("events.jsonl contains an empty record.");
                FlowReportEvent item = ParseEvent(line, codec);
                if (item.version != 1 || item.runId != expectedRunId || item.sequence != nextSequence)
                    throw new InvalidDataException("events.jsonl identity, version, or sequence is invalid.");
                if (startedAtUtcMs == 0 || item.timestampUtcMs < startedAtUtcMs)
                    startedAtUtcMs = item.timestampUtcMs;
                nextSequence++;
            }

            string summaryPath = Path.Combine(directory, UPilotOutputPaths.Files.Summary);
            string summaryJson = null;
            byte[] summaryBytes = null;
            if (File.Exists(summaryPath))
            {
                RequireRegularArtifactPath(projectRoot, summaryPath);
                summaryBytes = File.ReadAllBytes(summaryPath);
                // Decode and freeze the same read, preserving any historical encoding preamble.
                using (var stream = new MemoryStream(summaryBytes, false))
                using (var reader = new StreamReader(stream, Encoding.UTF8, true))
                    summaryJson = reader.ReadToEnd();
                FlowReportSummary summary = ParseSummary(summaryJson, codec);
                if (summary.version != 1 || summary.runId != expectedRunId || summary.finishedAtUtcMs <= 0)
                    throw new InvalidDataException("summary.json identity, version, or terminal time is invalid.");
                startedAtUtcMs = summary.startedAtUtcMs;
            }
            if (startedAtUtcMs <= 0)
                throw new InvalidDataException("The report does not contain a valid start time.");
            return new FlowReportWriter(
                projectRoot,
                directory,
                expectedRunId,
                startedAtUtcMs,
                nextSequence,
                summaryJson,
                summaryBytes,
                codec);
        }

        public FlowReportEvent Append(FlowReportEvent item)
        {
            if (item == null) throw new ArgumentNullException(nameof(item));
            if (IsComplete) throw new InvalidOperationException("A completed report is immutable.");
            if (string.IsNullOrWhiteSpace(item.eventType))
                throw new ArgumentException("Event type is required.", nameof(item));

            FlowReportEvent stored = Clone(item);
            stored.version = 1;
            stored.runId = _runId;
            stored.sequence = _nextSequence;
            stored.timestampUtcMs = stored.timestampUtcMs > 0 ? stored.timestampUtcMs : UtcNowMs();
            string line = _codec.EncodeEvent(stored);
            File.AppendAllText(_eventsPath, line + "\n", Utf8NoBom);
            _nextSequence++;
            return Clone(stored);
        }

        public FlowReportSummary Complete(FlowReportSummary requested)
        {
            if (requested == null) throw new ArgumentNullException(nameof(requested));
            if (string.IsNullOrWhiteSpace(requested.outcome))
                throw new ArgumentException("Terminal outcome is required.", nameof(requested));

            if (IsComplete)
            {
                FlowReportSummary existing = ParseSummary(_completedSummaryJson, _codec);
                if (requested.finishedAtUtcMs > 0 && requested.finishedAtUtcMs != existing.finishedAtUtcMs)
                    throw new InvalidOperationException("A completed report cannot change terminal time.");
                FlowReportSummary candidate = NormalizeSummary(requested, existing.finishedAtUtcMs, existing.exportVersion);
                string candidateJson = _codec.EncodeSummary(candidate, true);
                string existingJson = _codec.EncodeSummary(NormalizeSummary(existing, existing.finishedAtUtcMs, existing.exportVersion), true);
                if (!string.Equals(candidateJson, existingJson, StringComparison.Ordinal))
                    throw new InvalidOperationException("A completed report cannot change terminal content.");
                VerifyExports(existing);
                return Clone(existing);
            }

            FlowReportSummary summary = NormalizeSummary(requested, requested.finishedAtUtcMs > 0
                ? requested.finishedAtUtcMs
                : UtcNowMs());
            string json = _codec.EncodeSummary(summary, true);
            // summary.json commits the export set. Partial exports are never published as terminal artifacts.
            WriteExport(TextReportFileName, FlowReportExport.Text(summary));
            WriteExport(TimingFileName, FlowReportExport.Timing(summary));
            WriteNewFileAtomically(_summaryPath, json);
            _completedSummaryJson = json;
            _completedSummaryBytes = Utf8NoBom.GetBytes(json);
            return Clone(summary);
        }

        public FlowReportArtifact[] GetArtifacts()
        {
            var artifacts = new List<FlowReportArtifact>();
            AddArtifact(artifacts, "events", _eventsPath);
            if (File.Exists(_summaryPath)) AddArtifact(artifacts, "summary", _summaryPath);
            if (IsComplete)
            {
                var summary = ParseSummary(_completedSummaryJson, _codec);
                VerifyExports(summary);
                if (summary.exportVersion == 1)
                {
                    AddArtifact(artifacts, "report", Path.Combine(_directory, TextReportFileName));
                    AddArtifact(artifacts, "timing", Path.Combine(_directory, TimingFileName));
                }
            }
            string policyPath = Path.Combine(_directory, ConsolePolicyFileName);
            if (File.Exists(policyPath)) AddArtifact(artifacts, "consolePolicy", policyPath);
            return artifacts.ToArray();
        }

        public FlowReportLogSummary WriteConsolePolicy(string sessionId, long from, long to,
            FlowLogPolicyResult policy, long lostRecordCount)
        {
            if (IsComplete) throw new InvalidOperationException("A completed report is immutable.");
            if (policy == null) throw new ArgumentNullException(nameof(policy));
            if (string.IsNullOrEmpty(sessionId) || from < 0 || to < from)
                throw new ArgumentException("An exact Capture identity and half-open range are required.");
            string path = Path.Combine(_directory, ConsolePolicyFileName);
            string json = _codec.EncodeConsolePolicy(new FlowConsolePolicyDocument
            { runId = _runId, sessionId = sessionId, fromSequenceInclusive = from, toSequenceExclusive = to, policy = policy });
            // Finalizing can resume after a domain reload; a previous fixed-range result is never overwritten.
            if (File.Exists(path))
            {
                GetArtifactMetadata("consolePolicy", path, _projectRoot);
                if (File.ReadAllText(path, Encoding.UTF8) != json)
                    throw new InvalidDataException("Console policy evidence conflicts with the previously saved result.");
            }
            else WriteNewFileAtomically(path, json);

            var blocked = policy.classifications.Where(c => c.disposition == "blocked").ToArray();
            var samples = blocked.Take(BlockingSampleLimit).Select(ToLogSample).ToArray();
            // Group with complete keys before truncating display text. Preserve first occurrence order.
            var groups = blocked.GroupBy(c => (c.fingerprint, c.context?.phaseId, c.context?.caseId, c.ruleId))
                .OrderBy(g => g.Min(c => c.record.sequence)).ToArray();
            var summaries = groups.Take(BlockingSampleLimit).Select(g => new FlowReportLogGroup {
                representative = ToLogSample(g.OrderBy(c => c.record.sequence).First()),
                count = g.Count(), firstSequence = g.Min(c => c.record.sequence),
                lastSequence = g.Max(c => c.record.sequence),
            }).ToArray();
            bool diagnosticTextTruncated = false;
            var ruleSummaries = (policy.ruleSummaries ?? new List<FlowLogRuleSummary>())
                .Take(RuleSummaryLimit).Select(ToRuleSummary).ToArray();
            var diagnostics = policy.diagnostics.Take(DiagnosticLimit).Select(d =>
            {
                return new FlowDiagnostic
                {
                    code = Limit(d.code, LabelLimit, ref diagnosticTextTruncated),
                    message = Limit(d.message, MessageLimit, ref diagnosticTextTruncated),
                    severity = Limit(d.severity, LabelLimit, ref diagnosticTextTruncated),
                    subjectId = Limit(d.subjectId, LabelLimit, ref diagnosticTextTruncated),
                    index = d.index,
                };
            }).ToArray();
            return new FlowReportLogSummary
            {
                sessionId = sessionId, fromSequenceInclusive = from, toSequenceExclusive = to,
                policyValid = policy.policyValid, passed = policy.passed, evidenceComplete = policy.evidenceComplete,
                totalCount = policy.totalCount, blockedCount = policy.blockedCount,
                allowedCount = policy.allowedCount, ignoredCount = policy.ignoredCount, lostRecordCount = lostRecordCount,
                blockingSamples = samples, omittedBlockingCount = Math.Max(0, policy.blockedCount - samples.Length),
                blockingGroups = summaries, omittedBlockingGroupCount = Math.Max(0, groups.Length - summaries.Length),
                ruleSummaries = ruleSummaries,
                omittedRuleSummaryCount = Math.Max(0, (policy.ruleSummaries?.Count ?? 0) - ruleSummaries.Length),
                diagnostics = diagnostics, omittedDiagnosticCount = Math.Max(0, policy.diagnostics.Count - diagnostics.Length),
                diagnosticsTextTruncated = diagnosticTextTruncated,
            };
        }

        private static FlowLogRuleSummary ToRuleSummary(FlowLogRuleSummary source)
        {
            var summary = new FlowLogRuleSummary
            {
                index = source.index, maximumCount = source.maximumCount, valid = source.valid,
                budgetApplicable = source.budgetApplicable, effectiveMatchCount = source.effectiveMatchCount,
                allowedCount = source.allowedCount, blockedCount = source.blockedCount,
                overBudgetCount = source.overBudgetCount, firstSequence = source.firstSequence,
                lastSequence = source.lastSequence, textTruncated = source.textTruncated,
            };
            summary.ruleId = Limit(source.ruleId, LabelLimit, ref summary.textTruncated);
            summary.action = Limit(source.valid ? source.action.Trim().ToLowerInvariant() : source.action,
                LabelLimit, ref summary.textTruncated);
            return summary;
        }

        private static FlowReportLogSample ToLogSample(FlowLogClassification c)
        {
            var sample = new FlowReportLogSample
            { sequence = c.record.sequence, hasStackTrace = !string.IsNullOrEmpty(c.record.stackTrace) };
            sample.level = Limit(c.record.logType, LabelLimit, ref sample.textTruncated);
            sample.instanceId = Limit(c.context?.caseId, LabelLimit, ref sample.textTruncated);
            sample.phaseId = Limit(c.context?.phaseId, LabelLimit, ref sample.textTruncated);
            sample.ruleId = Limit(c.ruleId, LabelLimit, ref sample.textTruncated);
            sample.disposition = Limit(c.disposition, LabelLimit, ref sample.textTruncated);
            sample.reason = Limit(c.reason, LabelLimit, ref sample.textTruncated);
            sample.fingerprint = Limit(c.fingerprint, LabelLimit, ref sample.textTruncated);
            sample.message = c.record.firstLine > 0 ? FormattableString.Invariant($"unity.log:{c.record.firstLine}-{c.record.lastLine}") : Limit(c.record.message, MessageLimit, ref sample.textTruncated);
            return sample;
        }

        private static string Limit(string text, int limit, ref bool truncated)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            if (text.Length <= limit) return text;
            truncated = true;
            int length = char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit;
            return text.Substring(0, length);
        }

        private FlowReportSummary NormalizeSummary(FlowReportSummary requested, long finishedAtUtcMs, int exportVersion = 1)
        {
            FlowReportSummary summary = Clone(requested);
            summary.version = 1;
            summary.exportVersion = exportVersion;
            summary.runId = _runId;
            summary.startedAtUtcMs = _startedAtUtcMs;
            summary.finishedAtUtcMs = finishedAtUtcMs;
            summary.phases ??= Array.Empty<FlowReportPhase>();
            summary.cases ??= Array.Empty<FlowReportCase>();
            summary.artifacts ??= Array.Empty<FlowReportArtifactReference>();
            return summary;
        }

        private void WriteExport(string fileName, string content)
        {
            string path = Path.Combine(_directory, fileName);
            if (File.Exists(path)) VerifyExport(path, content);
            else WriteNewFileAtomically(path, content);
        }

        private void VerifyExports(FlowReportSummary summary)
        {
            VerifyExport(_summaryPath, _completedSummaryBytes);
            if (summary.exportVersion == 0) return; // Historical reports are not rewritten or backfilled.
            if (summary.exportVersion != 1) throw new InvalidDataException("Unknown report export version.");
            VerifyExport(Path.Combine(_directory, TextReportFileName), FlowReportExport.Text(summary));
            VerifyExport(Path.Combine(_directory, TimingFileName), FlowReportExport.Timing(summary));
        }

        private void VerifyExport(string path, string content)
        {
            VerifyExport(path, Utf8NoBom.GetBytes(content));
        }

        private void VerifyExport(string path, byte[] expectedBytes)
        {
            RequireRegularArtifactPath(_projectRoot, path);
            if (!File.ReadAllBytes(path).SequenceEqual(expectedBytes))
                throw new InvalidDataException("Report export differs from the frozen summary: " + Path.GetFileName(path));
        }

        private void AddArtifact(List<FlowReportArtifact> artifacts, string kind, string path)
        {
            artifacts.Add(GetArtifactMetadata(kind, path, _projectRoot));
        }

        /// <summary>Size and hash for an existing project-contained artifact, without changing the report.</summary>
        // A caller may capture the Unity project root on the main thread and verify files on a worker.
        public static FlowReportArtifact GetArtifactMetadata(string kind, string path, string projectRoot)
            => ReadFileFingerprint(kind, path, projectRoot, long.MaxValue, false, default);

        /// <summary>Read a single, stable regular file; a permitted absent path is distinct from an IO failure.</summary>
        public static FlowReportArtifact ReadFileFingerprint(string kind, string path, string projectRoot, long limit,
            bool allowMissing, System.Threading.CancellationToken cancellation)
        {
            path = ResolveContainedDirectory(projectRoot, path);
            if (!CheckFingerprintPath(projectRoot, path, allowMissing)) return null;
            var info = new FileInfo(path);
            long modified = info.LastWriteTimeUtc.Ticks;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            long length = stream.Length;
            if (length > limit) throw new IOException("FLOW_FINGERPRINT_SIZE_LIMIT");
            using var sha = SHA256.Create(); byte[] hash;
            if (limit == long.MaxValue && !cancellation.CanBeCanceled) hash = sha.ComputeHash(stream);
            else
            {
                var buffer = new byte[65536]; long count = 0;
                while (true)
                {
                    cancellation.ThrowIfCancellationRequested(); int n = stream.Read(buffer, 0, buffer.Length);
                    if (n == 0) break;
                    if ((count += n) > limit || count > length) throw new IOException("File grew during fingerprinting.");
                    sha.TransformBlock(buffer, 0, n, buffer, 0);
                }
                if (count != length) throw new IOException("File changed during fingerprinting.");
                sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0); hash = sha.Hash;
            }
            cancellation.ThrowIfCancellationRequested();
            string digest = string.Concat(hash.Select(value => value.ToString("x2")));
            info.Refresh();
            RequireRegularArtifactPath(projectRoot, path);
            if (!info.Exists || stream.Length != length || info.Length != length || info.LastWriteTimeUtc.Ticks != modified)
                throw new IOException("Artifact changed while its metadata was being read.");
            return new FlowReportArtifact
            {
                kind = kind,
                path = path,
                projectRelativePath = path.Substring(projectRoot.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                bytes = length,
                sha256 = digest,
            };
        }

        internal static bool CheckFingerprintPath(string projectRoot, string path, bool allowMissing)
        {
            path = ResolveContainedDirectory(projectRoot, path);
            if (allowMissing)
            {
                var chain = new Stack<string>();
                for (string p = path; !string.Equals(p, projectRoot, PathComparison); p = Path.GetDirectoryName(p))
                { if (string.IsNullOrEmpty(p)) throw new IOException("No containing project root."); chain.Push(p); }
                while (chain.Count != 0)
                {
                    var entry = chain.Pop(); FileAttributes attributes;
                    try { attributes = File.GetAttributes(entry); }
                    catch (FileNotFoundException) { return false; }
                    catch (DirectoryNotFoundException) { return false; }
                    if ((attributes & FileAttributes.ReparsePoint) != 0 || (chain.Count != 0) != ((attributes & FileAttributes.Directory) != 0))
                        throw new IOException("Fingerprint requires a regular contained file.");
                }
            }
            RequireRegularArtifactPath(projectRoot, path);
            return true;
        }

        public static void PrepareArtifactDirectory(string directory, string projectRoot)
        {
            directory = ResolveContainedDirectory(projectRoot, directory);
            CheckParents();
            Directory.CreateDirectory(directory);
            CheckParents();
            void CheckParents()
            {
                for (string current = directory; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
                {
                    try
                    {
                        var attributes = File.GetAttributes(current);
                        if ((attributes & FileAttributes.ReparsePoint) != 0 || (attributes & FileAttributes.Directory) == 0)
                            throw new IOException("Artifact directories cannot traverse files, symbolic links or junctions.");
                    }
                    catch (FileNotFoundException) { }
                    catch (DirectoryNotFoundException) { }
                    if (string.Equals(current, projectRoot, PathComparison)) break;
                }
            }
        }

        private static void RequireRegularArtifactPath(string projectRoot, string path)
        {
            // A lexical project prefix alone does not contain a symlink/junction target.
            for (string current = path; !string.Equals(current, projectRoot, PathComparison); current = Path.GetDirectoryName(current))
            {
                if (string.IsNullOrEmpty(current)) throw new IOException("Artifact path has no project root.");
                var attributes = File.GetAttributes(current);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Artifact paths cannot traverse a symbolic link or junction.");
                if (current == path && (attributes & FileAttributes.Directory) != 0)
                    throw new IOException("Artifact must be a regular file.");
            }
        }

        private static FlowReportEvent ParseEvent(string json, IFlowReportCodec codec)
        {
            if (!LooksLikeJsonObject(json)) throw new InvalidDataException("Invalid JSONL event record.");
            try
            {
                FlowReportEvent item = codec.DecodeEvent(json);
                if (item == null || string.IsNullOrWhiteSpace(item.eventType))
                    throw new InvalidDataException("JSONL event is missing required fields.");
                return item;
            }
            catch (Exception ex) when (!(ex is InvalidDataException))
            {
                throw new InvalidDataException("Invalid JSONL event record.", ex);
            }
        }

        private static FlowReportSummary ParseSummary(string json, IFlowReportCodec codec)
        {
            if (!LooksLikeJsonObject(json)) throw new InvalidDataException("Invalid summary JSON.");
            try
            {
                FlowReportSummary item = codec.DecodeSummary(json);
                if (item == null || string.IsNullOrWhiteSpace(item.outcome))
                    throw new InvalidDataException("Summary is missing required fields.");
                return item;
            }
            catch (Exception ex) when (!(ex is InvalidDataException))
            {
                throw new InvalidDataException("Invalid summary JSON.", ex);
            }
        }

        private static bool LooksLikeJsonObject(string json)
        {
            string value = json?.Trim();
            return !string.IsNullOrEmpty(value) && value[0] == '{' && value[value.Length - 1] == '}';
        }

        private static string ResolveContainedDirectory(string projectRoot, string requested)
        {
            if (string.IsNullOrWhiteSpace(requested))
                throw new ArgumentException("A project-contained output directory is required.", nameof(requested));
            string full = Path.GetFullPath(Path.IsPathRooted(requested)
                ? requested
                : Path.Combine(projectRoot, requested));
            string prefix = projectRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            if (!full.StartsWith(prefix, PathComparison))
                throw new InvalidOperationException("Report directory must be inside the current Unity project.");
            return full;
        }

        private static StringComparison PathComparison => Path.DirectorySeparatorChar == '\\'
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        private static long UtcNowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        private FlowReportEvent Clone(FlowReportEvent value) => _codec.DecodeEvent(_codec.EncodeEvent(value));
        private FlowReportSummary Clone(FlowReportSummary value) => _codec.DecodeSummary(_codec.EncodeSummary(value, false));

        private static void WriteNewFileAtomically(string path, string content)
        {
            if (File.Exists(path))
                throw new InvalidOperationException("Terminal summary already exists.");
            string temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllText(temporary, content, Utf8NoBom);
                File.Move(temporary, path);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }
    }
}
