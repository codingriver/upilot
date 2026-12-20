using System;
using System.IO;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using UnityEngine;

namespace CodingRiver.UPilot.Tests
{
    // These probes do not acquire focus, start a second capture, or create/delete the resource they verify.
    public abstract class DailySmokeProofStep : FlowObjectStepBase, IFlowStepMetadataProvider
    {
        protected override string[] AllowedModes => new[] { "edit" };
        public new FlowStepMetadata DescribeMetadata()
        {
            var metadata = base.DescribeMetadata();
            metadata.focus = new FlowFocusMetadata { osForeground = "notRequired", unityView = "notRequired", control = "notRequired",
                inputPath = "semantic-or-observation", replayPolicy = "none" };
            return metadata;
        }
    }

    [FlowStep("test.smoke_input_receipt", Subtitle = "根据实际执行项输入生成回执")]
    public sealed class DailySmokeInputReceiptStep : DailySmokeProofStep
    {
        protected override FlowArgumentSchema Arguments => new FlowArgumentSchema().String("value", "");
        protected override FlowArgumentSchema Outputs => new FlowArgumentSchema().String("receipt", required: true);
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            context.PublishOutput("receipt", "received:" + context.Arguments.String("value"));
            Succeed();
        }
    }

    [FlowStep("test.smoke_console_marker", Subtitle = "写入本次采集的唯一标记")]
    public sealed class DailySmokeConsoleMarkerStep : DailySmokeProofStep
    {
        protected override FlowArgumentSchema Outputs => new FlowArgumentSchema().String("marker", required: true).String("sessionId", required: true).String("occurrenceId", required: true);
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            var boundary = UPilotConsoleCaptureApi.GetBoundary();
            var status = boundary.ok && !string.IsNullOrEmpty(boundary.sessionId) ? UPilotConsoleCaptureApi.Status(boundary.sessionId) : null;
            if (status?.ok != true || status.session?.ownerId != context.RunId)
                throw new InvalidOperationException("Daily smoke needs the original Case capture.");
            string marker = "UPILOT_DAILY_FLOW/" + context.RunId + "/marker";
            Debug.Log(marker);
            context.PublishOutput("occurrenceId", context.InstanceId);
            context.PublishOutput("marker", marker);
            context.PublishOutput("sessionId", boundary.sessionId);
            Succeed();
        }
    }

    [FlowStep("test.smoke_workspace_check", Subtitle = "独立核对工作区文件内容或释放结果")]
    public sealed class DailySmokeWorkspaceCheckStep : DailySmokeProofStep
    {
        private const string PathKey = "dailySmoke.workspacePath";
        private Task _read;
        protected override FlowArgumentSchema Arguments => new FlowArgumentSchema().String("workspaceId", "").Boolean("afterRelease", false);
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            if (context.Arguments.Boolean("afterRelease"))
            {
                // Verify the exact directory observed before Finally, independently of the release Step's return value.
                string path = context.Case.State.Get(PathKey)?.String() ?? throw new InvalidOperationException("No owned workspace was witnessed.");
                _read = Task.Run(() => {
                    try { File.GetAttributes(path); }
                    catch (FileNotFoundException) { return; }
                    catch (DirectoryNotFoundException) { return; }
                    throw new IOException("Daily smoke workspace still exists after release.");
                });
            }
            else
            {
                var resource = ObserveResource(context.RunId, context.InstanceId, context.Arguments.String("workspaceId"));
                var facts = FlowStepJsonCodec.ParseObject(resource.FactsJson);
                if (!resource.Terminal || !resource.Verified || FlowCapabilityJson.Boolean(facts, "released"))
                    throw new InvalidOperationException("Daily smoke needs its verified, live workspace.");
                string path = FlowCapabilityJson.String(facts, "path", required: true);
                context.Case.State.Set(PathKey, path);
                _read = Task.Run(() => {
                    if (File.ReadAllText(Path.Combine(path, "readme.txt")) != "Flow daily smoke")
                        throw new IOException("Daily smoke workspace content did not match.");
                });
            }
        }
        protected override void Observe(FlowCommittedPhase phase, FlowStepContext context)
        {
            if (!_read.IsCompleted) return;
            _read.GetAwaiter().GetResult(); // Completion established above; exceptions retain the original stack.
            Succeed();
        }
        public override string Cleanup(FlowStepContext context) => _read != null && !_read.IsCompleted
            ? ResultJson("Running") : base.Cleanup(context);
    }
}
