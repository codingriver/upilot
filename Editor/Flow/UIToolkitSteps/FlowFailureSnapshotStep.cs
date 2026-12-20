using System;
using System.Threading;
using System.Globalization;
using System.Linq;
using CodingRiver.UPilot.Flow;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Optional failure attachment; preserve the original Case outcome.</summary>
    [FlowStep("upilot.flow.failure_snapshot", Subtitle = "采集失败界面截图", TimeoutSeconds = 20, Description = "尝试提交失败窗口截图附件；记录路径后继续，截图失败不改变原始 Case 结果。")]
    public sealed class FlowFailureSnapshotStep : FlowPhasedStepBase, IFlowStepMetadataProvider
    {
        private Receipt _receipt;
        private EditorWindow _target;
        private readonly CancellationTokenSource _captureCancellation = new CancellationTokenSource();
        [Serializable] private sealed class Context { public CaseExecution caseExecution; public Receipt checkpoint; }
        [Serializable] private sealed class CaseExecution
        {
            public string contract, runId, operationId, instanceId, phase, caseErrorCode;
            public bool normalFailed, normalTimedOut;
            public Failure[] normalFailures;
        }
        [Serializable] private sealed class Failure { public string instanceId, nodeId, status, errorCode; public long finishedAtUtcMs; }
        [Serializable] private sealed class Receipt
        {
            public string contract = "upilot.flow.failure-snapshot-receipt/1", targetPolicy, targetInstanceId, targetFullTypeName, skipReason;
            public string originalRunId, originalOperationId, originalInstanceId, caseErrorCode;
            public bool normalFailed, normalTimedOut, snapshotProposed;
            public FlowOptionalScreenshot.Receipt attachment;
            public string[] originalFailureInstanceIds;
        }
        public FlowStepMetadata DescribeMetadata() => new FlowStepMetadata {
            argumentEncoding = "json", recoverySupport = "supported",
            outputSchema = "{\"type\":\"object\",\"properties\":{\"screenshot\":{\"type\":\"object\"}},\"additionalProperties\":false}",
            argumentSchema = "{\"type\":\"object\",\"properties\":{\"contract\":{\"type\":\"string\",\"enum\":[\"upilot.flow.failure-snapshot/1\"]},\"targetPolicy\":{\"type\":\"string\",\"enum\":[\"fixture-host\",\"focused-window\"]}},\"required\":[\"contract\",\"targetPolicy\"],\"additionalProperties\":false}"
        };
        private static string Parse(string arguments)
        {
            var value = FlowCapabilityJson.Object(arguments, "contract", "targetPolicy");
            if (FlowCapabilityJson.String(value, "contract", required: true) != "upilot.flow.failure-snapshot/1")
                throw new FormatException("FLOW_FAILURE_SNAPSHOT_CONTRACT_INVALID");
            string policy = FlowCapabilityJson.String(value, "targetPolicy", required: true);
            if (policy != "fixture-host" && policy != "focused-window") throw new FormatException("FLOW_FAILURE_SNAPSHOT_TARGET_POLICY_INVALID");
            return policy;
        }
        public override string Validate(string runId, string instanceId, string contextJson, string arguments)
        {
            try { Parse(arguments); return ValidationOk(); }
            catch (Exception error)
            {
                return ValidationError("FLOW_FAILURE_SNAPSHOT_ARGUMENT_INVALID", "Failure Snapshot requires an explicit supported target policy.", error);
            }
        }
        public override void Execute(string runId, string instanceId, string contextJson, string arguments)
        {
            if (!AcceptedExecution) throw new InvalidOperationException("FLOW_FAILURE_SNAPSHOT_ORIGINAL_CALLBACK_REQUIRED");
            string policy = Parse(arguments);
            var context = JsonUtility.FromJson<Context>(contextJson)?.caseExecution;
            if (context == null || context.contract != "upilot.flow.case-outcome-context/1" || context.runId != runId
                || context.instanceId != instanceId || context.phase != "Finally" || string.IsNullOrWhiteSpace(context.operationId))
                throw new InvalidOperationException("FLOW_FAILURE_SNAPSHOT_COMMITTED_CASE_CONTEXT_REQUIRED");
            var receipt = new Receipt { targetPolicy = policy, originalRunId = runId, originalOperationId = context.operationId,
                originalInstanceId = instanceId, normalFailed = context.normalFailed, normalTimedOut = context.normalTimedOut,
                caseErrorCode = context.caseErrorCode,
                originalFailureInstanceIds = (context.normalFailures ?? Array.Empty<Failure>()).Select(item => item.instanceId).ToArray() };
            if (!context.normalFailed) { SkipWithReceipt(runId, instanceId, receipt, "case-not-failed"); return; }
            // Resolve the authored role once. Only this exact frozen window becomes a Snapshot target.
            var focused = EditorWindow.focusedWindow;
            if (policy == "fixture-host")
            {
                var root = FlowStepServices.Current.ResolveReadyFlowUiRoot(runId, instanceId, contextJson);
                if (focused == null || !ReferenceEquals(focused.rootVisualElement, root))
                { SkipWithReceipt(runId, instanceId, receipt, "selected-fixture-host-unfocused"); return; }
            }
            else if (focused == null) { SkipWithReceipt(runId, instanceId, receipt, "no-focused-window"); return; }
            receipt.targetInstanceId = UPilotEntityIds.ToWireId(focused).ToString(CultureInfo.InvariantCulture);
            receipt.targetFullTypeName = focused.GetType().FullName;
            SaveCheckpoint(runId, instanceId, JsonUtility.ToJson(receipt));
            _target = focused; _receipt = receipt;
            ProposePhase(runId, instanceId, "optional-screenshot", "submit-optional-screenshot");
        }
        private void SkipWithReceipt(string runId, string instanceId, Receipt receipt, string reason)
        {
            receipt.skipReason = reason; SaveCheckpoint(runId, instanceId, JsonUtility.ToJson(receipt));
            if (receipt.normalFailed) FlowStepDiagnostics.Capture().Warning("[UPilot Flow] Failure Snapshot skipped: " + reason + ". No pixels or fallback evidence were produced.");
            Skip();
        }
        public override void ExecuteCommittedPhase(FlowCommittedPhase phase)
        {
            RequirePhase(phase, "submit-optional-screenshot");
            string runId = phase.RunId, instanceId = phase.InstanceId;
            var receipt = _receipt ?? throw new InvalidOperationException("FLOW_SCREENSHOT_ORIGINAL_RECEIPT_MISSING");
            receipt.attachment = FlowOptionalScreenshot.Submit(_target, instanceId, _captureCancellation.Token);
            PublishOutput(runId, instanceId, "screenshot", JsonUtility.ToJson(receipt.attachment));
            receipt.snapshotProposed = true; Succeed();
            SaveCheckpoint(runId, instanceId, JsonUtility.ToJson(receipt));
        }
        public override void Cancel(string runId, string instanceId, string contextJson, string arguments)
        { _captureCancellation.Cancel(); }
        public override string Restore(string runId, string instanceId, string contextJson, string arguments)
        {
            string policy = Parse(arguments);
            var context = JsonUtility.FromJson<Context>(contextJson); var saved = context?.checkpoint;
            if (saved == null || saved.contract != "upilot.flow.failure-snapshot-receipt/1" || saved.targetPolicy != policy
                || saved.originalRunId != runId || saved.originalInstanceId != instanceId
                || saved.originalOperationId != context.caseExecution?.operationId)
                return RestoreResultJson("Unsupported");
            if (!string.IsNullOrEmpty(saved.skipReason)) { Skip(); return RestoreResultJson("Restored"); }
            if (!saved.snapshotProposed) return RestoreResultJson("Unsupported");
            Succeed(); // The original attachment is never resubmitted on restore.
            return RestoreResultJson("Restored");
        }
    }
}
