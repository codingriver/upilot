using System;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    // An absent extension preserves the exact legacy Session encoding.
    internal static class FlowStorageAbortSessionCodec
    {
        private static readonly string[] Strings = { "code", "observedCommitId", "observedSha256" };
        private static readonly string[] Numbers = { "version", "requestedAtUtcMs", "releaseDeadlineUtcMs",
            "reportDeadlineUtcMs", "observedRevision", "terminatedAtUtcMs", "observedByteCount" };

        internal static string Encode(string json, FlowV2SessionFence fence)
            => Encode(json, fence, FlowJsonCodec.ParseObject(json));
        internal static string Encode(string json, FlowV2SessionFence fence, XElement baseRoot)
        {
            if (FlowJsonSchema.Property(baseRoot, "storageAbort") != null)
                throw new FormatException("FLOW_V2_STORAGE_ABORT_BASE_INVALID");
            var receipt = fence?.storageAbort;
            if (receipt == null) return json;
            Validate(fence, receipt);
            var root = new XElement("root", new XAttribute("type", "object"));
            void Text(string name, string value) => root.Add(new XElement(name, new XAttribute("type", "string"), value));
            void Number(string name, long value) => root.Add(new XElement(name, new XAttribute("type", "number"), value.ToString(CultureInfo.InvariantCulture)));
            Text("code", receipt.code); Text("observedCommitId", receipt.observedCommitId); Text("observedSha256", receipt.observedSha256);
            Number("version", receipt.version); Number("requestedAtUtcMs", receipt.requestedAtUtcMs);
            Number("releaseDeadlineUtcMs", receipt.releaseDeadlineUtcMs); Number("reportDeadlineUtcMs", receipt.reportDeadlineUtcMs);
            Number("observedRevision", receipt.observedRevision); Number("terminatedAtUtcMs", receipt.terminatedAtUtcMs);
            Number("observedByteCount", receipt.observedByteCount);
            int end = json.LastIndexOf('}');
            return json.Substring(0, end) + ",\"storageAbort\":" + FlowCanonicalJson.Write(root) + json.Substring(end);
        }

        internal static FlowV2SessionFence Decode(string json, FlowV2SessionFence fence)
            => Decode(FlowJsonCodec.ParseObject(json), fence);
        internal static FlowV2SessionFence Decode(XElement root, FlowV2SessionFence fence)
        {
            fence.storageAbort = null;
            var value = FlowJsonSchema.Property(root, "storageAbort");
            if (value == null) return fence;
            FlowJsonCodec.RequireType(value, "object");
            var allowed = Strings.Concat(Numbers).ToArray();
            if (value.Elements().Count() != allowed.Length || value.Elements().Any(item => !allowed.Contains(FlowJsonSchema.Name(item), StringComparer.Ordinal)))
                throw new FormatException("FLOW_V2_STORAGE_ABORT_FIELDS_INVALID");
            string Text(string name) { var field = FlowJsonSchema.Property(value, name); FlowJsonCodec.RequireType(field, "string"); return field.Value; }
            long Number(string name)
            {
                var field = FlowJsonSchema.Property(value, name); FlowJsonCodec.RequireType(field, "number");
                if (!long.TryParse(field.Value, NumberStyles.None, CultureInfo.InvariantCulture, out long number))
                    throw new FormatException("FLOW_V2_STORAGE_ABORT_INTEGER_INVALID");
                return number;
            }
            var receipt = new FlowStorageAbortReceipt {
                version = checked((int)Number("version")), code = Text("code"), observedCommitId = Text("observedCommitId"),
                observedSha256 = Text("observedSha256"), observedRevision = Number("observedRevision"),
                observedByteCount = checked((int)Number("observedByteCount")), terminatedAtUtcMs = Number("terminatedAtUtcMs"),
                requestedAtUtcMs = Number("requestedAtUtcMs"), releaseDeadlineUtcMs = Number("releaseDeadlineUtcMs"),
                reportDeadlineUtcMs = Number("reportDeadlineUtcMs") };
            Validate(fence, receipt); fence.storageAbort = receipt;
            return fence;
        }

        private static void Validate(FlowV2SessionFence fence, FlowStorageAbortReceipt receipt)
        {
            // Journal recovery already binds the original writer and observed sequence; no legacy file hash/readback contract.
            bool journal = receipt.observedSha256 == "" && fence.predecessorSha256 == "";
            bool candidate = receipt.observedCommitId == fence.commitId && receipt.observedRevision == fence.revision
                && fence.writeDispatched && fence.writePermitted && (journal || receipt.observedSha256 == fence.preparedSha256
                && receipt.observedByteCount == fence.preparedByteCount);
            bool predecessor = !string.IsNullOrEmpty(fence.predecessorCommitId) && receipt.observedCommitId == fence.predecessorCommitId
                && receipt.observedRevision == fence.revision - 1 && (journal || fence.predecessorExists
                && receipt.observedSha256 == fence.predecessorSha256 && receipt.observedByteCount == fence.predecessorByteCount);
            if (receipt.version != 1 || (receipt.code != "STEP_COMPILATION_STARTED" && receipt.code != "STEP_STOPPED_IMMEDIATELY" && receipt.code != "FLOW_FINALLY_TIMEOUT")
                || !fence.storageFailed || fence.storagePending || !fence.prepareDispatched
                || string.IsNullOrWhiteSpace(fence.storageWorkId) || string.IsNullOrWhiteSpace(fence.workerIdentity)
                || string.IsNullOrWhiteSpace(fence.terminationReceiptId) || (!candidate && !predecessor)
                || receipt.observedByteCount <= 0 || !journal && receipt.observedSha256?.Length != 64
                || receipt.requestedAtUtcMs <= 0 || receipt.terminatedAtUtcMs <= 0
                || receipt.terminatedAtUtcMs >= fence.deadlineUtcMs
                || receipt.releaseDeadlineUtcMs <= 0
                || receipt.code != "FLOW_FINALLY_TIMEOUT" && receipt.releaseDeadlineUtcMs < receipt.requestedAtUtcMs
                || receipt.releaseDeadlineUtcMs > receipt.reportDeadlineUtcMs
                || receipt.terminatedAtUtcMs >= receipt.reportDeadlineUtcMs)
                throw new FormatException("FLOW_V2_STORAGE_ABORT_RECEIPT_INVALID");
        }
    }
}
