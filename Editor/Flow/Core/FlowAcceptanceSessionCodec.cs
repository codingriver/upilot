using System;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    // Shared optional extension codec. Production JsonUtility and the controlled BCL host
    // retain their original base serializer; they share this strict intent representation.
    public static class FlowAcceptanceSessionCodec
    {
        private static readonly string[] Strings = { "intentId", "operationId", "suiteRunId", "commitId" };
        private static readonly string[] Numbers = { "version", "deadlineUtcMs", "requestedAtUtcMs" };
        public static string Encode(string baseJson, FlowV2SessionFence fence)
        {
            var root = FlowJsonCodec.ParseObject(baseJson);
            return FlowTaskTerminationSessionCodec.Encode(FlowStorageAbortSessionCodec.Encode(
                EncodeAcceptance(baseJson, fence, root), fence, root), fence, root);
        }

        private static string EncodeAcceptance(string baseJson, FlowV2SessionFence fence, XElement root)
        {
            if (FlowJsonSchema.Property(root, "acceptanceCancel") != null)
                throw new FormatException("FLOW_ACCEPTANCE_CANCEL_BASE_FIELD_INVALID");
            var intent = fence?.acceptanceCancel;
            if (intent == null) return EncodeOrigin(baseJson, root, fence?.acceptanceOrigin, fence?.suiteRunId, fence?.operationId, fence?.serviceLifecycleId, fence?.editorIdentity, fence?.storagePhase, fence?.commitId, fence?.deadlineUtcMs ?? 0);
            Validate(fence, intent);
            var value = new XElement("root", new XAttribute("type", "object"));
            void Text(string name, string text) => value.Add(new XElement(name, new XAttribute("type", "string"), text));
            void Number(string name, long number) => value.Add(new XElement(name, new XAttribute("type", "number"), number.ToString(CultureInfo.InvariantCulture)));
            Text("intentId", intent.intentId); Text("operationId", intent.operationId);
            Text("suiteRunId", intent.suiteRunId); Text("commitId", intent.commitId);
            Number("version", intent.version); Number("deadlineUtcMs", intent.deadlineUtcMs); Number("requestedAtUtcMs", intent.requestedAtUtcMs);
            int end = baseJson.LastIndexOf('}');
            if (end < 0 || baseJson.Substring(end + 1).Any(ch => !char.IsWhiteSpace(ch)))
                throw new FormatException("FLOW_ACCEPTANCE_CANCEL_BASE_INVALID");
            string extended = baseJson.Substring(0, end) + ",\"acceptanceCancel\":" + FlowCanonicalJson.Write(value) + baseJson.Substring(end);
            return EncodeOrigin(extended, root, fence.acceptanceOrigin, fence.suiteRunId, fence.operationId, fence.serviceLifecycleId, fence.editorIdentity, fence.storagePhase, fence.commitId, fence.deadlineUtcMs);
        }

        public static FlowV2SessionFence Decode(string json, FlowV2SessionFence fence)
        {
            var root = FlowJsonCodec.ParseObject(json);
            return FlowTaskTerminationSessionCodec.Decode(root, FlowStorageAbortSessionCodec.Decode(root, DecodeAcceptance(root, fence)));
        }

        private static FlowV2SessionFence DecodeAcceptance(XElement root, FlowV2SessionFence fence)
        {
            if (fence == null) throw new FormatException("FLOW_ACCEPTANCE_CANCEL_FENCE_MISSING");
            var value = FlowJsonSchema.Property(root, "acceptanceCancel");
            fence.acceptanceOrigin = DecodeOrigin(root, fence.suiteRunId, fence.operationId, fence.serviceLifecycleId, fence.editorIdentity, fence.storagePhase, fence.commitId, fence.deadlineUtcMs);
            fence.acceptanceCancel = null;
            if (value == null) return fence;
            FlowJsonCodec.RequireType(value, "object");
            var allowed = Strings.Concat(Numbers).ToArray();
            if (value.Elements().Count() != allowed.Length || value.Elements().Any(item => !allowed.Contains(FlowJsonSchema.Name(item), StringComparer.Ordinal)))
                throw new FormatException("FLOW_ACCEPTANCE_CANCEL_FIELDS_INVALID");
            foreach (string name in Strings) FlowJsonCodec.RequireType(FlowJsonSchema.Property(value, name), "string");
            long Integer(string name)
            {
                var element = FlowJsonSchema.Property(value, name); FlowJsonCodec.RequireType(element, "number");
                if (!long.TryParse(element.Value, NumberStyles.None, CultureInfo.InvariantCulture, out long number))
                    throw new FormatException("FLOW_ACCEPTANCE_CANCEL_INTEGER_INVALID");
                return number;
            }
            if (Integer("version") != 1) throw new FormatException("FLOW_ACCEPTANCE_CANCEL_VERSION_UNSUPPORTED");
            var intent = new FlowAcceptanceCancelIntent {
                intentId = FlowJsonSchema.Property(value, "intentId").Value,
                operationId = FlowJsonSchema.Property(value, "operationId").Value,
                suiteRunId = FlowJsonSchema.Property(value, "suiteRunId").Value,
                commitId = FlowJsonSchema.Property(value, "commitId").Value,
                deadlineUtcMs = Integer("deadlineUtcMs"), requestedAtUtcMs = Integer("requestedAtUtcMs") };
            Validate(fence, intent); fence.acceptanceCancel = intent;
            return fence;
        }

        private static readonly string[] OriginStrings = { "suiteRunId", "operationId", "commitId", "serviceLifecycleId", "editorIdentity" };
        private static void ValidateOrigin(FlowAcceptanceOrigin origin, string suite, string operation, string service,
            string editor, string phase, string commit, long deadline)
        {
            if (origin.version != 1 || string.IsNullOrWhiteSpace(origin.suiteRunId) || origin.suiteRunId != suite
                || string.IsNullOrWhiteSpace(origin.operationId) || origin.operationId != operation
                || string.IsNullOrWhiteSpace(origin.serviceLifecycleId) || origin.serviceLifecycleId != service
                || string.IsNullOrWhiteSpace(origin.editorIdentity) || origin.editorIdentity != editor
                || string.IsNullOrWhiteSpace(origin.commitId) || origin.deadlineUtcMs <= 0
                || (phase == "Acceptance" && (origin.commitId != commit || origin.deadlineUtcMs != deadline)))
                throw new FormatException("FLOW_ACCEPTANCE_ORIGIN_IDENTITY_INVALID");
        }
        private static string EncodeOrigin(string json, XElement root, FlowAcceptanceOrigin origin, string suite, string operation,
            string service, string editor, string phase, string commit, long deadline)
        {
            if (FlowJsonSchema.Property(root, "acceptanceOrigin") != null)
                throw new FormatException("FLOW_ACCEPTANCE_ORIGIN_BASE_FIELD_INVALID");
            if (origin == null) return json; // An uncommitted intent has no acceptance origin yet.
            ValidateOrigin(origin, suite, operation, service, editor, phase ?? "", commit, deadline);
            var value = new XElement("root", new XAttribute("type", "object"));
            void Text(string name, string content) => value.Add(new XElement(name, new XAttribute("type", "string"), content));
            void Number(string name, long number) => value.Add(new XElement(name, new XAttribute("type", "number"), number.ToString(CultureInfo.InvariantCulture)));
            Text("suiteRunId", origin.suiteRunId); Text("operationId", origin.operationId); Text("commitId", origin.commitId);
            Text("serviceLifecycleId", origin.serviceLifecycleId); Text("editorIdentity", origin.editorIdentity);
            Number("version", origin.version); Number("deadlineUtcMs", origin.deadlineUtcMs);
            int end = json.LastIndexOf('}');
            if (end < 0 || json.Substring(end + 1).Any(ch => !char.IsWhiteSpace(ch)))
                throw new FormatException("FLOW_ACCEPTANCE_ORIGIN_BASE_INVALID");
            return json.Substring(0, end) + ",\"acceptanceOrigin\":" + FlowCanonicalJson.Write(value) + json.Substring(end);
        }
        private static FlowAcceptanceOrigin DecodeOrigin(XElement root, string suite, string operation,
            string service, string editor, string phase, string commit, long deadline)
        {
            var value = FlowJsonSchema.Property(root, "acceptanceOrigin");
            if (value == null) return null;
            FlowJsonCodec.RequireType(value, "object");
            var allowed = OriginStrings.Concat(new[] { "version", "deadlineUtcMs" }).ToArray();
            if (value.Elements().Count() != allowed.Length || value.Elements().Any(item => !allowed.Contains(FlowJsonSchema.Name(item), StringComparer.Ordinal)))
                throw new FormatException("FLOW_ACCEPTANCE_ORIGIN_FIELDS_INVALID");
            foreach (string name in OriginStrings) FlowJsonCodec.RequireType(FlowJsonSchema.Property(value, name), "string");
            long Integer(string name)
            {
                var item = FlowJsonSchema.Property(value, name); FlowJsonCodec.RequireType(item, "number");
                if (!long.TryParse(item.Value, NumberStyles.None, CultureInfo.InvariantCulture, out long number))
                    throw new FormatException("FLOW_ACCEPTANCE_ORIGIN_INTEGER_INVALID");
                return number;
            }
            if (Integer("version") != 1) throw new FormatException("FLOW_ACCEPTANCE_ORIGIN_VERSION_UNSUPPORTED");
            var origin = new FlowAcceptanceOrigin { suiteRunId = FlowJsonSchema.Property(value, "suiteRunId").Value,
                operationId = FlowJsonSchema.Property(value, "operationId").Value, commitId = FlowJsonSchema.Property(value, "commitId").Value,
                serviceLifecycleId = FlowJsonSchema.Property(value, "serviceLifecycleId").Value,
                editorIdentity = FlowJsonSchema.Property(value, "editorIdentity").Value, deadlineUtcMs = Integer("deadlineUtcMs") };
            ValidateOrigin(origin, suite, operation, service, editor, phase ?? "", commit, deadline);
            return origin;
        }

        private static void Validate(FlowV2SessionFence fence, FlowAcceptanceCancelIntent intent)
        {
            if (fence == null || intent.version != 1 || !Guid.TryParseExact(intent.intentId, "N", out _)
                || fence.storagePhase != "Acceptance"
                || string.IsNullOrWhiteSpace(intent.operationId) || intent.operationId != fence.operationId
                || string.IsNullOrWhiteSpace(intent.suiteRunId) || intent.suiteRunId != fence.suiteRunId
                || string.IsNullOrWhiteSpace(intent.commitId) || intent.commitId != fence.commitId
                || intent.deadlineUtcMs <= 0 || intent.deadlineUtcMs != fence.deadlineUtcMs
                || intent.requestedAtUtcMs <= 0 || intent.requestedAtUtcMs >= intent.deadlineUtcMs)
                throw new FormatException("FLOW_ACCEPTANCE_CANCEL_IDENTITY_INVALID");
        }
    }
}
