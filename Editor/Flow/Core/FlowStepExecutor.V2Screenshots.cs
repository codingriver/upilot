using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    public sealed partial class FlowStepExecutor
    {
        private string _v2ScreenshotEndReady;
        private bool V2ScreenshotEligible()
        {
            var action = V2Action;
            if (string.IsNullOrEmpty(action.FastCaptureTarget) || action.Prepare != ""
                || FlowFastCaptureTarget.ExcludedStep(action.StepId)
                || (V2Occurrence.phase != "Normal" && V2Occurrence.phase != "Finally")) return false;
            // Only structural business Actions. Never walk a loop's Probe subtree.
            bool Contains(FlowNode node)
            {
                if (node is FlowAction leaf) return leaf.NodeId == action.NodeId;
                if (node is FlowSequence sequence) return sequence.Children.Any(Contains);
                if (node is FlowIf branch) return Contains(branch.Then) || Contains(branch.Else);
                return node is FlowBoundedLoop loop && Contains(loop.Body);
            }
            return _v2Plan.Cases.Any(c => Contains(c.Normal) || Contains(c.Finally));
        }
        private static string V2ScreenshotSafe(string text)
        {
            string safe = new string((text ?? "").Select(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == '.' ? c : '_').ToArray());
            return safe.Length == 0 ? "_" : safe.Substring(0, Math.Min(safe.Length, 80));
        }
        private static XElement V2ScreenshotArray(FlowStepRecord record) =>
            FlowJsonCodec.ParseJson(string.IsNullOrEmpty(record.optionalScreenshotsJson) ? "[]" : record.optionalScreenshotsJson);
        private static void V2ScreenshotReceipt(FlowStepRecord record, string boundary, XElement receipt)
        {
            var array = V2ScreenshotArray(record);
            foreach (var prior in array.Elements().Where(e => FlowJsonSchema.Property(e, "boundary")?.Value == boundary).ToArray()) prior.Remove();
            FlowJsonCodec.SetProperty(receipt, "boundary", FlowEvidenceJson.Text(boundary));
            receipt.Name = "item"; array.Add(receipt);
            record.optionalScreenshotsJson = FlowCanonicalJson.Write(array);
        }
        private void V2SubmitScreenshot(V2CallbackDraft draft, string boundary)
        {
            if (!V2ScreenshotEligible()) return;
            XElement receipt;
            try
            {
                string runId = V2Child.header.runId;
                string directory = Path.Combine(V2Child.header.reportDirectory, "artifacts", V2ScreenshotSafe(runId), "screenshots",
                    "s" + FlowCanonicalJson.Hash(V2Child.control.selectionId).Substring(0, 12),
                    "o" + V2Child.header.cursor.ToString("D4", System.Globalization.CultureInfo.InvariantCulture));
                string prefix = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff", System.Globalization.CultureInfo.InvariantCulture) + "_";
                string suffix = "_" + boundary + ".png";
                string label = V2ScreenshotSafe(string.IsNullOrEmpty(V2Action.Subtitle) ? V2Action.StepId : V2Action.Subtitle);
                int labelLimit = 240 - Path.GetFullPath(directory).Length - 1 - prefix.Length - suffix.Length;
                if (labelLimit < 1) throw new PathTooLongException("Original Flow screenshot directory exceeds FastCapture's path budget.");
                string path = Path.Combine(directory, prefix + label.Substring(0, Math.Min(label.Length, labelLimit)) + suffix);
                void Owner()
                {
                    if (_suiteStorageDisposed || _v2SafetyStop || _v2FinallyRevoked || _v2Failure != null
                        || V2Child?.header.runId != runId || V2Child.header.terminal
                        || V2Child.header.cancelRequested || _acceptedV2.suite.cancelRequested)
                        throw new OperationCanceledException("Original optional screenshot owner ended.");
                }
                string json = _host is IFlowOptionalScreenshotHost screenshots
                    ? screenshots.SubmitOptionalScreenshot(V2Action.FastCaptureTarget, path, runId, V2Record.instanceId,
                        V2ContextJson(), V2CurrentDeadline, Owner)
                    : "{\"status\":\"skipped\",\"reason\":\"hostUnsupported\"}";
                receipt = FlowJsonCodec.ParseObject(json);
            }
            catch (Exception error)
            {
                // Attachment refusal must not turn an otherwise valid business Action into a failure.
                receipt = FlowJsonCodec.ParseObject("{\"status\":\"skipped\"}");
                FlowJsonCodec.SetProperty(receipt, "reason", FlowEvidenceJson.Text(error.ToString()));
                V2ReportWarning("Flow", "Optional screenshot: " + error, V2Record.instanceId);
            }
            V2ScreenshotReceipt(draft.Record, boundary, receipt);
            draft.Changed = true;
        }
    }
}
