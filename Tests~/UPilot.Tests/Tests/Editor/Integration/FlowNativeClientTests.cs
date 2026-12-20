using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests
{
    public sealed class FlowNativeClientTests
    {
        [Test]
        public void NativeActionPreservesLiteralArgumentsAndRequiresExplicitKeyboardTarget()
        {
            const string literal = "{{name}} \"quoted\" \\path\n中文";
            var parameters = new Dictionary<string, string> { ["selector"] = "#name", ["value"] = literal };
            string action = FlowFixtureClient.UiAction("enter-name", "upilot.flow.ui.type_text", parameters, 20000);
            parameters["value"] = "changed after construction";
            var plan = FlowPlanBuilder.SingleCase("native-client", FlowPlanBuilder.Sequence("normal", action),
                FlowPlanBuilder.Sequence("finally"), 300000);
            var root = FlowJsonCodec.ParseObject(plan.Json);
            var node = FlowJsonSchema.Property(FlowJsonSchema.Property(FlowJsonSchema.Property(root, "caseDefinitions").Elements().Single(), "normal"), "children").Elements().Single();
            Assert.That(FlowJsonSchema.Property(node, "stepId").Value, Is.EqualTo("upilot.flow.ui.type_text"));
            Assert.That(FlowJsonSchema.Property(FlowJsonSchema.Property(FlowJsonSchema.Property(node, "arguments"), "parameters"), "value").Value, Is.EqualTo(literal));
            Assert.That(plan.Json, Does.Not.Contain("compat-action").And.Not.Contain("compatibility-actions.yaml"));
            Assert.Throws<ArgumentException>(() => FlowFixtureClient.UiAction("key", "upilot.flow.ui.press_key",
                new Dictionary<string, string> { ["key"] = "A" }, 20000));
            Assert.That(FlowJsonSchema.Property(FlowJsonCodec.ParseObject(FlowPlanBuilder.Action("scalar", "project.scalar", "42", 1000)), "arguments").Value, Is.EqualTo("42"));
            var native = FlowPlanBuilder.SingleCase("pure validation", FlowPlanBuilder.Sequence("normal",
                FlowPlanBuilder.Action("wait", "upilot.wait_seconds", "{\"seconds\":0}", 1000)),
                FlowPlanBuilder.Sequence("finally"), 300000);
            string validation = FlowClient.ValidateFlowJson(native.Json);
            Assert.That(FlowJsonSchema.Property(FlowJsonCodec.ParseObject(validation), "ok").Value, Is.EqualTo("true"), validation);
        }

        [Test]
        public void NativeResultRetainsRowsWarningsAndIndependentSnapshotsWithoutReadingArtifacts()
        {
            var suite = Suite();
            suite.status = "SucceededWithWarnings";
            suite.caseRuns = new[] {
                new FlowStepSuiteCaseResult { caseId = "same", rowId = "a", caseInstanceId = "a", runId = "run-a", status = "SucceededWithWarnings", startCommitted = true },
                new FlowStepSuiteCaseResult { caseId = "same", rowId = "b", caseInstanceId = "b", runId = "run-b", status = "Skipped" } };
            var result = FlowRunResult.FromTerminalJson(State(suite), Path.GetTempPath());
            Assert.That(result.Status, Is.EqualTo("SucceededWithWarnings"));
            Assert.That(result.Cases.Select(item => item.RowId), Is.EqualTo(new[] { "a", "b" }));
            Assert.That(result.Cases[0].Status, Is.EqualTo("SucceededWithWarnings"));
            Assert.That(result.CleanupOutcome, Is.EqualTo("Verified"));
            var detached = result.ReadSuiteSnapshot(); detached.caseRuns[0].status = "Failed";
            result.Cases[0].ReadSnapshot().status = "Failed";
            Assert.That(result.Cases[0].Status, Is.EqualTo("SucceededWithWarnings"));
            Assert.That(result.ReadSuiteSnapshot().caseRuns[0].status, Is.EqualTo("SucceededWithWarnings"));
        }

        [Test]
        public async Task EvidencePreservesLoopOccurrencesFinallyAndCommittedOutputs()
        {
            string root = NewDirectory();
            try
            {
                var result = BuildEvidence(root);
                var evidence = await result.Cases.Single().ReadEvidenceAsync();
                Assert.That(evidence.Occurrences.Select(item => item.InstanceId), Is.EqualTo(new[] { "iteration-0", "iteration-1", "restore" }));
                Assert.That(evidence.Occurrences.Take(2).Select(item => item.NodeId), Is.EqualTo(new[] { "read", "read" }));
                Assert.That(evidence.Occurrences[1].LoopCoordinatesJson, Does.Contain("\"iteration\":1"));
                Assert.That(evidence.Occurrences[2].Phase, Is.EqualTo("Finally"));
                Assert.That(evidence.Occurrences[0].SourcePath, Is.EqualTo("NativePlan.Read"));
                Assert.That(evidence.Occurrences[1].ReadCommittedOutputsJson(), Is.EqualTo("{\"value\":\"{{literal}}\"}"));
                evidence.Occurrences[1].ReadSnapshot().outcome = "Failed";
                Assert.That(evidence.Occurrences[1].ReadSnapshot().outcome, Is.EqualTo("Succeeded"));
                await Task.Run(() => {
                    new MarkdownReporter(new ReporterOptions { ReportRootPath = root }).WriteCaseReport(result.Cases[0], evidence);
                    Assert.That(File.ReadAllText(Path.Combine(root, "Cases", "run.json")), Is.EqualTo(evidence.SummaryJson));
                    Assert.That(File.ReadAllText(Path.Combine(root, "Cases", "run.md")), Does.Contain("iteration-1").And.Contain("Finally"));
                });
            }
            catch (OperationCanceledException error) { Assert.Fail("Unexpected cancellation: " + error); }
            finally { Directory.Delete(root, true); }
        }

        [Test]
        public async Task EvidenceRejectsChangedBytesAndMismatchedOriginalIdentity()
        {
            string root = NewDirectory();
            try
            {
                var result = BuildEvidence(root);
                File.AppendAllText(Path.Combine(root, "summary.json"), " ");
                LogAssert.Expect(LogType.Exception, new Regex("InvalidDataException: FLOW_ARTIFACT_BYTES_UNVERIFIED"));
                Exception failure = null;
                try { await result.Cases[0].ReadEvidenceAsync(); } catch (InvalidDataException error) { failure = error; }
                Assert.That(failure, Is.Not.Null);
                result = BuildEvidence(root, wrongIdentity: true);
                LogAssert.Expect(LogType.Exception, new Regex("InvalidDataException: FLOW_CASE_EVIDENCE_IDENTITY_MISMATCH"));
                failure = null;
                try { await result.Cases[0].ReadEvidenceAsync(); } catch (InvalidDataException error) { failure = error; }
                Assert.That(failure, Is.Not.Null);
            }
            catch (OperationCanceledException error) { Assert.Fail("Unexpected cancellation: " + error); }
            finally { Directory.Delete(root, true); }
        }

        private static FlowRunResult BuildEvidence(string root, bool wrongIdentity = false)
        {
            var suite = Suite();
            suite.version = 2; suite.plan = null; suite.acceptanceSnapshot = null;
            const string outputs = "{\"value\":\"{{literal}}\"}";
            var records = new[] { "iteration-0", "iteration-1", "restore" }.Select(id => new FlowStepRecord {
                instanceId = id, outcome = FlowStepStatus.Succeeded, outputsJson = outputs,
                outputsSha256 = Hash(Encoding.UTF8.GetBytes(outputs)), outputsCommitted = true }).ToList();
            var checkpoint = new FlowSuiteCheckpointV2 { storageFormatVersion = 2, suite = suite,
                acceptedPlan = new FlowAcceptedPlanCheckpoint { sourceMapJson = "{\"read\":{\"sourcePath\":\"NativePlan.Read\"}}" },
                activeChild = new FlowRunCheckpointV2 { storageFormatVersion = 2,
                    header = new FlowStepRun { version = 2, plan = null, runId = "run", operationId = "operation", steps = records },
                    control = new FlowControlCheckpoint { storageFormatVersion = 1, frames = Array.Empty<FlowControlFrameCheckpoint>(),
                        abandonments = Array.Empty<FlowControlAbandonmentCheckpoint>() },
                    predicateDecisions = Array.Empty<FlowPredicateDecisionCheckpoint>(),
                    occurrences = records.Select((record, index) => new FlowOccurrenceCheckpoint { recordIndex = index,
                        occurrenceId = record.instanceId, nodeId = index == 2 ? "restore" : "read", phase = index == 2 ? "Finally" : "Normal",
                        loopAncestry = index == 2 ? Array.Empty<FlowLoopCoordinateCheckpoint>() : new[] {
                            new FlowLoopCoordinateCheckpoint { nodeId = "loop", activationId = "loop-activation", iteration = index } } }).ToArray() } };
            var summary = new FlowReportSummary { runId = "run", operationId = wrongIdentity ? "another-operation" : "operation",
                cases = records.Select((record, index) => new FlowReportCase { id = record.instanceId,
                    nodeId = index == 2 ? "restore" : "read", stepId = "project.read", outcome = "Succeeded",
                    phaseId = index == 2 ? "Finally" : "Normal", outputsJson = outputs, outputsSha256 = record.outputsSha256,
                    outputsCommitted = true }).ToArray() };
            var artifacts = new[] { Write(root, "checkpoint.json", "executionCheckpoint", new FlowV2PersistenceCodec().SerializeSuiteCheckpoint(checkpoint, false)),
                Write(root, "summary.json", "summary", JsonUtility.ToJson(summary)) };
            suite.caseRuns = new[] { new FlowStepSuiteCaseResult { caseId = "case", caseInstanceId = "case/default", rowId = "default",
                runId = "run", status = "Succeeded", startCommitted = true, artifacts = artifacts } };
            return FlowRunResult.FromTerminalJson(State(suite), root);
        }
        private static FlowStepSuiteRun Suite() => new() { suiteRunId = "suite", operationId = "operation", terminal = true,
            status = "Succeeded", businessOutcome = "Passed", cleanupOutcome = "Verified", evidenceOutcome = "Verified", reportOutcome = "Written" };
        private static string State(FlowStepSuiteRun suite) => FlowPlanBuilder.Json(FlowPlanBuilder.Object(("ok", true), ("started", true),
            ("terminal", true), ("suiteRunId", suite.suiteRunId), ("operationId", suite.operationId), ("status", suite.status),
            ("domain", FlowJsonCodec.ParseObject(JsonUtility.ToJson(suite)))));
        private static FlowReportArtifact Write(string root, string name, string kind, string text)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text); File.WriteAllBytes(Path.Combine(root, name), bytes);
            return new FlowReportArtifact { kind = kind, path = name, bytes = bytes.LongLength, sha256 = Hash(bytes) };
        }
        private static string Hash(byte[] bytes)
        { using var sha = SHA256.Create(); return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant(); }
        private static string NewDirectory()
        { string root = Path.Combine(Path.GetTempPath(), "UPilotFlowNativeClient", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root); return root; }
    }
}
