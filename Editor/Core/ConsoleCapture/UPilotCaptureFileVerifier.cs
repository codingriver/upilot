using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
namespace CodingRiver.UPilot.Flow
{
    internal static class UPilotCaptureFileVerifier
    {
        internal static FlowReportArtifact[] VerifyStoppedFiles(ConsoleCaptureManifest manifest,
            string expectedJson, string projectRoot,
            Action<FlowReportArtifact[]> register, CancellationToken cancellationToken) =>
            VerifyStoppedFilesFrozen(manifest, expectedJson, projectRoot, register, cancellationToken, null);
        internal static FlowReportArtifact[] VerifyStoppedFilesFrozen(ConsoleCaptureManifest manifest,
            string expectedJson, string projectRoot,
            Action<FlowReportArtifact[]> register, CancellationToken cancellationToken, Action checkOriginalOwner, Action<FlowCaptureLevelSpan[],string> acceptProjection = null,
            FlowUnityLogWriter.SealReceipt writerReceipt = null, Action<FlowCaptureWriterHeaders, bool> acceptHeaders = null, string readReason = null)
        {
            checkOriginalOwner?.Invoke();
            if (manifest?.artifactLayoutVersion == 4)
            {
                if (manifest.active || manifest.finishedAtUtcMs <= 0 || !string.IsNullOrEmpty(manifest.lastError) || manifest.droppedCount != 0 || manifest.nextSequence != manifest.committedNext || manifest.totalCount != manifest.nextSequence || (manifest.fileBytes == 0) != (manifest.totalCount == 0))
                    throw new InvalidDataException("STEP_CAPTURE_RANGE_INCOMPLETE");
                if (!UPilotOutputRetention.IsInside(manifest.jsonlPath, projectRoot)) throw new InvalidDataException("FLOW_NATIVE_PATH_OUTSIDE_PROJECT");
                UPilotOutputRetention.RequireSafePath(manifest.jsonlPath);
                var range = UPilotConsoleCaptureService.Range(manifest,projectRoot); long next = 0; FlowConsoleRecord last = null;
                var index = manifest.flowBookmarks;
                bool indexed = !string.IsNullOrEmpty(index?.captureSessionId);
                int anchor = 0;
                if (indexed && (index.captureSessionId != range.recordId || index.segmentId != range.recordId + ":0" ||
                    index.anchors == null || index.anchors.Length == 0 || index.anchors[0].sequenceAtCursor != 0))
                    throw new InvalidDataException("FLOW_CAPTURE_INDEX_IDENTITY");
                if (writerReceipt != null && acceptHeaders != null && indexed && !manifest.ManuallyPreempted &&
                    VerifyWriterEnvelope(manifest, expectedJson, writerReceipt, range, () => { cancellationToken.ThrowIfCancellationRequested(); checkOriginalOwner?.Invoke(); }))
                {
                    acceptHeaders(writerReceipt.Headers, false);
                    var declared = new[] { range }; register?.Invoke(declared); return declared;
                }
                // After Domain Reload there is no writer proof. Use the independent frame/SHA pass
                // to derive the same compact headers, even for rapidly alternating levels. This is
                // still fullReadback; only a second disk scan for diagnostic policy is avoided.
                var diskHeaders = indexed && acceptHeaders != null ? new FlowUnityLogWriter.HeaderBuilder() : null;
                var caseStart = indexed ? index.marks?.SingleOrDefault(m => !m.endExclusive && m.instanceId == range.runId) : null;
                var suffix = caseStart != null && caseStart.sequence > 0 ? index.Exact(caseStart.sequence) : null;
                using var suffixHash = suffix != null && acceptProjection != null ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
                List<FlowCaptureLevelSpan> levels = indexed && acceptProjection != null ? new() : null;
                void Located(FlowConsoleRecord row, long offset)
                {
                    if (indexed && anchor < index.anchors.Length && index.anchors[anchor].sequenceAtCursor == row.sequence)
                    {
                        var point = index.anchors[anchor++];
                        if (point.fileByteOffset != offset || point.fileLineAtCursor != row.firstLine) throw new InvalidDataException("FLOW_CAPTURE_INDEX_COORDINATES");
                    }
                    if (diskHeaders != null && !diskHeaders.Add(row)) diskHeaders = null;
                    if (levels == null) return;
                    var span = levels.Count == 0 ? null : levels[levels.Count - 1];
                    if (span == null || span.level != row.logType || span.source != row.diagnosticSource)
                    {
                        if (levels.Count >= 512 || (row.diagnosticSource?.Length ?? 0) > 128) { levels = null; return; }
                        levels.Add(span = new FlowCaptureLevelSpan { from = row.sequence, level = row.logType, source = row.diagnosticSource });
                    }
                    span.to = checked(row.sequence + 1);
                }
                FlowUnityLogFormat.VerifyFull(range, () => { cancellationToken.ThrowIfCancellationRequested(); checkOriginalOwner?.Invoke(); }, row => { if (row.sequence != next++) throw new InvalidDataException("FLOW_CAPTURE_SEQUENCE_GAP"); last = row; }, Located, suffix?.fileByteOffset ?? long.MaxValue, suffixHash,
                    reason: readReason ?? (manifest.ManuallyPreempted ? "manualStop" : writerReceipt != null ? "fileChanged" : "independentAudit"));
                if (indexed)
                {
                    var tail = index.anchors[index.anchors.Length - 1];
                    if (anchor != index.anchors.Length - 1 || tail.sequenceAtCursor != next || tail.fileByteOffset != checked(range.offset + range.bytes)
                        || tail.fileLineAtCursor < 1 || range.bytes > 0 && tail.fileLineAtCursor != checked(range.lastLine + 1))
                        throw new InvalidDataException("FLOW_CAPTURE_INDEX_TAIL");
                    foreach (var mark in index.marks ?? throw new InvalidDataException("FLOW_CAPTURE_MARKS_MISSING"))
                        if (string.IsNullOrEmpty(mark.instanceId) || index.Exact(mark.sequence) == null) throw new InvalidDataException("FLOW_CAPTURE_MARK_NOT_COMMITTED");
                }
                if (manifest.ManuallyPreempted)
                    UPilotConsoleCaptureService.VerifyRunnerStopRecord(UnityEngine.JsonUtility.FromJson<ConsoleCaptureManifest>(expectedJson), last);
                if (next != manifest.nextSequence) throw new InvalidDataException("FLOW_CAPTURE_SEQUENCE_GAP");
                var compact = diskHeaders?.Finish(next);
                if (compact != null) acceptHeaders(compact, true);
                if (indexed) acceptProjection?.Invoke(compact == null ? levels?.ToArray() : null, suffixHash == null ? null : FlowUnityLogFormat.Hex(suffixHash.GetHashAndReset()));
                var verified = new[] { range }; register?.Invoke(verified); return verified;
            }
            if (manifest == null || manifest.active || manifest.finishedAtUtcMs <= 0
                || string.IsNullOrEmpty(manifest.sessionId) || string.IsNullOrEmpty(manifest.sha256)
                || (manifest.segmentCount < 1 && !manifest.EmptyEvidence) || !string.IsNullOrEmpty(manifest.lastError))
                throw new InvalidDataException("STEP_CAPTURE_STOP_UNCONFIRMED");
            projectRoot = Path.GetFullPath(projectRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var expectedRoot = FlowEditorModules.Current.Definitions.ParseObject(expectedJson);
            var handles = new List<FileStream>();
            var files = new List<FlowReportArtifact>();
            try
            {
                FlowReportArtifact Hold(string kind, string path, HashAlgorithm aggregate = null, MemoryStream metadata = null)
                {
                    cancellationToken.ThrowIfCancellationRequested(); checkOriginalOwner?.Invoke();
                    path = Path.GetFullPath(path);
                    if (!UPilotOutputRetention.IsInside(path, projectRoot))
                        throw new InvalidDataException("FLOW_NATIVE_PATH_OUTSIDE_PROJECT");
                    UPilotOutputRetention.RequireSafePath(path);
                    var info = new FileInfo(path);
                    long modified = info.LastWriteTimeUtc.Ticks;
                    var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
                    handles.Add(stream);
                    long length = stream.Length, total = 0;
                    const int maximumMetadataBytes = 4 * 1024 * 1024;
                    if (metadata != null && length > maximumMetadataBytes) throw new InvalidDataException("STEP_CAPTURE_MANIFEST_TOO_LARGE");
                    using var hash = SHA256.Create();
                    var buffer = new byte[65536]; int read;
                    while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested(); checkOriginalOwner?.Invoke();
                        hash.TransformBlock(buffer, 0, read, null, 0);
                        aggregate?.TransformBlock(buffer, 0, read, null, 0);
                        total = checked(total + read);
                        if (metadata != null)
                        {
                            if (total > maximumMetadataBytes) throw new InvalidDataException("STEP_CAPTURE_MANIFEST_TOO_LARGE");
                            metadata.Write(buffer, 0, read);
                        }
                    }
                    hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                    info.Refresh(); UPilotOutputRetention.RequireSafePath(path);
                    if (!info.Exists || total != length || stream.Length != length || info.Length != length
                        || info.LastWriteTimeUtc.Ticks != modified)
                        throw new IOException("Capture artifact changed during verification.");
                    var artifact = new FlowReportArtifact {
                        kind = kind, path = path, bytes = total,
                        projectRelativePath = path.Substring(projectRoot.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Replace('\\', '/'),
                        sha256 = string.Concat(hash.Hash.Select(value => value.ToString("x2")))
                    };
                    files.Add(artifact);
                    return artifact;
                }
                bool sharedMetadata = string.Equals(Path.GetFullPath(manifest.manifestPath), Path.GetFullPath(manifest.summaryPath),
                    Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
                if (sharedMetadata != manifest.UsesCompactArtifacts)
                    throw new InvalidDataException("CAPTURE_METADATA_ALIAS_INVALID");
                // Each logical role is still declared. A compact terminal manifest is held and hashed once.
                var pathsToVerify = sharedMetadata
                    ? new[] { ("consoleCapture.manifest", manifest.manifestPath) }
                    : new[] { ("consoleCapture.manifest", manifest.manifestPath), ("consoleCapture.summary", manifest.summaryPath) };
                foreach (var (kind, path) in pathsToVerify)
                {
                    using var metadata = new MemoryStream();
                    Hold(kind, path, metadata: metadata);
                    metadata.Position = 0;
                    using var reader = new StreamReader(metadata, new UTF8Encoding(false, true), true);
                    var root = FlowEditorModules.Current.Definitions.ParseObject(reader.ReadToEnd());
                    cancellationToken.ThrowIfCancellationRequested(); checkOriginalOwner?.Invoke();
                    foreach (var key in new[] { "sessionId", "active", "finishedAtUtcMs", "nextSequence",
                        "sha256", "fileBytes", "segmentCount", "ownerId", "requestKey" }.Concat(
                            manifest.artifactLayoutVersion == ConsoleCaptureManifest.SparseArtifactLayout ? new[] { "artifactLayoutVersion", "totalCount", "droppedCount", "lastError" }
                            : sharedMetadata ? new[] { "artifactLayoutVersion" } : Array.Empty<string>()).Concat(manifest.ManuallyPreempted
                                ? new[] { "stopDisposition", "stopInitiator", "stopOperationId", "stopSelection", "stopRequestedAtUtcMs" }
                                : Array.Empty<string>()))
                    {
                        var expected = expectedRoot.Element(key);
                        var actual = root.Element(key);
                        if (actual == null || expected == null || actual.Value != expected.Value
                            || (string)actual.Attribute("type") != (string)expected.Attribute("type"))
                            throw new InvalidDataException("STEP_CAPTURE_MANIFEST_MISMATCH: " + key);
                    }
                }
                if (sharedMetadata)
                {
                    var metadata = files[0];
                    files.Add(new FlowReportArtifact { kind = "consoleCapture.summary", path = metadata.path,
                        projectRelativePath = metadata.projectRelativePath, bytes = metadata.bytes, sha256 = metadata.sha256 });
                }
                string directory = Path.GetDirectoryName(Path.GetFullPath(manifest.jsonlPath));
                string[] Inventory()
                {
                    checkOriginalOwner?.Invoke();
                    return Directory.GetFiles(directory, "console*.jsonl")
                    .OrderBy(p => Path.GetFileName(p).Equals(UPilotOutputPaths.Files.ConsoleLog, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                    .ThenBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase).ToArray();
                }
                var paths = Inventory();
                if (paths.Length != manifest.segmentCount || paths.Length != 0 && !paths.Contains(Path.GetFullPath(manifest.jsonlPath),
                    StringComparer.OrdinalIgnoreCase)) throw new InvalidDataException("STEP_CAPTURE_SEGMENTS_INVALID");
                using var sha = SHA256.Create();
                long bytes = 0;
                foreach (var path in paths)
                {
                    // The held handle supplies both hashes in one pass and remains write/delete locked
                    // until the complete inventory, aggregate and registration have been verified.
                    var artifact = Hold("consoleCapture.segment", path, sha);
                    bytes = checked(bytes + artifact.bytes);
                }
                sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                string digest = string.Concat(sha.Hash.Select(b => b.ToString("x2")));
                if (bytes != manifest.fileBytes || !string.Equals(digest, manifest.sha256, StringComparison.OrdinalIgnoreCase)
                    || !paths.SequenceEqual(Inventory()))
                    throw new InvalidDataException("STEP_CAPTURE_FILES_CHANGED");
                var result = files.ToArray();
                checkOriginalOwner?.Invoke(); register?.Invoke(result);
                return result;
            }
            finally { foreach (var stream in handles) stream.Dispose(); }
        }


        // Diagnostic-only: verify the original writer's envelope, NOT the on-disk payload hash.
        // Unknown freshness (append or touched file) selects the independent full audit. Actual
        // truncation, identity/coordinate mismatch or failed ownership stays an error.
        private static bool VerifyWriterEnvelope(ConsoleCaptureManifest m, string expectedJson, FlowUnityLogWriter.SealReceipt seal,
            FlowReportArtifact range, Action guard)
        {
            guard();
            if (seal.Session != m.sessionId || !string.Equals(seal.ManifestJson, expectedJson, StringComparison.Ordinal) ||
                range.offset < 0 || range.bytes < 0 || m.totalCount < 0 || string.IsNullOrEmpty(m.ownerId) || string.IsNullOrEmpty(m.requestKey) ||
                string.IsNullOrEmpty(m.ownerTokenSha256) || m.captureSource != "Flow" || Path.GetFileName(range.path) != FlowUnityLogFormat.FileName)
                throw new InvalidDataException("FLOW_CAPTURE_WRITER_RECEIPT_IDENTITY");
            long end = checked(range.offset + range.bytes);
            var idx = m.flowBookmarks; var head = idx.anchors[0]; var tail = idx.anchors[idx.anchors.Length - 1];
            if (tail.sequenceAtCursor != m.committedNext || tail.fileByteOffset != end || tail.fileLineAtCursor < 1 ||
                (range.bytes == 0 ? (idx.anchors.Length != 1 || range.firstLine != 0 || range.lastLine != 0 || range.sha256 != FlowUnityLogFormat.EmptyHash)
                  : (range.firstLine <= 0 || head.fileLineAtCursor != checked(range.firstLine + 1) || tail.fileLineAtCursor != checked(range.lastLine + 1))))
                throw new InvalidDataException("FLOW_CAPTURE_WRITER_RECEIPT_BOUNDS");
            for (int i = 1; i < idx.anchors.Length; i++)
            {
                if ((i & 127) == 0) guard();
                var a = idx.anchors[i-1]; var b = idx.anchors[i];
                if (b.sequenceAtCursor <= a.sequenceAtCursor || b.fileLineAtCursor <= a.fileLineAtCursor || b.fileByteOffset <= a.fileByteOffset)
                    throw new InvalidDataException("FLOW_CAPTURE_WRITER_RECEIPT_ORDER");
            }
            foreach (var mark in idx.marks ?? throw new InvalidDataException("FLOW_CAPTURE_MARKS_MISSING"))
            { guard(); if (string.IsNullOrEmpty(mark.instanceId) || idx.Exact(mark.sequence) == null) throw new InvalidDataException("FLOW_CAPTURE_MARK_NOT_COMMITTED"); }
            if (range.bytes == 0 && end == 0) return true; // empty first slot need not create unity.log
            using var file = new FileStream(range.path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (file.Length < end) throw new EndOfStreamException("FLOW_CAPTURE_RANGE_INCOMPLETE");
            if (range.bytes == 0) return true;
            FlowUnityLogFormat.CheckHeader(file, range.offset, range.bytes, m.sessionId, m.ownerId);
            if (file.Position != head.fileByteOffset) throw new InvalidDataException("FLOW_CAPTURE_WRITER_HEADER_BOUNDARY");
            guard();
            return file.Length == end && File.GetLastWriteTimeUtc(range.path).Ticks == seal.LastWriteUtcTicks;
        }

    }
}
