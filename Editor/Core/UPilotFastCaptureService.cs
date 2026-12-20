using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
namespace CodingRiver.UPilot
{
    // Transient Bridge association only. Python's existing Task service owns client observation/cancellation.
    internal sealed class UPilotFastCaptureService
    {
        [Serializable] private sealed class Message { public Payload payload; }
        [Serializable] private sealed class Payload { public string captureId; public FastCaptureRequest request; public long deadlineUtcMs; public bool optionalAttachment; }
        [Serializable] private sealed class Reply
        {
            public string captureId, code, serviceLifecycleId;
            public string[] outputPaths;
            public long deadlineUtcMs;
            public bool terminal;
            public FastCaptureResult result;
        }
        private sealed class Pending
        {
            internal Task<FastCaptureResult> task;
            internal CancellationTokenSource cancellation;
            internal Reply reply;
        }
        private readonly UPilotBridge bridge;
        private readonly Dictionary<string, Pending> pending = new Dictionary<string, Pending>();
        internal UPilotFastCaptureService(UPilotBridge bridge) { this.bridge = bridge; }
        internal void RegisterCommands()
        {
            bridge.Router.Register(new CommandDescriptor("fastcapture.capture", "snapshot", idempotent: false), Capture);
            bridge.Router.Register(new CommandDescriptor("fastcapture.status", "snapshot"), Status);
            bridge.Router.Register(new CommandDescriptor("fastcapture.cancel", "snapshot", idempotent: false), Cancel);
        }
        private Task Capture(string id, string json, CancellationToken token) => Execute(id, "fastcapture.capture", json, token, payload =>
        {
            // Completed associations are bounded; none are restored from disk after reload/restart.
            foreach (var key in pending.Where(p => p.Value.task.IsCompleted).Select(p => p.Key).Take(Math.Max(0, pending.Count - 127)).ToArray())
            { pending[key].cancellation.Dispose(); pending.Remove(key); }
            string identity = id, lifetime = UPilotServiceLifetime.Id;
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long deadline = payload.deadlineUtcMs > 0 ? Math.Min(payload.deadlineUtcMs, now + 10000) : now + 10000;
            var request = payload.request;
            var minimum = Logger.MinLevel;
            if (request != null) request.ExecutionConstraints = new FastCaptureExecutionConstraints { DeadlineUtcMs = deadline,
                CheckOriginalOwner = () => { if (UPilotServiceLifetime.Id != lifetime) throw new OperationCanceledException("Original service lifetime ended."); },
                ReportFailure = payload.optionalAttachment ? error => Logger.WriteDiagnostic(Logger.LogLevel.Warning, "FastCapture",
                    "Optional screenshot " + identity + ": " + error, minimum, scope: identity) : (Action<Exception>)null };
            var cts = new CancellationTokenSource();
            var task = FastCapture.CaptureAndSaveAsync(request, out var paths, cts.Token);
            var entry = new Pending { task = task, cancellation = cts, reply = new Reply { captureId = identity,
                serviceLifecycleId = lifetime, outputPaths = paths, deadlineUtcMs = deadline, code = "Pending" } };
            pending.Add(identity, entry);
            return Observe(entry);
        });
        private Task Status(string id, string json, CancellationToken token) => Execute(id, "fastcapture.status", json, token, payload => Observe(Find(payload.captureId)));
        private Task Cancel(string id, string json, CancellationToken token) => Execute(id, "fastcapture.cancel", json, token, payload =>
        { var entry = Find(payload.captureId); if (!entry.task.IsCompleted) entry.cancellation.Cancel(); return Observe(entry); });
        private Pending Find(string captureId)
        {
            if (captureId == null || !pending.TryGetValue(captureId, out var entry) || entry.reply.serviceLifecycleId != UPilotServiceLifetime.Id)
                throw new InvalidOperationException("FASTCAPTURE_ORIGINAL_TASK_UNAVAILABLE");
            return entry;
        }
        private static Reply Observe(Pending entry)
        {
            if (entry.task.IsCompleted)
            { entry.reply.result = entry.task.GetAwaiter().GetResult(); entry.reply.terminal = true; entry.reply.code = entry.reply.result.Code.ToString(); }
            return entry.reply;
        }
        private static Payload Parse(string json)
        {
            var payload = JsonUtility.FromJson<Message>(json)?.payload ?? new Payload();
            using var reader = System.Runtime.Serialization.Json.JsonReaderWriterFactory.CreateJsonReader(
                System.Text.Encoding.UTF8.GetBytes(json), System.Xml.XmlDictionaryReaderQuotas.Max);
            var document = System.Xml.Linq.XElement.Load(reader);
            var request = document.Element("payload")?.Element("request");
            if (request == null || (string)request.Attribute("type") == "null") payload.request = null;
            else if (payload.request != null)
            {
                // Preserve optional-object absence across Unity's serializer boundary.
                var region = request.Element("Region");
                if (region == null || (string)region.Attribute("type") == "null") payload.request.Region = null;
                var policy = request.Element("PixelPolicy");
                if (policy == null || (string)policy.Attribute("type") == "null") payload.request.PixelPolicy = new FastCapturePixelPolicy();
            }
            return payload;
        }
        private async Task Execute(string id, string command, string json, CancellationToken token, Func<Payload, Reply> action)
        {
            var completion = new TaskCompletionSource<Reply>(TaskCreationOptions.RunContinuationsAsynchronously);
            bridge.EnqueueTracked(id, () => {
                try { completion.TrySetResult(action(Parse(json))); }
                catch (Exception error) { completion.TrySetException(error); }
            });
            try { await bridge.SendResultAsync(id, command, await completion.Task, token); }
            catch (Exception error) { await bridge.SendErrorAsync(id, "FASTCAPTURE_BRIDGE_FAILED", error.Message, token, command, errorDetail: null, exception: error); }
        }
    }
}
