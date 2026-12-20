using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.IO;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using UnityEngine;

namespace CodingRiver.UPilot.Tests
{
    // Exercise the real writer and verifier on an owned fixture, without logging 100 MiB to Unity.
    [FlowStep("acceptance.capture_seal_contract", Subtitle = "验证写端封口与磁盘审计边界")]
    public sealed class FlowCaptureSealContractStep : FlowObjectStepBase
    {
        private Task<(long bytes, long receiptMs, long auditMs)> _work;
        private CancellationTokenSource _stop;
        private readonly ConcurrentQueue<string> _warnings = new();
        private string _run;
        private void OnWarning(string message, string stack, LogType type)
        {
            if (type == LogType.Warning && message.Contains("[UPilot][Flow][CaptureRead]") && message.Contains(" run=" + _run + " ")) _warnings.Enqueue(message);
        }
        protected override string[] AllowedModes => new[] { "edit" };
        protected override string[] Requirements => new[] { "authoritativeEditor", "writeAccess" };
        protected override FlowArgumentSchema Arguments => new FlowArgumentSchema().String("workspaceId", required: true);
        protected override FlowArgumentSchema Outputs => new FlowArgumentSchema().Integer("rangeBytes", required: true)
            .Integer("receiptMs", required: true).Integer("auditMs", required: true);

        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            var resource = ObserveResource(context.RunId, context.InstanceId, context.Arguments.String("workspaceId"));
            var facts = FlowStepJsonCodec.ParseObject(resource.FactsJson);
            Require(resource.Terminal && resource.Verified && !FlowCapabilityJson.Boolean(facts, "released"), "workspace");
            string path = Path.Combine(FlowCapabilityJson.String(facts, "path", required: true), FlowUnityLogFormat.FileName);
            string root = Directory.GetParent(Application.dataPath).FullName, owner = context.RunId;
            _stop = new CancellationTokenSource(); var token = _stop.Token;
            _run = owner; Application.logMessageReceivedThreaded += OnWarning;
            _work = Task.Run(() => Check(root, path, owner, token), token);
        }
        protected override void Observe(FlowCommittedPhase phase, FlowStepContext context)
        {
            if (!_work.IsCompleted) return;
            var result = _work.GetAwaiter().GetResult();
            context.PublishOutput("rangeBytes", result.bytes); context.PublishOutput("receiptMs", result.receiptMs);
            context.PublishOutput("auditMs", result.auditMs); Succeed();
        }
        public override void Cancel(FlowStepContext context) { _stop?.Cancel(); base.Cancel(context); }
        public override string Cleanup(FlowStepContext context)
        {
            if (_work != null && !_work.IsCompleted) { _stop?.Cancel(); return ResultJson("Running"); }
            Application.logMessageReceivedThreaded -= OnWarning;
            _stop?.Dispose(); _stop = null; return base.Cleanup(context);
        }
        private static void Require(bool valid, string field)
        { if (!valid) throw new InvalidDataException("FLOW_SEAL_CONTRACT: " + field); }
        private async Task CheckHandoffEdges(string path, string owner, CancellationToken token)
        {
            ConsoleCaptureManifest Session() => new ConsoleCaptureManifest { sessionId = Guid.NewGuid().ToString("N"), ownerId = owner,
                requestKey = "checkpoint", jsonlPath = path, nextSequence = 1, totalCount = 1 };
            FlowConsoleRecord Row(long n) => new FlowConsoleRecord { sequence = n, logType = "Error", message = "original message" };
            var m = Session(); var w = new FlowUnityLogWriter(m, new FlowUnityLogWriter.Position(), collectWriterHeaders: true, scopedPolicy: true);
            Require(w.Offer(Row(0), 5), "offer first"); await w.Flush(1).ConfigureAwait(false);
            var h = w.Freeze(m); string origin = h.checkpointOwner;
            h.checkpointOwner = "different";
            try { FlowUnityLogWriter.Restore(h); throw new Exception("Cross-owner handoff accepted"); }
            catch (InvalidDataException e) when (e.Message == "FLOW_CAPTURE_HANDOFF_IDENTITY") { }
            h.checkpointOwner = origin;
            var resumed = FlowUnityLogWriter.Restore(h); await resumed.Flush(1, true).ConfigureAwait(false); resumed.Snapshot(m);
            Require(m.sha256 == h.knownWholeHash && m.captureRecoveryReadBytes == 0 && m.captureSealHashReadBytes == 0, "unchanged prefix was reread");
            // An old receipt has no private writer checkpoint. It must never be promoted to a trusted Stop.
            m.finishedAtUtcMs = 1; h.checkpointSession = null; var cold = FlowUnityLogWriter.Restore(h);
            await cold.Flush(1, true).ConfigureAwait(false); cold.Snapshot(m);
            Require(m.captureRecoveryReadBytes == m.fileBytes && m.sha256 == h.knownWholeHash && cold.TakeSealReceipt(m, "frozen") == null, "historical receipt promotion");
            // A later Capture can append to the same physical file. The identical one-record read
            // must change from file to segment, not warn twice or read the new tail.
            m.artifactLayoutVersion = 4;
            int QueryNotices(string scope) => _warnings.Count(s => s.Contains("session=" + m.sessionId + " ") &&
                s.Contains("stage=query scope=" + scope + " "));
            void QueryOne()
            {
                var q = UPilotConsoleCaptureService.ReadCaptureFiles(m, new ConsoleCaptureReadPayload { fromSequence = 0, toSequence = 0 }, token);
                Require(q.ok && q.scanComplete && q.totalMatchCount == 1, "one-record query");
            }
            QueryOne(); Require(QueryNotices("file") == 1 && QueryNotices("capture") == 0, "one full-file query warning");
            using (var tail = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read))
            {
                FlowUnityLogFormat.Start(tail, "next-session", owner); FlowUnityLogFormat.Write(tail, Row(0));
            }
            QueryOne(); Require(QueryNotices("file") == 1 && QueryNotices("capture") == 1, "one segment query warning");
            // Independent fixture: an altered prior epoch must not be blessed by the final materialization pass.
            using (var empty = new FileStream(path, FileMode.Truncate, FileAccess.Write)) { }
            m = Session(); w = new FlowUnityLogWriter(m, new FlowUnityLogWriter.Position(), collectWriterHeaders: true);
            Require(w.Offer(Row(0), 5), "offer tamper test"); await w.Flush(1).ConfigureAwait(false);
            resumed = FlowUnityLogWriter.Restore(w.Freeze(m));
            using (var f = new FileStream(path, FileMode.Open, FileAccess.Write)) { f.Position = f.Length - 3; f.WriteByte((byte)'X'); }
            m.totalCount = m.nextSequence = 2; Require(resumed.Offer(Row(1), 5), "offer tail");
            try { await resumed.Flush(2, true).ConfigureAwait(false); throw new Exception("Changed handoff prefix was accepted"); }
            catch (InvalidDataException e) when (e.Message == "FLOW_CAPTURE_HANDOFF_HASH") { Require(FlowUnityLogFormat.FailureContext(e).Contains("stage=sealHash"), "failed read cost"); }
            Require(resumed.Error != null, "damaged writer cannot issue receipt");
            using (var empty = new FileStream(path, FileMode.Truncate, FileAccess.Write)) { }
            token.ThrowIfCancellationRequested();
        }
        private async Task<(long, long, long)> Check(string root, string path, string owner, CancellationToken token)
        {
            const int count = 2048;
            var m = new ConsoleCaptureManifest { sessionId = Guid.NewGuid().ToString("N"), ownerId = owner,
                captureSource = "Flow", requestKey = "seal-contract", ownerTokenSha256 = new string('1', 64),
                jsonlPath = path, artifactLayoutVersion = 4, totalCount = count, nextSequence = count, finishedAtUtcMs = 1 };
            // CreateNew protects pre-existing files; the executor owns the enclosing Workspace and its release.
            using (new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            try
            {
                await CheckHandoffEdges(path, owner, token).ConfigureAwait(false);
                var writer = new FlowUnityLogWriter(m, new FlowUnityLogWriter.Position(), collectWriterHeaders: true);
                writer.Mark(owner, false, 0); writer.Mark(owner, true, count);
                string body = new string('p', 50 * 1024);
                for (int n = 0; n < count; n++)
                {
                    token.ThrowIfCancellationRequested();
                    Require(writer.Offer(new FlowConsoleRecord { sequence = n, logType = n % 2 == 0 ? "Warning" : "Error", message = body }, count), "offer");
                    m.totalCount = m.nextSequence = n + 1;
                    if (n == count / 3 || n == 2 * count / 3)
                    {
                        await writer.Flush(n + 1).ConfigureAwait(false); var checkpoint = writer.Freeze(m);
                        Require(checkpoint.checkpointSession == m.sessionId, "controlled handoff"); writer = FlowUnityLogWriter.Restore(checkpoint);
                    }
                }
                await writer.Flush(count, true).ConfigureAwait(false); writer.Snapshot(m);
                using var json = new MemoryStream(); new DataContractJsonSerializer(typeof(ConsoleCaptureManifest)).WriteObject(json, m);
                string frozen = Encoding.UTF8.GetString(json.ToArray()); var seal = writer.TakeSealReceipt(m, frozen);
                Require(seal != null && seal.AfterHandoff && m.fileBytes > 100L * 1024 * 1024 &&
                    m.captureRecoveryReadBytes == 0 && m.captureSealHashReadBytes == m.fileBytes, "two reloads, one raw v2 hash pass");
                bool Verify(FlowUnityLogWriter.SealReceipt proof, string identity)
                {
                    bool? readBack = null;
                    var result = UPilotCaptureFileVerifier.VerifyStoppedFilesFrozen(m, identity, root, null, token, token.ThrowIfCancellationRequested,
                        writerReceipt: proof, acceptHeaders: (h, fromDisk) => {
                            Require(readBack == null, "one header source"); readBack = fromDisk;
                            Require(h.codes == seal.Headers.codes && h.levels.Length == seal.Headers.levels.Length &&
                                h.levels[0] == seal.Headers.levels[0] && h.levels[1] == seal.Headers.levels[1], "hot/cold projection mismatch");
                        });
                    Require(result.Length == 1 && result[0].sha256 == m.sha256 && result[0].bytes == m.fileBytes, "artifact");
                    Require(readBack.HasValue, "missing compact headers for alternating levels");
                    return !readBack.Value;
                }
                int Notices(string stage, string scope = "file") => _warnings.Count(s => s.Contains("session=" + m.sessionId + " ") &&
                    s.Contains("stage=" + stage + " scope=" + scope + " ") && s.Contains("plannedBytes=" + m.fileBytes + " "));
                Require(Notices("sealHash") == 1, "one notice for the whole seal pass, not one per piece");
                var partial = UPilotConsoleCaptureService.ReadCaptureFiles(m, new ConsoleCaptureReadPayload { fromSequence = 0, toSequence = 0 }, token);
                var empty = UPilotConsoleCaptureService.ReadCaptureFiles(m, new ConsoleCaptureReadPayload { fromSequence = count, toSequence = count }, token);
                Require(partial.ok && partial.scanComplete && partial.totalMatchCount == 1 && empty.ok && empty.scanComplete && empty.totalMatchCount == 0 &&
                    !_warnings.Any(s => s.Contains("stage=query ") && s.Contains("session=" + m.sessionId + " ")), "partial and empty queries must be silent");
                var timer = Stopwatch.StartNew(); Require(Verify(seal, frozen), "fast path"); long receiptMs = timer.ElapsedMilliseconds;
                Require(Notices("stopVerify") == 0, "a writer receipt is not a full read");
                timer.Restart(); Require(!Verify(null, frozen), "independent read"); long auditMs = timer.ElapsedMilliseconds;
                Require(Notices("stopVerify") == 1, "one native audit notice, separate from the seal");
                int seen = 0;
                seal.Headers.Visit(1, count, row => { Require(row.sequence == ++seen && row.logType == (seen % 2 == 0 ? "Warning" : "Error"), "projected headers"); }, token.ThrowIfCancellationRequested);
                Require(seen == count - 1, "header coverage");
                try { Verify(seal, frozen + " "); throw new Exception("Wrong receipt accepted"); }
                catch (InvalidDataException e) when (e.Message == "FLOW_CAPTURE_WRITER_RECEIPT_IDENTITY") { }
                var stamp = File.GetLastWriteTimeUtc(path);
                using (var file = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None))
                { file.Position = file.Length - 3; file.WriteByte((byte)'q'); }
                File.SetLastWriteTimeUtc(path, stamp);
                Require(Verify(seal, frozen), "writer receipt is not a proof of independent body integrity");
                void MustDetectReplacement(FlowUnityLogWriter.SealReceipt proof)
                {
                    try { Verify(proof, frozen); throw new Exception("Changed log payload was not detected by readback"); }
                    catch (InvalidDataException e) when (e.Message == "FLOW_UNITY_LOG_HASH") { Require(FlowUnityLogFormat.FailureContext(e).Contains("stage=stopVerify"), "failed audit cost"); }
                }
                MustDetectReplacement(null);
                File.SetLastWriteTimeUtc(path, stamp.AddMinutes(1)); MustDetectReplacement(seal);
                Require(Notices("stopVerify") == 3, "each independent or fallback read warns before the SHA failure");
                using (var file = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None)) file.SetLength(file.Length - 1);
                try { Verify(seal, frozen); throw new Exception("Truncated log accepted"); }
                catch (EndOfStreamException e) when (e.Message == "FLOW_CAPTURE_RANGE_INCOMPLETE") { }
                return (m.fileBytes, receiptMs, auditMs);
            }
            finally { File.Delete(path); }
        }
    }
}
