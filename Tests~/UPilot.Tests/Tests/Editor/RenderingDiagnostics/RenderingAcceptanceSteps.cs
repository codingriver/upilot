// SPDX-License-Identifier: MIT
using System;
using CodingRiver.UPilot.Flow;
using CodingRiver.UPilot.Rendering;
using UnityEngine.SceneManagement;

namespace CodingRiver.UPilot.Tests
{
    [FlowStep("test.rendering.fixture", Subtitle = "渲染验收临时开关", Description = "只调整当前域内插件开关并在Case中保存基线；不写用户settings。")]
    public sealed class RenderingAcceptanceFixtureStep : FlowObjectStepBase
    {
        private const string Baseline = "renderingAcceptanceEnabled";
        protected override string PhasePrefix => "test.rendering.fixture";
        protected override FlowArgumentSchema Arguments => new FlowArgumentSchema().Boolean("restore", false);
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            if (context.Arguments.Boolean("restore"))
            {
                if (context.Case.State.Contains(Baseline))
                { RenderingDiagnosticService.SetEnabled(context.Case.State.Get(Baseline).Boolean()); context.Case.State.Remove(Baseline); }
                Succeed(); return;
            }
            if (RenderingDiagnosticService.Observe().hasActiveWork) throw new InvalidOperationException("Existing rendering owner must finish before this fixture.");
            if (context.Case.State.Contains(Baseline)) throw new InvalidOperationException("Fixture baseline already captured.");
            context.Case.State.Set(Baseline, RenderingDiagnosticService.Observe().enabled); RenderingDiagnosticService.SetEnabled(true); Succeed();
        }
    }
    [FlowStep("test.rendering.sample_receipt", Subtitle = "渲染实验释放证据", Description = "验证原sample三层证据边界、capture引用、report路径及自有scene释放；不重新采样。")]
    public sealed class RenderingAcceptanceReceiptStep : FlowObjectStepBase
    {
        protected override string PhasePrefix => "test.rendering.receipt";
        protected override FlowArgumentSchema Arguments => new FlowArgumentSchema().String("requestId", required: true, minLength: 36, maxLength: 36);
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            string id = context.Arguments.String("requestId"); var status = RenderingSampleService.Status(id);
            if (!status.terminal || status.status != "completed" || status.cleanup != "verified" || status.captureIds.Count != 1 || status.captureReports.Count != 1 || string.IsNullOrEmpty(status.captureReports[0])) throw new InvalidOperationException("Original sample/capture/report/release evidence is incomplete.");
            if (status.selectedMarkers.Count == 0 || status.measurements.Count != 1 || status.measurements[0].markers == null || status.measurements[0].markers.Length == 0)
                throw new InvalidOperationException("Frame sampling alone is insufficient: original selected-marker summaries are required.");
            if (SceneManager.GetSceneByName("UPilot.RenderingSample." + id).IsValid()) throw new InvalidOperationException("Owned sample scene remains loaded.");
            if (!status.ownedObjectsReleased || status.remainingOwnedObjects != 0) throw new InvalidOperationException("Owned root/mesh/material/RT/camera/combined-mesh Unity-null release readback is incomplete.");
            if (!status.ownership.backgroundPlaybackAcquired || !status.ownership.backgroundPlaybackRestoreVerified || UnityEngine.Application.runInBackground != status.ownership.backgroundPlaybackOriginal)
                throw new InvalidOperationException("Original background playback baseline restoration/readback is incomplete.");
            if (status.observerEffect != "unverified") throw new InvalidOperationException("Sample must not claim verified profiler observer overhead.");
            Succeed();
        }
    }
}
