using System;
using System.IO;
using CodingRiver.UPilot.Flow;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Tests
{
    [FlowStep("test.regression_prefab_read", Subtitle = "独立重载当前测试项的 Camera 预制体")]
    public sealed class RegressionPrefabReadStep : FlowObjectStepBase
    {
        private const string OwnerKey = "regression.prefabWorkspace";
        protected override string[] AllowedModes => new[] { "edit" };
        protected override FlowArgumentSchema Arguments => new FlowArgumentSchema().String("workspaceId", "")
            .Boolean("enabled", true);
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            string id = context.Arguments.String("workspaceId");
            if (id.Length == 0) id = context.Case.State.Get(OwnerKey)?.String();
            // A missing witness cannot turn a failed setup into a passing stale-token test.
            if (string.IsNullOrEmpty(id)) throw new InvalidOperationException("No witnessed prefab workspace in this Case.");
            var r = ObserveResource(context.RunId, context.InstanceId, id);
            var facts = FlowStepJsonCodec.ParseObject(r.FactsJson);
            if (!r.Terminal || !r.Verified || FlowCapabilityJson.Boolean(facts, "released"))
                throw new InvalidOperationException("The prefab's original workspace is not live.");
            string directory = Path.GetFullPath(FlowCapabilityJson.String(facts, "path", required: true)).Replace('\\', '/');
            string assets = Path.GetFullPath(Application.dataPath).Replace('\\', '/');
            if (!directory.StartsWith(assets + "/__UPilotFlowWorkspaces/", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Not a Case-owned imported workspace.");
            string path = "Assets" + directory.Substring(assets.Length) + "/fixture.prefab";
            var prefab = PrefabUtility.LoadPrefabContents(path);
            try
            {
                var camera = prefab.GetComponent<Camera>();
                if (camera == null || camera.enabled != context.Arguments.Boolean("enabled"))
                    throw new InvalidOperationException("Persisted Camera properties differ from the independent expectation: " + path);
                context.Case.State.Set(OwnerKey, id);
            }
            finally { PrefabUtility.UnloadPrefabContents(prefab); }
            Succeed();
        }
    }

    [FlowStep("test.regression_utf_receipt", Subtitle = "核对本次原生测试的官方终态与释放回执")]
    public sealed class RegressionUtfReceiptStep : FlowPhasedStepBase, IFlowStepMetadataProvider
    {
        [Serializable] private sealed class Inputs { public TestRunResultPayload result; }
        public FlowStepMetadata DescribeMetadata() => new() { allowedModes = new[] { "edit" }, supportsBoundInputs = true,
            argumentSchema = "{\"type\":\"object\",\"additionalProperties\":false}",
            inputSchema = "{\"type\":\"object\",\"properties\":{\"result\":{\"type\":\"object\"}},\"required\":[\"result\"]}" };
        public override void Execute(string runId, string instanceId, string contextJson, string arguments)
            => ProposePhase(runId, instanceId, "verify", "test.utf.verify");
        public override void ExecuteCommittedPhase(FlowCommittedPhase phase)
        {
            RequirePhase(phase, "test.utf.verify");
            var r = JsonUtility.FromJson<Inputs>(ReadInputsJson(phase.ContextJson))?.result;
            if (r == null || !r.resultAuthoritative || !r.terminal || !r.cleanupResourcesReleased || r.noTests ||
                r.total != 1 || r.passed != 1 || r.failed != 0 || r.skipped != 0 || r.outcomeStatus != "completed" ||
                string.IsNullOrEmpty(r.runGuid) || string.IsNullOrEmpty(r.flowOwner?.resourceId) ||
                r.flowOwner.runId != phase.RunId || r.flowOwner.operationId != phase.OperationId)
                throw new InvalidOperationException("Expected one passed native test with an authoritative run and released Flow resource.");
            Succeed();
        }
    }
}
