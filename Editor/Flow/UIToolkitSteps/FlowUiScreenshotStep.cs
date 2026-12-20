using System;
using System.Threading;
using System.Globalization;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Optional screenshot attachment: publish reserved paths and observe completion without blocking the Step.</summary>
    [FlowStep("upilot.flow.ui.screenshot", Subtitle = "采集界面截图", TimeoutSeconds = 20, Description = "提交可选界面截图附件并记录预留路径；不等待保存，不影响业务结果。")]
    public sealed class FlowUiScreenshotStep : FlowPhasedStepBase, IFlowStepMetadataProvider
    {
        private Receipt _receipt;
        private EditorWindow _target;
        private readonly CancellationTokenSource _captureCancellation = new CancellationTokenSource();
        [Serializable] private sealed class Context { public Receipt checkpoint; public CaseExecution caseExecution; public Fixture fixture; }
        [Serializable] private sealed class Fixture { public string groupId; }
        [Serializable] private sealed class CaseExecution { public string contract, runId, operationId, instanceId; }
        [Serializable] private sealed class Receipt
        {
            public string contract = "upilot.flow.ui-screenshot-receipt/1";
            public string originalRunId, originalOperationId, originalInstanceId, targetPolicy, targetInstanceId, targetFullTypeName;
            public string authoredDisplayName, authoredName, authoredFileName, authoredTag;
            public bool snapshotProposed;
            public FlowOptionalScreenshot.Receipt attachment;
        }
        public FlowStepMetadata DescribeMetadata() => new FlowStepMetadata {
            argumentEncoding = "json", recoverySupport = "supported",
            outputSchema = "{\"type\":\"object\",\"properties\":{\"screenshot\":{\"type\":\"object\"}},\"additionalProperties\":false}",
            argumentSchema = "{\"type\":\"object\",\"properties\":{\"contract\":{\"type\":\"string\"},\"actionKey\":{\"type\":\"string\"},\"displayName\":{\"type\":\"string\"},\"parameters\":{\"type\":\"object\"}},\"required\":[\"contract\",\"actionKey\",\"displayName\",\"parameters\"],\"additionalProperties\":false}"
        };
        private static Receipt Parse(string arguments)
        {
            var value = FlowCapabilityJson.Object(arguments, "contract", "actionKey", "displayName", "parameters");
            if (FlowCapabilityJson.String(value, "contract", required: true) != "upilot.flow.ui-action/1"
                || FlowCapabilityJson.String(value, "actionKey", required: true) != "flow.ui.action/screenshot")
                throw new FormatException("FLOW_SCREENSHOT_CONTRACT_INVALID");
            var parameters = value.Element("parameters"); FlowCapabilityJson.Fields(parameters, "tag", "name", "filename", "timeout");
            foreach (var field in parameters.Elements()) FlowStepJsonCodec.RequireType(field, "string");
            string tag = FlowCapabilityJson.String(parameters, "tag");
            if (tag != null && tag.Length > 64) throw new FormatException("FLOW_SCREENSHOT_TAG_TOO_LONG");
            return new Receipt { authoredDisplayName = FlowStepJsonCodec.RequiredString(value, "displayName", false), authoredTag = tag,
                authoredName = FlowCapabilityJson.String(parameters, "name"), authoredFileName = FlowCapabilityJson.String(parameters, "filename") };
        }
        public override string Validate(string runId, string instanceId, string contextJson, string arguments)
        {
            try { Parse(arguments); return ValidationOk(); }
            catch (Exception error)
            {
                return ValidationError("FLOW_SCREENSHOT_ARGUMENT_INVALID", "The authored screenshot contract or display metadata is invalid.", error);
            }
        }
        public override void Execute(string runId, string instanceId, string contextJson, string arguments)
        {
            if (!AcceptedExecution) throw new InvalidOperationException("FLOW_SCREENSHOT_ORIGINAL_CALLBACK_REQUIRED");
            var context = JsonUtility.FromJson<Context>(contextJson); var execution = context?.caseExecution;
            if (execution == null || execution.contract != "upilot.flow.case-outcome-context/1" || execution.runId != runId
                || execution.instanceId != instanceId || string.IsNullOrWhiteSpace(execution.operationId))
                throw new InvalidOperationException("FLOW_SCREENSHOT_COMMITTED_CONTEXT_REQUIRED");
            var receipt = Parse(arguments); receipt.originalRunId = runId; receipt.originalOperationId = execution.operationId; receipt.originalInstanceId = instanceId;
            bool hasFixture = !string.IsNullOrWhiteSpace(context.fixture?.groupId);
            receipt.targetPolicy = hasFixture ? "fixture-host" : "focused-window";
            var target = hasFixture ? FlowWindowSnapshotArguments.ExactFixtureHost(runId, instanceId, contextJson) : EditorWindow.focusedWindow;
            if (target == null) { SaveCheckpoint(runId, instanceId, JsonUtility.ToJson(receipt)); Skip(); return; }
            receipt.targetInstanceId = UPilotEntityIds.ToWireId(target).ToString(CultureInfo.InvariantCulture); receipt.targetFullTypeName = target.GetType().FullName;
            SaveCheckpoint(runId, instanceId, JsonUtility.ToJson(receipt));
            _target = target; _receipt = receipt;
            ProposePhase(runId, instanceId, "optional-screenshot", "submit-optional-screenshot");
        }
        public override void ExecuteCommittedPhase(FlowCommittedPhase phase)
        {
            RequirePhase(phase, "submit-optional-screenshot");
            string runId = phase.RunId, instanceId = phase.InstanceId;
            var receipt = _receipt ?? throw new InvalidOperationException("FLOW_SCREENSHOT_ORIGINAL_RECEIPT_MISSING");
            receipt.attachment = FlowOptionalScreenshot.Submit(_target, instanceId, _captureCancellation.Token);
            PublishOutput(runId, instanceId, "screenshot", JsonUtility.ToJson(receipt.attachment));
            receipt.snapshotProposed = true; SaveCheckpoint(runId, instanceId, JsonUtility.ToJson(receipt)); Succeed();
        }
        public override void Cancel(string runId, string instanceId, string contextJson, string arguments)
        { _captureCancellation.Cancel(); }
        public override string Restore(string runId, string instanceId, string contextJson, string arguments)
        {
            var original = Parse(arguments); var context = JsonUtility.FromJson<Context>(contextJson); var saved = context?.checkpoint;
            if (saved == null || saved.contract != "upilot.flow.ui-screenshot-receipt/1" || !saved.snapshotProposed
                || saved.originalRunId != runId || saved.originalInstanceId != instanceId || saved.originalOperationId != context.caseExecution?.operationId
                || saved.authoredDisplayName != original.authoredDisplayName || saved.authoredTag != original.authoredTag
                || saved.authoredName != original.authoredName || saved.authoredFileName != original.authoredFileName)
                return RestoreResultJson("Unsupported");
            Succeed();
            return RestoreResultJson("Restored");
        }
    }
}
