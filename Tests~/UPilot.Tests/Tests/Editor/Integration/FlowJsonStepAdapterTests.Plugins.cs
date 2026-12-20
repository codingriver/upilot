using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using CodingRiver.UPilot.Flow;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests
{
    public sealed partial class FlowJsonStepAdapterTests
    {
        [Test]
        public void UguiCaptureStepReportsOriginalIoFaultOnceAndVerifiesBothReleases()
        {
            var stepType = Type.GetType("CodingRiver.UPilot.UGUILayout.UGUILayoutCaptureStep, UPilot.UGUILayout.Flow.Editor");
            if (stepType == null) Assert.Ignore("Optional UGUI Layout Flow integration is disabled.");
            var runtime = Type.GetType("CodingRiver.UPilot.UGUILayout.UGUILayoutRuntime, UPilot.UGUILayout.Editor", true);
            var identity = runtime.Assembly.GetType("CodingRiver.UPilot.UGUILayout.UGUILayoutIdentity", true);
            var owner = runtime.GetField("FlowOwnerGuard");
            var release = runtime.GetField("FlowResourceReleaseGuard");
            var local = runtime.GetField("CaptureOwnerGuard");
            var oldOwner = owner.GetValue(null); var oldRelease = release.GetValue(null); var oldLocal = local.GetValue(null);
            var enabled = (bool)runtime.GetProperty("Enabled").GetValue(null);
            Assert.That((bool)runtime.GetProperty("Busy").GetValue(null) || FastCapture.IsBusy, Is.False);
            var source = new GameObject("Flow capture failure fixture", typeof(RectTransform));
            string marker = "ugui-capture-file-" + Guid.NewGuid().ToString("N");
            string blocker = Path.Combine(Path.GetTempPath(), marker);
            var messages = new List<string>();
            void Listen(string message, string stack, LogType severity) { if (message.Contains(marker)) messages.Add(message); }
            try
            {
                File.WriteAllText(blocker, "capture path reservation fixture");
                runtime.GetMethod("SetEnabled").Invoke(null, new object[] { true });
                Func<string, string, Action> guard = (run, occurrence) => () => { };
                owner.SetValue(null, guard); release.SetValue(null, guard); local.SetValue(null, null);
                Application.logMessageReceived += Listen;
                LogAssert.Expect(LogType.Exception, new Regex(marker));
                string rootId = (string)identity.GetMethod("Id").Invoke(null, new object[] { source.transform });
                var args = FlowJsonValue.EmptyObject.With("rootId", FlowJsonValue.From(rootId))
                    .With("outputPath", FlowJsonValue.From(Path.Combine(blocker, "capture.png")))
                    .With("pixelWidth", FlowJsonValue.From(32L)).With("pixelHeight", FlowJsonValue.From(32L));
                var step = (FlowObjectStepBase)Activator.CreateInstance(stepType);
                var outputs = new Dictionary<string, FlowJsonValue>();
                var context = new FlowStepContext(new FlowCaseContext("r", "row", "activation", null, FlowJsonValue.EmptyObject, null),
                    "i", "node", args, null, null, value => { }, (key, value) => outputs[key] = value);
                var port = new Port { AcceptCheckpoints = true };
                long deadline = DateTimeOffset.UtcNow.AddSeconds(10).ToUnixTimeMilliseconds();
                FlowCommittedPhase Commit(FlowPhaseRequest proposal) => new FlowCommittedPhase("r", "op", "i", "occ", "ticket",
                    proposal.PhaseKey, proposal.Purpose, proposal.Operation, proposal.PayloadJson, "{}", "{}", deadline) { StepContext = context };
                using (FlowExecutionService.EnterCoreCallback(port, true))
                {
                    Assert.That(step.Validate(context), Does.Contain("true"));
                    step.Execute(context);
                    var begin = Commit(port.Requests.Single());
                    step.ExecuteCommittedPhase(begin);
                    Assert.That(messages.Count, Is.EqualTo(1), "A frozen or cancelled Step may receive no subsequent Observe.");
                    step.PlanNextPhase(new FlowPhaseContinuation(begin, "{}", "{}", 1));
                    step.ExecuteCommittedPhase(Commit(port.Requests.Last()));
                    const string code = "UGUI_CAPTURE_INCOMPLETE";
                    var details = (IFlowStepFailureDetails)step;
                    Assert.That(step.Poll(context), Does.Contain(code));
                    Assert.That(details.OriginalException(code), Is.InstanceOf<IOException>());
                    Assert.That(details.OriginalException(code).StackTrace, Does.Contain("CaptureAndSaveAsync"));
                    Assert.That(details.WasFailureReported(code), Is.True);
                    Assert.That(outputs["resourcesReleased"].ToJson(), Is.EqualTo("true"));
                    Assert.That(details.ReadFailure(code).diagnostic, Does.Contain("nativeCleanup").And.Contain("sceneCleanup"));
                    step.Cleanup(context);
                    step.ExecuteCommittedPhase(Commit(port.Requests.Last()));
                    Assert.That(step.Cleanup(context), Does.Contain("Succeeded"));
                    Assert.That(messages.Single(), Does.Contain("[op/i]"));
                    Assert.That((bool)runtime.GetProperty("Busy").GetValue(null) || FastCapture.IsBusy, Is.False);
                }
            }
            finally
            {
                Application.logMessageReceived -= Listen;
                owner.SetValue(null, oldOwner); release.SetValue(null, oldRelease); local.SetValue(null, oldLocal);
                runtime.GetMethod("SetEnabled").Invoke(null, new object[] { enabled });
                UnityEngine.Object.DestroyImmediate(source);
                File.Delete(blocker);
            }
        }
    }
}
