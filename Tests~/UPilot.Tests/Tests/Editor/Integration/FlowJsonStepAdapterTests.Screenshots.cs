using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests
{
    public sealed partial class FlowJsonStepAdapterTests
    {
        [TestCase(false)]
        [TestCase(true)]
        public void NativeScreenshotKeepsIndependentFaultWhenOwnerExpires(bool firstFaultFromOwner)
        {
            // EditMode (or the unsupported display) rejects GameView before dispatching any pixels.
            var target = new NativeTargetRequest { kind = "gameview", targetId = "game", targetDisplay = 1 };
            var resolved = new FastCaptureNative.ResolvedTargets();
            resolved.targets.Add(new FastCaptureNative.NativeTarget { request = target, kind = target.kind });
            var faults = new List<Exception>();
            var ownership = new FastCaptureNative.NativeOwnership(null) { reportFailure = faults.Add };
            int checks = 0;
            var terminal = new TimeoutException("original capture deadline expired");
            void Guard()
            {
                checks++;
                if (firstFaultFromOwner && checks == 2) throw new TimeoutException("deadline during acquisition");
                if (checks >= 3) throw terminal;
            }
            var task = FastCaptureNative.CaptureAsync(new NativeRequest { targets = new[] { target } }, resolved, Guard, ownership);
            Assert.That(task.IsCompleted, Is.True);
            Assert.That(Assert.Throws<TimeoutException>(() => task.GetAwaiter().GetResult()), Is.SameAs(terminal));
            Assert.That(checks, Is.EqualTo(3));
            if (firstFaultFromOwner) Assert.That(faults, Is.Empty);
            else
            {
                Assert.That(faults.Single(), Is.InstanceOf<FastCaptureNative.NativeCaptureException>());
                Assert.That(faults[0].StackTrace, Does.Contain("CaptureGameView"));
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task OptionalScreenshotProductionFailureEmitsOneWarning(bool useExecutorHost)
        {
            Assert.That(FastCapture.IsBusy, Is.False);
            Assert.That(FastCapture.BeforeCaptureForTests, Is.Null);
            string marker = "optional-capture-" + Guid.NewGuid().ToString("N");
            var observed = new List<(LogType Type, string Message)>();
            var signal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Capture(string text, string stack, LogType type)
            {
                if (!text.Contains(marker)) return;
                observed.Add((type, text));
                signal.TrySetResult(true);
            }
            var window = ScriptableObject.CreateInstance<UPilotWindowPlacementProbe>();
            Application.logMessageReceived += Capture;
            try
            {
                FastCapture.BeforeCaptureForTests = () => throw new IOException(marker);
                using (FlowExecutionService.EnterCoreCallback(new Port(), true))
                {
                    if (useExecutorHost)
                    {
                        var host = new FlowUnityExecutorHost(new FlowStepDiscovery(), null);
                        var receipt = host.SubmitOptionalScreenshot("gameView", null, "r", "i", "{}", long.MaxValue, () => { });
                        StringAssert.Contains("pending", receipt);
                    }
                    else
                    {
                        var screenshot = typeof(FlowUiStepBase).Assembly.GetType("CodingRiver.UPilot.Flow.FlowOptionalScreenshot", true);
                        var receipt = screenshot.GetMethod("Submit", BindingFlags.Static | BindingFlags.NonPublic)
                            .Invoke(null, new object[] { window, "i", CancellationToken.None });
                        Assert.That(receipt.GetType().GetField("status").GetValue(receipt), Is.EqualTo("pending"));
                    }
                }
                await Task.WhenAny(signal.Task, Task.Delay(TimeSpan.FromSeconds(8)));
                Assert.That(signal.Task.IsCompleted, Is.True, "The original failed capture was not observed.");
                await Task.Yield();
                Assert.That(FastCapture.IsBusy, Is.False);
                Assert.That(observed.Count, Is.EqualTo(1));
                Assert.That(observed[0].Type, Is.EqualTo(LogType.Warning));
                Assert.That(observed[0].Message, Does.Contain("[op/i]").And.Contain("IOException").And.Contain("CaptureAsync"));
            }
            finally
            {
                FastCapture.BeforeCaptureForTests = null;
                Application.logMessageReceived -= Capture;
                UnityEngine.Object.DestroyImmediate(window);
            }
        }

        [Test]
        public void ExplicitScreenshotReportsTheOriginalIoFailureOnceAndTransfersItsReceipt()
        {
            Assert.That(FastCapture.IsBusy, Is.False);
            string blocker = Path.Combine(Path.GetTempPath(), "capture-file-" + Guid.NewGuid().ToString("N"));
            string code = "FLOW_FASTCAPTURE_FAILED";
            var port = new Port { AcceptCheckpoints = true };
            var step = new FastCaptureStep();
            var context = ScreenshotContext(Path.Combine(blocker, "capture.png"));
            var messages = new List<string>();
            void Capture(string text, string stack, LogType type) { if (text.Contains(blocker)) messages.Add(text); }
            File.WriteAllText(blocker, "owned reservation test");
            Application.logMessageReceived += Capture;
            try
            {
                using (FlowExecutionService.EnterCoreCallback(port, true))
                {
                    Assert.That(step.Validate(context), Does.Contain("true"));
                    step.Execute(context);
                    var begin = Phase(port.Requests.Single());
                    begin.StepContext = context;
                    LogAssert.Expect(LogType.Exception, new Regex(Regex.Escape(blocker)));
                    step.ExecuteCommittedPhase(begin);
                    step.PlanNextPhase(new FlowPhaseContinuation(begin, "{}", "{}", 1));
                    var observe = Phase(port.Requests.Last());
                    observe.StepContext = context;
                    step.ExecuteCommittedPhase(observe);
                    var details = (IFlowStepFailureDetails)step;
                    Assert.That(step.Poll(context), Does.Contain(code));
                    Assert.That(port.Outputs["resultCode"], Is.EqualTo("\"Failed\""));
                    Assert.That(details.OriginalException(code), Is.InstanceOf<IOException>());
                    Assert.That(details.OriginalException(code).StackTrace, Does.Contain("CaptureAndSaveAsync"));
                    Assert.That(details.ReadFailure(code).diagnostic, Does.Contain("ResourcesReleased"));
                    Assert.That(details.WasFailureReported(code), Is.True);
                    Assert.That(messages.Count, Is.EqualTo(1));
                    step.Cleanup(context);
                    step.ExecuteCommittedPhase(Phase(port.Requests.Last()));
                    Assert.That(step.Cleanup(context), Does.Contain("Succeeded"));
                    Assert.That(FastCapture.IsBusy, Is.False);
                }
            }
            finally { Application.logMessageReceived -= Capture; File.Delete(blocker); }
        }

        private static FlowStepContext ScreenshotContext(string outputPath)
        {
            var args = FlowJsonValue.EmptyObject
                .With("ContractVersion", FlowJsonValue.From(1L))
                .With("CompletionPolicy", FlowJsonValue.From("allOrNothing"))
                .With("Targets", FlowJsonValue.ArrayValue(FlowJsonValue.EmptyObject.With("Kind", FlowJsonValue.From("gameView"))
                    .With("Width", FlowJsonValue.From(32L)).With("Height", FlowJsonValue.From(32L))))
                .With("OutputFilePath", FlowJsonValue.From(outputPath));
            return new FlowStepContext(new FlowCaseContext("r", "row", "activation", null, FlowJsonValue.EmptyObject, null),
                "i", "node", args, null, null, null, null);
        }

        [Test]
        public async Task ExplicitScreenshotFaultReachesOriginalConsoleWithoutLaterStepCallbacks()
        {
            Assert.That(FastCapture.IsBusy, Is.False);
            Assert.That(FastCapture.BeforeCaptureForTests, Is.Null);
            string marker = "late-explicit-" + Guid.NewGuid().ToString("N");
            var context = ScreenshotContext(Path.Combine(Path.GetTempPath(), marker + ".png"));
            var received = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var messages = new List<string>();
            void Capture(string text, string stack, LogType type)
            {
                if (type != LogType.Exception || !text.Contains(marker)) return;
                messages.Add(text); received.TrySetResult(true);
            }
            Application.logMessageReceived += Capture;
            try
            {
                FastCapture.BeforeCaptureForTests = () => throw new IOException(marker);
                var port = new Port { AcceptCheckpoints = true, OperationId = "original" };
                var step = new FastCaptureStep();
                LogAssert.Expect(LogType.Exception, new Regex(Regex.Escape(marker)));
                using (FlowExecutionService.EnterCoreCallback(port, true))
                {
                    Assert.That(step.Validate(context), Does.Contain("true"));
                    step.Execute(context);
                    var begin = Phase(port.Requests.Single());
                    begin.StepContext = context;
                    step.ExecuteCommittedPhase(begin);
                }
                await Task.WhenAny(received.Task, Task.Delay(TimeSpan.FromSeconds(8)));
                Assert.That(received.Task.IsCompleted, Is.True);
                Assert.That(messages.Count, Is.EqualTo(1));
                Assert.That(messages[0], Does.Contain("[original/i]").And.Contain("IOException"));
                Assert.That(port.Outputs, Is.Empty);
                Assert.That(port.Requests.Count, Is.EqualTo(1));
                Assert.That(FastCapture.IsBusy, Is.False);
            }
            finally { FastCapture.BeforeCaptureForTests = null; Application.logMessageReceived -= Capture; }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ExplicitScreenshotReportsIndependentReleaseFaultAndRetainsFailedCleanup(bool alsoFailedCapture)
        {
            string marker = Guid.NewGuid().ToString("N");
            var capture = alsoFailedCapture ? new IOException("capture failed " + marker) : null;
            var release = new IOException("release failed " + marker);
            var ownership = new FastCaptureNative.NativeOwnership(null) { returnCleanupFailures = true };
            ownership.Release(() => throw release);
            var result = new FastCaptureResult {
                Code = FastCaptureResultCode.Failed, OriginalFailure = capture, Message = "unverified",
                Cleanup = new FastCaptureCleanup { OriginalFailure = ownership.cleanupFailure, Errors = new[] { release.ToString() } }
            };
            Assert.That(ownership.unverifiedReleases.Count, Is.EqualTo(1));
            Assert.That(release.StackTrace, Is.Not.Empty);
            var step = new FastCaptureStep();
            var port = new Port { AcceptCheckpoints = true };
            using (FlowExecutionService.EnterCoreCallback(port, true))
            {
                if (alsoFailedCapture) LogAssert.Expect(LogType.Exception, new Regex("capture failed " + marker));
                LogAssert.Expect(LogType.Exception, new Regex("release failed " + marker));
                var observed = typeof(FastCaptureStep).GetMethod("ObserveCaptureFaults", BindingFlags.Static | BindingFlags.NonPublic)
                    .Invoke(null, new object[] { Task.FromResult(result), FlowStepDiagnostics.Capture("i") });
                typeof(FastCaptureStep).GetField("_capture", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(step, observed);
                var phase = new FlowCommittedPhase("r", "op", "i", "occ", "ticket", "observe1", FlowPhasePurpose.Business,
                    "flow.json.observe", "{}", "{}", "{}", 100);
                step.ExecuteCommittedPhase(phase);
                const string code = "FLOW_FASTCAPTURE_FAILED";
                var details = (IFlowStepFailureDetails)step;
                Assert.That(details.OriginalException(code), Is.SameAs(capture ?? release));
                Assert.That(details.WasFailureReported(code), Is.True);
                step.Cleanup("r", "i", "{}", "{}");
                step.ExecuteCommittedPhase(Phase(port.Requests.Single()));
                Assert.That(step.Cleanup("r", "i", "{}", "{}"), Does.Contain("Failed"));
                Assert.That(details.OriginalException(code), Is.SameAs(release));
                Assert.That(details.WasFailureReported(code), Is.True, "The captured release fault was already reported.");
            }
        }
    }
}
