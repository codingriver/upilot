using System;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    internal static class FlowTaskTerminationSessionCodec
    {
        private static readonly string[] Strings = { "scope", "code", "detail", "status", "observedCommitId", "observedSha256", "writerIsolation" };
        private static readonly string[] Numbers = { "version", "observedByteCount", "observedRevision", "finishedAtUtcMs" };
        internal static string Encode(string json, FlowV2SessionFence fence)
            => Encode(json, fence, FlowJsonCodec.ParseObject(json));
        internal static string Encode(string json, FlowV2SessionFence fence, XElement baseRoot)
        {
            if (FlowJsonSchema.Property(baseRoot, "taskTermination") != null)
                throw new FormatException("FLOW_TASK_TERMINATION_BASE_INVALID");
            var receipt = fence?.taskTermination;
            if (receipt == null) return json;
            Validate(fence, receipt);
            var value = new XElement("root", new XAttribute("type", "object"));
            foreach (var name in Strings) value.Add(new XElement(name, new XAttribute("type", "string"),
                (string)typeof(FlowTaskTerminationReceipt).GetField(name).GetValue(receipt)));
            foreach (var name in Numbers) value.Add(new XElement(name, new XAttribute("type", "number"),
                Convert.ToString(typeof(FlowTaskTerminationReceipt).GetField(name).GetValue(receipt), CultureInfo.InvariantCulture)));
            int end = json.LastIndexOf('}');
            return json.Substring(0, end) + ",\"taskTermination\":" + FlowCanonicalJson.Write(value) + json.Substring(end);
        }
        internal static FlowV2SessionFence Decode(string json, FlowV2SessionFence fence)
            => Decode(FlowJsonCodec.ParseObject(json), fence);
        internal static FlowV2SessionFence Decode(XElement root, FlowV2SessionFence fence)
        {
            fence.taskTermination = null;
            var value = FlowJsonSchema.Property(root, "taskTermination");
            if (value == null) return fence;
            FlowJsonCodec.RequireType(value, "object");
            var allowed = Strings.Concat(Numbers).ToArray();
            if (value.Elements().Count() != allowed.Length || value.Elements().Any(item => !allowed.Contains(FlowJsonSchema.Name(item), StringComparer.Ordinal)))
                throw new FormatException("FLOW_TASK_TERMINATION_FIELDS_INVALID");
            var receipt = new FlowTaskTerminationReceipt();
            foreach (string name in Strings)
            {
                var item = FlowJsonSchema.Property(value, name); FlowJsonCodec.RequireType(item, "string");
                typeof(FlowTaskTerminationReceipt).GetField(name).SetValue(receipt, item.Value);
            }
            foreach (string name in Numbers)
            {
                var item = FlowJsonSchema.Property(value, name); FlowJsonCodec.RequireType(item, "number");
                if (!long.TryParse(item.Value, NumberStyles.None, CultureInfo.InvariantCulture, out long number))
                    throw new FormatException("FLOW_TASK_TERMINATION_INTEGER_INVALID");
                var field = typeof(FlowTaskTerminationReceipt).GetField(name);
                field.SetValue(receipt, field.FieldType == typeof(int) ? (object)checked((int)number) : number);
            }
            Validate(fence, receipt); fence.taskTermination = receipt; return fence;
        }
        private static void Validate(FlowV2SessionFence fence, FlowTaskTerminationReceipt receipt)
        {
            bool journal = receipt.observedSha256 == "" && fence.predecessorSha256 == "";
            bool candidate = receipt.observedCommitId == fence.commitId && receipt.observedRevision == fence.revision
                && fence.writeDispatched && fence.writePermitted && (journal || receipt.observedSha256 == fence.preparedSha256
                && receipt.observedByteCount == fence.preparedByteCount);
            // No permit means the original worker could not replace the checkpoint.
            bool predecessor = fence.storageFailed && !fence.writePermitted && !fence.writeDispatched
                && receipt.observedCommitId == fence.predecessorCommitId && receipt.observedRevision == fence.revision - 1
                && (journal || fence.predecessorExists && receipt.observedSha256 == fence.predecessorSha256
                && receipt.observedByteCount == fence.predecessorByteCount);
            bool isolatedReport = receipt.writerIsolation == "RevokedBeforePermit" && predecessor
                && (fence.storagePhase == "ReportCommit" || fence.storagePhase == "CaseArchive" || fence.storagePhase == "SuiteReportCommit");
            bool unresolved = receipt.writerIsolation == "Unresolved" && fence.storageFailed
                && (receipt.observedCommitId == fence.commitId && receipt.observedRevision == fence.revision
                    || receipt.observedCommitId == fence.predecessorCommitId && receipt.observedRevision == fence.revision - 1);
            bool terminated = receipt.writerIsolation == "Terminated" && !fence.storagePending && !string.IsNullOrEmpty(fence.terminationReceiptId);
            if (receipt.version != 1 || receipt.scope != "Case" && receipt.scope != "Suite"
                || receipt.status != "Failed" && receipt.status != "TimedOut" && receipt.status != "Aborted"
                || string.IsNullOrEmpty(receipt.code) || receipt.detail == null || receipt.finishedAtUtcMs <= 0
                || receipt.observedByteCount <= 0 || !journal && receipt.observedSha256?.Length != 64
                || !isolatedReport && !terminated && !unresolved || string.IsNullOrEmpty(fence.workerIdentity)
                || !candidate && !predecessor && !unresolved)
                throw new FormatException("FLOW_TASK_TERMINATION_RECEIPT_INVALID");
        }
    }
}
