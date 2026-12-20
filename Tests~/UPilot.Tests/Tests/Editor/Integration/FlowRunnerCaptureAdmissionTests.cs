using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using NUnit.Framework;
using UnityEngine;

namespace CodingRiver.UPilot.Tests
{
    [Parallelizable(ParallelScope.None)]
    public sealed class FlowRunnerCaptureAdmissionTests
    {
        private const string Capture = "{\"kind\":\"Action\",\"nodeId\":\"cap\",\"stepId\":\"upilot.console_capture_start\",\"arguments\":{},\"timeoutMs\":10000,\"cleanupTimeoutMs\":3000}";
        private static string Plan(bool both) => "{\"format\":\"upilot.flow\",\"schemaVersion\":2,\"name\":\"capture preflight\",\"budget\":{\"totalMs\":500000},\"caseDefinitions\":["
            + Case("plain", "") + "," + Case("logs", Capture) + "],\"selection\":[{\"caseId\":\"plain\",\"selectionId\":\"p\",\"inputs\":{}}"
            + (both ? ",{\"caseId\":\"logs\",\"selectionId\":\"l\",\"inputs\":{}}" : "") + "]}";
        private static string Case(string id, string actions) => "{\"caseId\":\"" + id + "\",\"normal\":{\"kind\":\"Sequence\",\"nodeId\":\"n\",\"children\":[" + actions
            + "]},\"finally\":{\"kind\":\"Sequence\",\"nodeId\":\"f\",\"children\":[]}}";
        private static ConsoleCaptureManifest M(string id) => new() { active = true, sessionId = id, title = "Flow (not proof)" };

        [TestCase("none")][TestCase("cancel")][TestCase("swap")][TestCase("ended")][TestCase("busy")][TestCase("unverified")][TestCase("identity")]
        public async Task DecisionIsBoundToOneLiveSession(string situation)
        {
            var live = M(situation == "identity" ? "" : "A"); var dialogs = new List<string>(); var stops = new List<string>(); int reads = 0, admitted = 0;
            string refusal = null;
            try
            {
                await FlowManagementWindow.AdmitCaptureAsync(situation == "none" ? null : "case", () => { reads++; return live; }, m => {
                    dialogs.Add(m.sessionId);
                    if (situation == "swap" && dialogs.Count == 1) live = M("B");
                    if (situation == "ended") live = null;
                    return Task.FromResult(situation != "cancel");
                }, m => { stops.Add(m.sessionId); if (situation == "unverified") throw new IOException("hash mismatch"); live = null; return Task.CompletedTask; },
                () => {}, () => situation == "busy" ? "原运行仍在进行" : "");
                admitted++;
            }
            catch (FlowManagementWindow.RunnerAdmissionRefused e) { refusal = e.Message; }
            catch (InvalidOperationException e) when (situation == "unverified") { refusal = e.Message; Assert.That(e.InnerException, Is.TypeOf<IOException>()); }
            Assert.That(dialogs, Is.EqualTo(situation == "none" || situation == "identity" ? Array.Empty<string>() : situation == "swap" ? new[]{"A","B"} : new[]{"A"}));
            Assert.That(stops, Is.EqualTo(situation == "swap" ? new[]{"B"} : situation == "busy" || situation == "unverified" ? new[]{"A"} : Array.Empty<string>()));
            Assert.That(admitted, Is.EqualTo(situation == "swap" || situation == "none" || situation == "ended" ? 1 : 0));
            if (admitted == 0) Assert.That(refusal, Is.Not.Empty);
            if (situation == "none") Assert.That(reads, Is.Zero);
            if (situation == "cancel") Assert.That(live.active, Is.True);
        }

        [TestCase(false, true)][TestCase(true, false)]
        public void ClickDoesNotSubstituteForEffectivePermissions(bool write, bool scope)
        {
            var grants = new UPilotAutomationAuthorizationConfig { automationAuthorizationScopes = scope ? new[]{"captureForceStop"} : Array.Empty<string>() };
            Assert.That(Assert.Throws<InvalidOperationException>(() => UPilotConsoleCaptureService.RequireRunnerStopAuthorization(write, grants)).Message,
                Does.Contain("FLOW_CAPTURE_PREEMPT_DENIED"));
        }

        [Test]
        public async Task TextCaptureIncludesManualDispositionInsideVerifiedRange()
        {
            string id = Guid.NewGuid().ToString("N"), session = null, project = UPilotProjectConfig.ProjectRoot;
            string directory = Path.Combine(project, "Logs", "UPilot", "RunnerAuditTests", id);
            try
            {
                Assert.That(UPilotConsoleCaptureService.ObserveRunnerCapture(), Is.Null);
                // Production gives the text writer the existing Suite report directory.
                await Task.Run(() => Directory.CreateDirectory(directory));
                var start = UPilotConsoleCaptureApi.Start(new ConsoleCaptureStartPayload { runText = true, ownerId = id,
                    requestKey = id, ownerToken = id, path = directory });
                Assert.That(start.ok, Is.True, start.error); session = start.session.sessionId;
                var stop = await UPilotConsoleCaptureService.AwaitFlowStop(UPilotConsoleCaptureService.StopFromRunner(project, session, id, "logs"));
                Assert.That(stop.ok, Is.True, stop.error); Assert.That(stop.session.artifactLayoutVersion, Is.EqualTo(4));
                var verified = await UPilotConsoleCaptureApi.VerifyStoppedAsync(session, default, stop.session);
                Assert.That(verified.artifactsVerified, Is.True, verified.errorMessage);
                var audit = await Task.Run(() => File.ReadAllText(stop.session.jsonlPath));
                Assert.That(audit, Does.Contain("manual_preemption").And.Contain("FlowRunner").And.Contain(session));
                stop.session.stopSelection = "not-the-confirmed-case";
                var mismatch = await UPilotConsoleCaptureApi.VerifyStoppedAsync(session, default, stop.session);
                Assert.That(mismatch.artifactsVerified, Is.False); Assert.That(mismatch.errorMessage, Does.Contain("AUDIT_MISSING"));
            }
            finally
            {
                if (session != null && UPilotConsoleCaptureApi.Status(session).session?.active == true)
                    await UPilotConsoleCaptureService.AwaitFlowStop(UPilotConsoleCaptureApi.Stop(session, id));
            }
        }

        [Test]
        public async Task ClosingActualConfirmationWhileWaitingKeepsCaptureAndDoesNotSubmit()
        {
            FlowCaptureConflictWindow window = null;
            var original = M("test-dialog");
            try
            {
                var waiting = FlowManagementWindow.AdmitCaptureAsync("case", () => original,
                    m => (window = FlowCaptureConflictWindow.Open("仅测试：取消确认，不操作真实采集。", () => true)).Decision,
                    m => throw new AssertionException("close must not stop"), () => {}, () => throw new AssertionException("close must not submit"));
                Assert.That(waiting.IsCompleted, Is.False);
                await Task.Yield(); window.Close();
                try { await waiting; Assert.Fail("Expected a normal refusal"); }
                catch (FlowManagementWindow.RunnerAdmissionRefused e) { Assert.That(e.Message, Does.Contain("保留")); }
            }
            finally { if (window != null) window.Close(); }
        }

        [Test]
        public async Task OnlySelectedCasesCountAndUnrelatedFlowTitleIsNotOwnership()
        {
            var batch = new FlowSourceBatchCheckpoint { items = new[]{new FlowSourceBatchItem { preparedPlan = new FlowAcceptedPlanCheckpoint { canonicalJson = Plan(false) } }} };
            Assert.That(await FlowExecutionService.FindRunnerCaptureConflictAsync(batch, () => throw new AssertionException("unexpected capture check"), default), Is.Null);
            batch.items[0].preparedPlan.canonicalJson = Plan(true);
            Assert.That(await FlowExecutionService.FindRunnerCaptureConflictAsync(batch, () => null, default), Does.Contain("Case=logs"));
            Assert.That(FlowManagementWindow.DescribeCapture(M("A"), "selected", null), Does.Contain("来源：未知"));
        }

        [Test]
        public async Task PreemptingActiveFlowSealsOnlyItsEvidenceAndRefusesSecondBatch()
        {
            string id = Guid.NewGuid().ToString("N"), rel = "Assets/flow-preempt-" + id + ".flow.json";
            string path = Path.Combine(UPilotProjectConfig.ProjectRoot, rel), first = "running-" + id, second = "waiting-" + id, batchId = null;
            var until = DateTime.UtcNow.AddSeconds(90);
            using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(75));
            try
            {
                Assert.That(UPilotConsoleCaptureService.ObserveRunnerCapture(), Is.Null, "Do not take another session");
                var json = Plan(true).Replace(Capture, Capture + ",{" + "\"kind\":\"Action\",\"nodeId\":\"hold\",\"stepId\":\"upilot.wait_seconds\",\"arguments\":{\"seconds\":10},\"timeoutMs\":18000,\"cleanupTimeoutMs\":3000}");
                await Task.Run(() => File.WriteAllText(path, json));
                var files = new[]{new FlowSourceCatalogFile { sourcePath = rel, sourceFormat = "json" }};
                var selection = new string[][] {new[]{"l"}};
                var batch = await FlowExecutionService.StartRunnerSourceBatchAsync(first, files, selection, null, ct.Token);
                batchId = batch.batchId;
                FlowExecutionService.CurrentSnapshot state;
                do { ct.Token.ThrowIfCancellationRequested(); await Task.Delay(25); state = FlowExecutionService.GetCurrentSnapshot(); }
                while (state.run?.terminal != false || string.IsNullOrEmpty(state.run.captureSessionId));
                string session = state.run.captureSessionId, runId = state.run.runId; int prompts = 0;
                try
                {
                    // The original batch reports its expected business failure. Accept only this exact operation/root.
                    UnityEngine.TestTools.LogAssert.Expect(LogType.Error, new System.Text.RegularExpressions.Regex(
                        "批次错误码=FLOW_SOURCE_BATCH_CASE_FAILED 原始错误码=FLOW_CAPTURE_MANUALLY_PREEMPTED batchId=" + batchId + " operationId=" + first));
                    using var intent = FlowExecutionService.BeginPendingFlow(second);
                    await FlowExecutionService.StartRunnerSourceBatchAsync(second, files, selection, null, ct.Token,
                        beforeSubmit: (b, token) => FlowManagementWindow.RunnerCaptureAdmissionAsync(b, token, (text, current) => {
                            Assert.That(text, Does.Contain(session).And.Contain(runId).And.Contain("正在运行的 Flow").And.Contain("Case：logs"));
                            prompts++; return Task.FromResult(true);
                        }));
                    Assert.Fail("Busy original must not be replaced");
                }
                catch (FlowManagementWindow.RunnerAdmissionRefused refusal) { Assert.That(refusal.Message, Does.Contain(runId)); }
                Assert.That(prompts, Is.EqualTo(1));
                Assert.That(UPilotConsoleCaptureApi.Status(session).session.stopOperationId, Is.EqualTo(second));
                do { ct.Token.ThrowIfCancellationRequested(); await Task.Delay(25); state = FlowExecutionService.GetCurrentSnapshot(); }
                while (state.sourceBatch?.terminal != true || state.sourceBatch.reportOutcome == "Pending");
                Assert.That(state.sourceBatch.batchId, Is.EqualTo(batchId)); Assert.That(state.sourceBatch.status, Is.EqualTo("Failed"));
                Assert.That(state.suite.caseRuns.Single().errorCode, Is.EqualTo("FLOW_CAPTURE_MANUALLY_PREEMPTED"));
                Assert.That(state.suite.cleanupOutcome, Is.EqualTo("Verified")); Assert.That(state.suite.evidenceOutcome, Is.EqualTo("Unverified"));
                Assert.That(state.responsibility.executionBlocked, Is.False, state.responsibility.blockingReason);
                Assert.That(UPilotConsoleCaptureService.ObserveRunnerCapture(), Is.Null);
            }
            catch (OperationCanceledException e) { Assert.Fail("Unexpected cancellation: " + e); }
            finally
            {
                if (batchId != null && FlowExecutionService.GetCurrentSnapshot().sourceBatch?.batchId == batchId)
                {
                    FlowExecutionService.CancelRunnerSourceBatch(batchId);
                    while (DateTime.UtcNow < until && FlowExecutionService.GetCurrentSnapshot().sourceBatch?.terminal == false) await Task.Delay(25);
                }
                await Task.Run(() => { File.Delete(path); File.Delete(path + ".meta"); });
            }
        }

        [Test]
        public async Task ManualSelectionPreservesExternalLogsAndSubmitsExactlyOneRealBatch()
        {
            var project = UPilotProjectConfig.ProjectRoot;
            string id = Guid.NewGuid().ToString("N"), relative = "Assets/flow-cap-" + id + ".flow.json", path = Path.Combine(project, relative);
            string own = null, batchId = null, op = "runner-cap-test-" + id;
            var until = DateTime.UtcNow.AddSeconds(90);
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(75));
            try
            {
                Assert.That(UPilotConsoleCaptureService.ObserveRunnerCapture(), Is.Null, "Fixture must not take another task's capture");
                Assert.That(FlowExecutionService.GetCurrentSnapshot().busy, Is.False);
                await Task.Run(() => File.WriteAllText(path, Plan(true)));
                var started = UPilotConsoleCaptureApi.Start(new ConsoleCaptureStartPayload { ownerId = "runner-test-external", ownerToken = id, title = "Flow is just a title", requestKey = id });
                Assert.That(started.ok, Is.True, started.error); own = started.session.sessionId;
                Debug.Log("external evidence " + id);
                int dialogs = 0;
                using var pending = FlowExecutionService.BeginPendingFlow(op);
                var batch = await FlowExecutionService.StartRunnerSourceBatchAsync(op, new[]{new FlowSourceCatalogFile { sourcePath = relative, sourceFormat = "json" }},
                    new string[][] { null }, null, cancel.Token, beforeSubmit: (b, ct) => FlowManagementWindow.RunnerCaptureAdmissionAsync(b, ct, (text, current) => {
                        dialogs++; Assert.That(text, Does.Contain(own).And.Contain("C# API").And.Contain("runner-test-external").And.Contain("Case=logs")); return Task.FromResult(true);
                    }));
                batchId = batch.batchId;
                Assert.That(dialogs, Is.EqualTo(1));
                var stopped = UPilotConsoleCaptureService.ObservePersistedCapture(own);
                Assert.That(stopped.stopDisposition, Is.EqualTo("manual_preemption")); Assert.That(stopped.stopInitiator, Is.EqualTo("FlowRunner"));
                Assert.That(stopped.stopOperationId, Is.EqualTo(op)); Assert.That(stopped.stopRequestedAtUtcMs, Is.GreaterThan(0));
                Assert.That(stopped.stopSelection, Does.Contain("Case=logs")); Assert.That(stopped.totalCount, Is.GreaterThanOrEqualTo(1));
                var verified = await UPilotConsoleCaptureApi.VerifyStoppedAsync(own, cancel.Token); Assert.That(verified.artifactsVerified, Is.True, verified.errorMessage);
                while ((!batch.terminal || batch.reportOutcome == "Pending") && DateTime.UtcNow < until.AddSeconds(-15))
                { await Task.Delay(25); batch = FlowExecutionService.GetCurrentSnapshot().sourceBatch; Assert.That(batch.batchId, Is.EqualTo(batchId)); }
                Assert.That(batch.status, Is.EqualTo("Succeeded"), JsonUtility.ToJson(batch)); Assert.That(batch.items.Length, Is.EqualTo(2));
                Assert.That(batch.operationId, Is.EqualTo(op)); Assert.That(batch.reportOutcome, Is.EqualTo("Written"));
            }
            catch (OperationCanceledException e) { Assert.Fail("Unexpected cancellation: " + e); }
            finally
            {
                if (batchId != null && FlowExecutionService.GetCurrentSnapshot().sourceBatch?.batchId == batchId)
                {
                    FlowExecutionService.CancelRunnerSourceBatch(batchId);
                    while (DateTime.UtcNow < until && FlowExecutionService.GetCurrentSnapshot().sourceBatch?.terminal == false) await Task.Delay(25);
                }
                if (own != null && UPilotConsoleCaptureApi.Status(own).session?.active == true) UPilotConsoleCaptureApi.Stop(own, id);
                await Task.Run(() => { File.Delete(path); File.Delete(path + ".meta"); });
            }
        }
    }
}
