using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using CodingRiver.UPilot.Flow.Core;
using CodingRiver.UPilot.Flow.Yaml;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    // Test caller/evidence reader only: production public client and original owner run every action.
    internal static class UPilotFlowNativeSessionContract
    {
        [Serializable] internal sealed class State
        {
            public bool ok, started, terminal, cleanupPending, workerPending;
            public string runId, suiteRunId, operationId, status, error, detail;
            public FlowStepSuiteRun domain;
        }
        [Serializable] private sealed class Archive { public FlowFixtureGroupCheckpoint[] groups; }
        [Serializable] internal sealed class Driver
        {
            public string driver, nativeReceiptJson, captureBackend, snapshotEventType;
            public bool readbackVerified, captureReleaseVerified, mutationUnverified, pairObserved, sequenceUnverified;
            public int snapshotEntryCount, nativeReadbacks, queuedEvents, explicitUpdates, uiBridgeEvents, downReceipts, upReceipts, clickReceipts;
            public long snapshotRevision;
            public Entry[] snapshotEntries;
        }
        [Serializable] internal sealed class Entry { public int index; public string type, text, api; public Rect rect; }
        internal sealed class Evidence
        {
            internal FlowRunResult Result;
            internal State State;
            internal FlowSuiteCheckpointV2[] Children;
            internal FlowFixtureGroupCheckpoint[] Fixtures;
            internal IEnumerable<FlowStepRecord> Records => Children.SelectMany(item => item.activeChild.header.steps);
            internal FlowFixtureRuntimeCheckpoint Fixture => Fixtures.Single().runtime;
        }
        internal static Dictionary<string, object> Action(string action, params (string key, string value)[] fields)
        {
            var result = new Dictionary<string, object> { ["name"] = action, ["action"] = action };
            foreach (var field in fields) result.Add(field.key, field.value);
            return result;
        }
        internal static FlowRunOptions Options(bool official = true, bool input = false) => new() {
            Headed = false, RequireOfficialHost = official, RequireInputSystemKeyboardDriver = input,
            DefaultTimeoutMs = 2000, DebugOnFailure = false, ScreenshotOnFailure = false, Unattended = true };
        internal static async Task<Evidence> Run(EditorWindow window, FlowRunOptions options, int rows,
            params Dictionary<string, object>[] actions)
        {
            var source = new Dictionary<string, object> { ["schemaVersion"] = UPilotFlowSchema.CurrentVersion,
                ["name"] = "Native session contract", ["steps"] = actions };
            if (rows > 1) source["data"] = new Dictionary<string, object> { ["rows"] = Enumerable.Range(0, rows)
                .Select(index => new Dictionary<string, object> { ["row"] = index }).ToArray() };
            string document = new FlowYamlCodec().SerializeJsonCompatible(source);
            var result = await new FlowYamlClient().RunAsync(document, "native-session-contract.yaml", window.rootVisualElement, options);
            Assert.That(result.SuiteRunId, Is.Not.Empty); Assert.That(result.OperationId, Is.Not.Empty);
            var state = JsonUtility.FromJson<State>(FlowExecutionService.FlowStateJson(result.SuiteRunId, result.OperationId));
            Assert.That(state.ok && state.started && state.terminal, Is.True, state.error + ":" + state.detail);
            Assert.That(state.cleanupPending || state.workerPending, Is.False);
            Assert.That(state.domain.suiteRunId, Is.EqualTo(result.SuiteRunId));
            Assert.That(state.domain.operationId, Is.EqualTo(result.OperationId));
            Assert.That(state.domain.serviceLifecycleId, Is.Not.Empty); Assert.That(state.domain.editorIdentity, Is.Not.Empty);
            Assert.That(state.domain.caseRuns, Has.Length.EqualTo(rows));
            string project = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            var artifacts = state.domain.caseRuns.SelectMany(row => row.artifacts).Concat(state.domain.artifacts)
                .Where(item => item.kind == "executionCheckpoint" || item.kind == "fixtureSummary")
                // Suite manifests also include the Case's original artifacts. Deduplicate
                // identical declarations only; mismatched hashes/sizes still fail verification.
                .GroupBy(item => (item.kind, item.path, item.referenceVersion, item.offset, item.recordId, item.bytes, item.sha256)).Select(group => group.First()).ToArray();
            var bytes = await Task.Run(() => artifacts.Select(item => ReadVerified(project, item)).ToArray());
            var children = await Task.Run(() => artifacts.Select((item, index) => (item, index))
                .Where(value => value.item.kind == "executionCheckpoint")
                .Select(value => FlowCheckpointEvidenceStore.Read(bytes[value.index], project, () => { })).ToArray());
            Assert.That(children, Has.Length.EqualTo(rows));
            foreach (var row in state.domain.caseRuns)
            {
                Assert.That(row.startCommitted, Is.True);
                var child = children.Single(item => item.activeChild.header.runId == row.runId);
                Assert.That(child.suite.suiteRunId, Is.EqualTo(state.domain.suiteRunId));
                Assert.That(child.suite.operationId, Is.EqualTo(state.domain.operationId));
                // The report checkpoint is exported before ReportCommit sets terminal.
                // The original owner's completed Suite row carries the terminal Case evidence.
                Assert.That(row.reportOutcome, Is.EqualTo("Written"));
                Assert.That(child.activeChild.header.status, Is.EqualTo(row.originalStatus));
                Assert.That(child.activeChild.header.cleanupPending, Is.False);
            }
            string fixtures = bytes[Array.FindIndex(artifacts, item => item.kind == "fixtureSummary")];
            var evidence = new Evidence { Result = result, State = state, Children = children,
                Fixtures = JsonUtility.FromJson<Archive>("{\"groups\":" + fixtures + "}").groups };
            VerifyOwnedRelease(evidence, window); return evidence;
        }
        private static string ReadVerified(string project, FlowReportArtifact artifact)
        {
            string full = Path.GetFullPath(Path.Combine(project, artifact.path));
            if (!full.StartsWith(project + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Native session artifact escaped exact project: " + artifact.kind);
            if (artifact.referenceVersion == 1)
            {
                if (!string.Equals(full, artifact.path, StringComparison.Ordinal))
                    throw new InvalidDataException("Native session report record path changed: " + artifact.kind);
                return FlowReportStream.ReadValue(artifact, () => { });
            }
            byte[] bytes = File.ReadAllBytes(full);
            using var sha = SHA256.Create(); string hash = string.Concat(sha.ComputeHash(bytes).Select(value => value.ToString("x2", CultureInfo.InvariantCulture)));
            if (bytes.LongLength != artifact.bytes || hash != artifact.sha256) throw new InvalidDataException("Native session artifact changed: " + artifact.kind);
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        internal static string Fact(string json, string field) => FlowJsonSchema.Property(FlowJsonCodec.ParseObject(json), field)?.Value;
        internal static Driver Receipt(FlowStepRecord record) => JsonUtility.FromJson<Driver>(record.checkpointJson);
        internal static void Passed(Evidence evidence)
        {
            Assert.That(evidence.Result.Status, Is.EqualTo("Succeeded"));
            Assert.That(evidence.State.status, Is.EqualTo("Succeeded"));
            Assert.That(evidence.Records.All(item => item.outcome == FlowStepStatus.Succeeded), Is.True);
        }
        internal static void VerifyDriver(Evidence evidence, string driver)
        {
            foreach (var record in evidence.Records)
            { var receipt = Receipt(record); Assert.That(receipt.driver, Is.EqualTo(driver));
                if (driver == "uitoolkit-synthetic") { Assert.That(receipt.pairObserved, Is.True); Assert.That(receipt.sequenceUnverified, Is.False); }
                else Assert.That(receipt.readbackVerified, Is.True); }
        }
        internal static void VerifyOwnedRelease(Evidence evidence, EditorWindow original)
        {
            Assert.That(original != null && original.rootVisualElement.panel != null, Is.True, "Borrowed Host must remain open.");
            var fixture = evidence.Fixture;
            Assert.That(fixture.activationId, Is.Not.Empty); Assert.That(fixture.cleanupOutcome, Is.EqualTo("Verified"));
            Assert.That(fixture.unverifiedResourceIds, Is.Empty);
            Assert.That(fixture.effects.All(item => item.terminal && item.verified && item.state == "Observed"), Is.True);
            Assert.That(fixture.effects.Select(item => item.ticketId).Distinct().Count(), Is.EqualTo(fixture.effects.Length));
            foreach (var resource in fixture.resources)
            { Assert.That(resource.terminal && resource.verified, Is.True); Assert.That(resource.errorCode, Is.Empty); }
            var host = fixture.resources.Single(item => item.kind == "Host"); var session = fixture.resources.Single(item => item.kind == "UiSession");
            Assert.That(Fact(host.ownedFactsJson, "owned"), Is.EqualTo("false"));
            Assert.That(Fact(host.ownedFactsJson, "detached"), Is.EqualTo("true"));
            Assert.That(Fact(session.ownedFactsJson, "bound"), Is.EqualTo("false"));
            Assert.That(Fact(session.ownedFactsJson, "disposed"), Is.EqualTo("true"));
            Assert.That(Fact(session.ownedFactsJson, "sessionLease"), Is.Not.Empty);
            if (fixture.effects.Any(item => item.operation == "EventSetUp"))
            {
                Assert.That(fixture.effects.Count(item => item.operation == "EventSetUp"), Is.EqualTo(1));
                Assert.That(fixture.effects.Count(item => item.operation == "EventTearDown"), Is.EqualTo(1));
                Assert.That(Fact(session.ownedFactsJson, "eventSetUp"), Is.EqualTo("true"));
                Assert.That(Fact(session.ownedFactsJson, "eventTornDown"), Is.EqualTo("true"));
            }
        }
        internal static async Task VerifyMissingDisplayedMenu(EditorWindow window, string action)
        {
            LogAssert.Expect(LogType.Error, new Regex(@"\[Flow\s*\][\s\S]*STEP_TIMEOUT"));
            var result = await Run(window, Options(), 1, Action(action, ("item", "DoesNotExist"), ("kind", action.Contains("popup") ? "popup" : "context"), ("timeout", "100ms")));
            Assert.That(result.Result.Status, Is.EqualTo("Failed"));
            Assert.That(result.State.status, Is.EqualTo("Failed"));
            Assert.That(result.Records.Single().outcome, Is.EqualTo(FlowStepStatus.TimedOut));
            Assert.That(result.Records.Single().error.code, Is.EqualTo("STEP_TIMEOUT"));
            Assert.That(Receipt(result.Records.Single()).mutationUnverified, Is.False);
        }
        internal static async Task VerifyUnboundMenu()
        {
            var codec = new FlowYamlCodec();
            string arguments = codec.SerializeJsonCompatible(new Dictionary<string, object> { ["contract"] = "upilot.flow.ui-action/1",
                ["actionKey"] = "flow.ui.action/menu_item", ["displayName"] = "Unbound menu", ["parameters"] = new Dictionary<string, string> { ["item"] = "X", ["kind"] = "context" } });
            string json = codec.SerializeJsonCompatible(new Dictionary<string, object> {
                ["format"] = "upilot.flow", ["schemaVersion"] = 2, ["name"] = "Unbound menu ownership",
                ["budget"] = new Dictionary<string, object> { ["totalMs"] = 60000 },
                ["caseDefinitions"] = new[] { new Dictionary<string, object> { ["caseId"] = "unbound", ["normal"] = new Dictionary<string, object> {
                    ["kind"] = "Action", ["nodeId"] = "menu", ["stepId"] = "upilot.flow.ui.menu_item", ["arguments"] = arguments,
                    ["timeoutMs"] = 2000, ["cleanupTimeoutMs"] = 2000 }, ["finally"] = new Dictionary<string, object> {
                    ["kind"] = "Sequence", ["nodeId"] = "finally", ["children"] = Array.Empty<object>() } } },
                ["selection"] = new[] { new Dictionary<string, object> { ["selectionId"] = "row", ["caseId"] = "unbound", ["inputs"] = new Dictionary<string, object>() } } });
            var preview = FlowJsonCodec.ParseObject(FlowExecutionService.ValidateFlowJson(json));
            Assert.That(FlowJsonSchema.Property(preview, "ok").Value, Is.EqualTo("true"));
            string operation = "unbound-menu-" + Guid.NewGuid().ToString("N");
            LogAssert.Expect(LogType.Exception, new Regex(@"\[Flow\s*\][\s\S]*Expected JSON object"));
            var watch = Stopwatch.StartNew(); State state = null; string run = null; Exception first = null;
            try
            {
                state = JsonUtility.FromJson<State>(FlowExecutionService.StartFlowJson(operation, json,
                    FlowJsonSchema.Property(preview, "planHash").Value, FlowJsonSchema.Property(preview, "hashFormat").Value));
                Assert.That(state.started, Is.True, state.error + ":" + state.detail); run = state.suiteRunId;
                while (!state.terminal)
                {
                    Assert.That(watch.Elapsed.TotalSeconds, Is.LessThan(60), "Original unbound-plan observation expired: " + run + "/" + operation);
                    await Task.Yield(); state = JsonUtility.FromJson<State>(FlowExecutionService.FlowStateJson(run, operation));
                }
                Assert.That(!state.cleanupPending && !state.workerPending, Is.True);
                Assert.That(state.status, Is.EqualTo("Failed")); Assert.That(state.domain.caseRuns.Single().startCommitted, Is.True);
                string project = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
                var artifact = state.domain.caseRuns.Single().artifacts.Single(item => item.kind == "executionCheckpoint");
                string checkpoint = await Task.Run(() => ReadVerified(project, artifact));
                var parent = JsonUtility.FromJson<FlowSuiteCheckpointV2>(checkpoint);
                Assert.That(parent.activeChild.resourceReceipts, Is.Empty);
                Assert.That(parent.fixtureGroups, Is.Empty);
                Assert.That(parent.activeChild.header.steps.Single().error.code, Is.EqualTo("STEP_EXECUTE_EXCEPTION"));
                Assert.That(parent.activeChild.header.steps.Single().error.diagnostic, Does.Contain("Expected JSON object."));
            }
            catch (Exception error) { first = error; throw; }
            finally
            {
                if (run != null && state?.terminal != true)
                {
                    try
                    {
                        FlowExecutionService.CancelFlowJson(run, operation);
                        while (state?.terminal != true && watch.Elapsed.TotalSeconds < 75)
                        { await Task.Yield(); state = JsonUtility.FromJson<State>(FlowExecutionService.FlowStateJson(run, operation)); }
                        if (state?.terminal != true) throw new InvalidOperationException("Unbound original work remains unverified: " + run + "/" + operation);
                    }
                    catch (Exception cleanupError) { if (first == null) throw; UnityEngine.Debug.LogException(cleanupError); }
                }
            }
        }
    }
}
