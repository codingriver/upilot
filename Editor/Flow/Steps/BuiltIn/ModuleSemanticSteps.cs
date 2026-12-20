using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    public abstract class PrefabPatchFlowStep : FlowPhasedStepBase, IFlowStepMetadataProvider
    {
        protected abstract bool Apply { get; }
        private PrefabPatchPayload _request;
        private string _workspaceId;
        public FlowStepMetadata DescribeMetadata() => new() {
            allowedModes = new[] { "edit" }, requirements = new[] { "authoritativeEditor", "writeAccess" }, resourceClaims = new[] { "prefab" }, supportsBoundInputs = true,
            argumentSchema = "{\"type\":\"object\",\"required\":[\"relativePath\",\"componentType\",\"properties\"],\"properties\":{\"relativePath\":{\"type\":\"string\"},\"hierarchyPath\":{\"type\":\"string\"},\"componentType\":{\"type\":\"string\"},\"properties\":{\"type\":\"array\",\"items\":{\"type\":\"object\"}}},\"additionalProperties\":false}",
            inputSchema = "{\"type\":\"object\",\"required\":[\"workspaceId\"" + (Apply ? ",\"confirmToken\"" : "") + "],\"properties\":{\"workspaceId\":{\"type\":\"string\"},\"confirmToken\":{\"type\":\"string\"}},\"additionalProperties\":false}",
            outputSchema = "{\"type\":\"object\",\"properties\":{\"confirmToken\":{\"type\":\"string\"},\"applied\":{\"type\":\"boolean\"},\"persistenceVerified\":{\"type\":\"boolean\"},\"modifiedCount\":{\"type\":\"integer\"}},\"additionalProperties\":false}",
        };
        private string WorkspacePath(string run, string instance)
        {
            var resource = ObserveResource(run, instance, _workspaceId);
            var facts = FlowStepJsonCodec.ParseObject(resource.FactsJson);
            if (!resource.Terminal || !resource.Verified || !string.IsNullOrEmpty(resource.ErrorCode)
                || FlowCapabilityJson.Boolean(facts, "released")) throw new InvalidOperationException("FLOW_PREFAB_WORKSPACE_REQUIRED");
            string path = FlowCapabilityJson.String(facts, "path", required: true).Replace('\\', '/');
            string assets = Path.GetFullPath(Application.dataPath).Replace('\\', '/') + "/__UPilotFlowWorkspaces/";
            if (!path.StartsWith(assets, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("FLOW_PREFAB_ASSET_WORKSPACE_REQUIRED");
            return "Assets/__UPilotFlowWorkspaces/" + path.Substring(assets.Length);
        }
        public override void Execute(string runId, string instanceId, string contextJson, string arguments)
        {
            if (!AcceptedExecution) throw new InvalidOperationException("FLOW_PREFAB_ACCEPTED_EXECUTOR_REQUIRED");
            var root = FlowCapabilityJson.Object(arguments, "relativePath", "hierarchyPath", "componentType", "properties");
            string relative = FlowCapabilityJson.String(root, "relativePath", required: true);
            if (!relative.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase) || relative.Contains("\\") || relative.Contains(":")
                || relative.Split('/').Any(s => s == ".." || s == "." || s == "")) throw new FormatException("FLOW_PREFAB_RELATIVE_PATH_INVALID");
            var inputs = FlowStepJsonCodec.ParseObject(ReadInputsJson(contextJson));
            _workspaceId = FlowCapabilityJson.String(inputs, "workspaceId", required: true);
            _request = JsonUtility.FromJson<PrefabPatchPayload>(arguments);
            _request.assetPath = WorkspacePath(runId, instanceId) + "/" + relative; _request.dryRun = !Apply;
            _request.confirmToken = Apply ? FlowCapabilityJson.String(inputs, "confirmToken", required: true) : "";
            SaveCheckpoint(runId, instanceId, "{\"intent\":true}");
            ProposePhase(runId, instanceId, "patch", Apply ? "prefab.apply" : "prefab.preview", JsonUtility.ToJson(_request));
        }
        public override void ExecuteCommittedPhase(FlowCommittedPhase phase)
        {
            RequirePhase(phase, Apply ? "prefab.apply" : "prefab.preview");
            WorkspacePath(phase.RunId, phase.InstanceId);
            if (_request == null || JsonUtility.ToJson(_request) != phase.PayloadJson) throw new InvalidOperationException("FLOW_PREFAB_ORIGINAL_REQUEST_REQUIRED");
            // The existing service owns confirm-token validation and its one commit/readback transaction.
            var result = UPilotPrefabPatchService.Patch(_request);
            PublishOutput(phase.RunId, phase.InstanceId, "confirmToken", FlowValue.String(result.confirmToken ?? "").valueJson);
            PublishOutput(phase.RunId, phase.InstanceId, "applied", result.applied ? "true" : "false");
            PublishOutput(phase.RunId, phase.InstanceId, "persistenceVerified", result.persistenceVerified ? "true" : "false");
            PublishOutput(phase.RunId, phase.InstanceId, "modifiedCount", result.modifiedCount.ToString(CultureInfo.InvariantCulture));
            if (!string.IsNullOrEmpty(result.error) || Apply && (!result.applied || !result.persistenceVerified))
                Fail("FLOW_PREFAB_PATCH_UNVERIFIED", "Prefab patch did not produce verified persistence.");
            else Succeed();
        }
    }
    [FlowStep("upilot.prefab_patch_preview", Subtitle = "预览预制体修改", Description = "在精确且归属当前 Case 的已导入工作区中预览补丁，并返回确认令牌。")]
    public sealed class PrefabPatchPreviewStep : PrefabPatchFlowStep { protected override bool Apply => false; }
    [FlowStep("upilot.prefab_patch_apply", Subtitle = "应用预制体修改", Description = "在当前 Case 工作区应用一次精确且已预览的预制体补丁，并验证持久化结果。")]
    public sealed class PrefabPatchApplyStep : PrefabPatchFlowStep { protected override bool Apply => true; }

    [FlowStep("upilot.console_query", Subtitle = "查询本次控制台日志", Description = "读取当前 Case 控制台日志采集中的固定范围，不清空或消费日志。")]
    public sealed class ConsoleQueryFlowStep : FlowReadOnlyStepBase, IFlowReadOnlyStep, IFlowStepMetadataProvider
    {
        private Task<ConsoleCaptureReadResult> _read;
        private CancellationTokenSource _cancellation;
        private string _session;
        private long _to;
        public FlowStepMetadata DescribeMetadata() => new() {
            allowedModes = new[] { "edit", "play", "pause" }, requirements = new[] { "authoritativeEditor" }, readOnly = true, supportsBoundInputs = true,
            inputSchema = "{\"type\":\"object\",\"properties\":{\"contains\":{\"type\":\"string\"},\"rangeOccurrenceId\":{\"type\":\"string\"}},\"additionalProperties\":false}",
            argumentSchema = "{\"type\":\"object\",\"properties\":{\"fromSequence\":{\"type\":\"integer\"},\"toSequenceExclusive\":{\"type\":\"integer\"},\"rangeOccurrenceId\":{\"type\":\"string\"},\"contains\":{\"type\":\"string\"},\"logType\":{\"type\":\"string\"}},\"additionalProperties\":false}",
            outputSchema = "{\"type\":\"object\",\"properties\":{\"count\":{\"type\":\"integer\"},\"complete\":{\"type\":\"boolean\"},\"nextSequence\":{\"type\":\"integer\"},\"sessionId\":{\"type\":\"string\"}},\"additionalProperties\":false}",
        };
        public override void Execute(string runId, string instanceId, string contextJson, string arguments)
        {
            FlowStepServices.Current.ObserveRunCapture(runId, instanceId);
            var boundary = UPilotConsoleCaptureApi.GetBoundary();
            if (!boundary.ok) throw new InvalidOperationException("FLOW_CONSOLE_BOUNDARY_UNAVAILABLE");
            _session = boundary.sessionId; _to = boundary.nextSequence;
            var status = UPilotConsoleCaptureApi.Status(_session);
            if (!status.ok || status.session?.ownerId != runId) throw new InvalidOperationException("FLOW_CONSOLE_CASE_OWNER_REQUIRED");
            var args = FlowCapabilityJson.Object(arguments, "fromSequence", "toSequenceExclusive", "rangeOccurrenceId", "contains", "logType");
            var inputs = FlowStepJsonCodec.ParseObject(ReadInputsJson(contextJson));
            var from = FlowSchemaApi.Property(args, "fromSequence"); var to = FlowSchemaApi.Property(args, "toSequenceExclusive");
            long latest = _to; // Freeze exactly once; never follow a growing file in Poll or Cleanup.
            string occurrence = FlowCapabilityJson.String(inputs,"rangeOccurrenceId", FlowCapabilityJson.String(args,"rangeOccurrenceId"));
            long start;
            if (!string.IsNullOrEmpty(occurrence))
            {
                if (from != null || to != null) throw new FormatException("FLOW_CONSOLE_RANGE_AMBIGUOUS");
                start = UPilotConsoleCaptureApi.GetFlowMark(_session, occurrence, false);
                _to = UPilotConsoleCaptureApi.GetFlowMark(_session, occurrence, true);
                if (start < 0 || _to < 0) throw new FormatException("FLOW_CONSOLE_OCCURRENCE_RANGE_UNAVAILABLE");
            }
            else
            {
                start = from == null ? UPilotConsoleCaptureApi.GetFlowMark(_session, instanceId, false) : long.Parse(from.Value, CultureInfo.InvariantCulture);
                if (start < 0 && from == null) throw new FormatException("FLOW_CONSOLE_OCCURRENCE_RANGE_UNAVAILABLE");
                long requested = to == null ? -1 : long.Parse(to.Value, CultureInfo.InvariantCulture);
                _to = requested == -1 ? latest : requested; // 0 is a real (possibly empty) exclusive upper bound.
            }
            if (start < 0 || _to < start || _to > latest) throw new FormatException("FLOW_CONSOLE_RANGE_INVALID");
            _cancellation = new CancellationTokenSource();
            string text = FlowCapabilityJson.String(inputs, "contains", FlowCapabilityJson.String(args, "contains"));
            _read = UPilotConsoleCaptureApi.ReadThroughAsync(new ConsoleCaptureReadPayload { sessionId = _session, fromSequence = start,
                toSequence = _to, count = 1, contains = text.Length == 0 ? Array.Empty<string>() : new[] { text },
                logType = FlowCapabilityJson.String(args, "logType"), includeStackTrace = false }, _to, _cancellation.Token);
        }
        public override string Poll(string runId, string instanceId, string contextJson, string arguments)
        {
            if (IsRunning && _read?.IsCompleted == true)
            {
                // Proven completed gate: no synchronous waiting on the Unity main thread.
                var result = _read.GetAwaiter().GetResult();
                if (!result.ok || !result.scanComplete || result.diskSnapshotNextSequence < _to || result.sessionId != _session) Fail("FLOW_CONSOLE_QUERY_FAILED", result.error ?? "Console query failed.");
                else Succeed();
            }
            return base.Poll(runId, instanceId, contextJson, arguments);
        }
        public override string Cleanup(string runId, string instanceId, string contextJson, string arguments)
        {
            if (_read == null) return ResultJson("Succeeded");
            if (!_read.IsCompleted) { _cancellation.Cancel(); return ResultJson("Running"); }
            if (_read.Status == TaskStatus.RanToCompletion)
            {
                var result = _read.Result;
                if (result.ok && result.sessionId == _session)
                {
                    PublishOutput(runId, instanceId, "count", result.totalMatchCount.ToString(CultureInfo.InvariantCulture));
                    PublishOutput(runId, instanceId, "complete", result.scanComplete && result.diskSnapshotNextSequence >= _to ? "true" : "false");
                    PublishOutput(runId, instanceId, "nextSequence", _to.ToString(CultureInfo.InvariantCulture));
                    PublishOutput(runId, instanceId, "sessionId", FlowValue.String(_session).valueJson);
                }
            }
            _cancellation.Dispose(); return ResultJson("Succeeded");
        }
        public override void Cancel(string runId, string instanceId, string contextJson, string arguments) => _cancellation?.Cancel();
    }
}
