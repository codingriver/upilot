using System;

namespace CodingRiver.UPilot.Flow
{
    public abstract class WorkspaceStep : FlowPhasedStepBase, IFlowStepMetadataProvider, IFlowPhaseContinuationStep
    {
        protected abstract bool Release { get; }
        private string _resourceId;
        public FlowStepMetadata DescribeMetadata() => new() {
            allowedModes = new[] { "edit" }, requirements = new[] { "authoritativeEditor", "writeAccess" }, resourceClaims = new[] { "workspace" },
            supportsBoundInputs = Release,
            argumentSchema = Release ? "{\"type\":\"object\",\"additionalProperties\":false}" : "{\"type\":\"object\",\"properties\":{\"importAssets\":{\"type\":\"boolean\"},\"files\":{\"type\":\"array\",\"items\":{\"type\":\"object\",\"required\":[\"path\",\"content\"],\"properties\":{\"path\":{\"type\":\"string\"},\"content\":{\"type\":\"string\"}},\"additionalProperties\":false}},\"ownedPaths\":{\"type\":\"array\",\"items\":{\"type\":\"string\"}}},\"additionalProperties\":false}",
            inputSchema = Release ? "{\"type\":\"object\",\"properties\":{\"workspaceId\":{\"type\":\"string\"}},\"additionalProperties\":false}" : "{\"type\":\"object\",\"additionalProperties\":false}",
            outputSchema = "{\"type\":\"object\",\"properties\":{\"workspaceId\":{\"type\":\"string\"},\"path\":{\"type\":\"string\"},\"released\":{\"type\":\"boolean\"}},\"additionalProperties\":false}",
        };
        public override void Execute(string runId, string instanceId, string contextJson, string arguments)
        {
            if (!AcceptedExecution) throw new InvalidOperationException("FLOW_WORKSPACE_ACCEPTED_EXECUTOR_REQUIRED");
            if (Release)
            {
                _resourceId = FlowCapabilityJson.String(FlowStepJsonCodec.ParseObject(ReadInputsJson(contextJson)), "workspaceId", runId + "/resource/Workspace/case");
                var receipt = ProposeResourceOperation(runId, instanceId, _resourceId, FlowNativeResourceOperation.Release);
                if (!receipt.PendingCommit) { PublishOutput(runId, instanceId, "released", "true"); Succeed(); return; }
            }
            else _resourceId = ProposeResource(runId, instanceId, FlowNativeResourceKind.Workspace, "case", arguments).ResourceId;
            ProposePhase(runId, instanceId, "await", "workspace.await");
        }
        private bool _resultRequested;
        public void PlanNextPhase(FlowPhaseContinuation continuation)
        {
            if (_resultRequested || !IsRunning) return;
            var previous = continuation.PreviousPhase;
            RequirePhase(previous, "workspace.await");
            var observed = ObserveResource(previous.RunId, previous.InstanceId, _resourceId);
            if (!string.IsNullOrEmpty(observed.ErrorCode)) throw new FlowStepException(observed.ErrorCode, "Workspace operation is unverified.");
            if (!observed.Terminal || !observed.Verified) return;
            _resultRequested = true;
            ProposePhase(previous.RunId, previous.InstanceId, "result", "workspace.result", observed.FactsJson, predecessorTicketId: previous.TicketId);
        }
        public override void ExecuteCommittedPhase(FlowCommittedPhase phase)
        {
            if (phase.Operation == "workspace.await") { RequirePhase(phase, "workspace.await"); return; }
            RequirePhase(phase, "workspace.result");
            var observed = ObserveResource(phase.RunId, phase.InstanceId, _resourceId);
            if (!observed.Terminal || !observed.Verified || !string.IsNullOrEmpty(observed.ErrorCode) || observed.FactsJson != phase.PayloadJson)
                throw new InvalidOperationException("FLOW_WORKSPACE_RESULT_CHANGED");
            var facts = FlowStepJsonCodec.ParseObject(observed.FactsJson);
            bool released = FlowCapabilityJson.Boolean(facts, "released");
            if (released != Release) throw new InvalidOperationException("FLOW_WORKSPACE_OPERATION_RESULT_MISMATCH");
            PublishOutput(phase.RunId, phase.InstanceId, "workspaceId", FlowValue.String(_resourceId).valueJson);
            PublishOutput(phase.RunId, phase.InstanceId, "path", FlowValue.String(FlowCapabilityJson.String(facts, "path")).valueJson);
            PublishOutput(phase.RunId, phase.InstanceId, "released", released ? "true" : "false"); Succeed();
        }
    }
    [FlowStep("upilot.workspace_create", Subtitle = "创建临时验收工作区", Description = "创建归属当前 Case 的隔离文件工作区或已导入资源工作区，并在 Finally 中显式释放。")]
    public sealed class WorkspaceCreateStep : WorkspaceStep { protected override bool Release => false; }
    [FlowStep("upilot.workspace_release", Subtitle = "释放临时验收工作区", Description = "完成清单与归属验证后，释放精确的当前 Case 工作区。")]
    public sealed class WorkspaceReleaseStep : WorkspaceStep { protected override bool Release => true; }
}
