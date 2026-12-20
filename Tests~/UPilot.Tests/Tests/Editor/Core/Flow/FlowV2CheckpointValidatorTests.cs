using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    // Authored offline only. Fixtures use the production compiler, reducer, mapper and predicate evaluator;
    // none creates/executes a Step, performs IO, issues a clock/receipt, or grants Restore permission.
    public sealed class FlowV2CheckpointValidatorTests
    {
        private const string Revision = "11111111-2222-3333-4444-555555555555";
        private const string OtherRevision = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
        private const long SuiteStart = 10000000;
        private const string True = "{\"op\":\"eq\",\"left\":{\"literal\":true},\"right\":{\"literal\":true}}";
        private const string False = "{\"op\":\"eq\",\"left\":{\"literal\":true},\"right\":{\"literal\":false}}";
        private static string Seq(string id, params string[] children) => "{\"kind\":\"Sequence\",\"nodeId\":\"" + id + "\",\"children\":[" + string.Join(",", children) + "]}";
        private static string Action(string id) => "{\"kind\":\"Action\",\"nodeId\":\"" + id + "\",\"stepId\":\"step\",\"arguments\":{}}";
        private static string If(string id, string predicate, string yes, string no = null) => "{\"kind\":\"If\",\"nodeId\":\"" + id
            + "\",\"predicate\":" + predicate + ",\"then\":" + yes + (no == null ? "" : ",\"else\":" + no) + "}";
        private static string Loop(string id, string body, string probe = null, int max = 3, string predicate = null) => "{\"kind\":\"BoundedLoop\",\"nodeId\":\"" + id
            + "\",\"maxIterations\":" + max + ",\"predicate\":" + (predicate ?? True) + ",\"body\":" + body + (probe == null ? "" : ",\"probe\":" + probe) + "}";
        private static string OutputPredicate => "{\"op\":\"eq\",\"left\":{\"literal\":true},\"right\":{\"output\":{\"nodeId\":\"producer\",\"scope\":\"currentCase\",\"path\":\"/exists\"}}}";

        private sealed class CompileHost : IFlowPlanValidationHost
        {
            public IEnumerable<FlowDiagnostic> ValidateArguments(FlowStepPlan p, int i, FlowStepDescriptor d, Func<IFlowStep> create) => Array.Empty<FlowDiagnostic>();
            public IEnumerable<FlowDiagnostic> ValidateLogPolicy(FlowLogRule[] rules) => Array.Empty<FlowDiagnostic>();
            public void ReportValidationException(Exception error, string node, int index) => Assert.Fail(error.ToString());
        }

        private sealed class OutputResolver : IFlowPredicateOutputResolver
        {
            private readonly Fixture _fixture;
            private readonly bool _missing;
            public OutputResolver(Fixture fixture, bool missing = false) { _fixture = fixture; _missing = missing; }
            public FlowPredicateOutputLookup Resolve(FlowPredicateOutputQuery query)
            {
                if (_missing) return new FlowPredicateOutputLookup(FlowPredicateOutputStatus.Missing);
                var hits = _fixture.Envelope.activeChild.occurrences.Where(o => o.nodeId == query.ProducerNodeId).ToArray();
                if (hits.Length != 1) return new FlowPredicateOutputLookup(FlowPredicateOutputStatus.Unverified);
                var occurrence = hits[0]; var record = _fixture.Envelope.activeChild.header.steps[occurrence.recordIndex];
                var status = record.outcome == FlowStepStatus.Succeeded ? FlowPredicateProducerOutcome.Succeeded
                    : record.outcome == FlowStepStatus.SucceededWithWarnings ? FlowPredicateProducerOutcome.SucceededWithWarnings : FlowPredicateProducerOutcome.Failed;
                return new FlowPredicateOutputLookup(FlowPredicateOutputStatus.Available,
                    new FlowPredicateOutputOccurrence(query.PlanHash, query.Scope, occurrence.nodeId, record.typeIdentity,
                        occurrence.implementationRevision, occurrence.occurrenceId, status, record.outputsCommitted,
                        record.cleanupState == "Verified" || record.cleanupState == "NotRequired", record.outputsJson, record.outputsSha256));
            }
        }

        private sealed class Fixture
        {
            public readonly FlowPlan Plan;
            public readonly FlowControlReducer Reducer;
            public readonly FlowSuiteCheckpointV2 Envelope;
            public FlowControlState Control;
            public FlowControlReduction Last;
            public int FactoryCalls;
            private readonly Dictionary<string, FlowAction> _actions = new(StringComparer.Ordinal);
            private readonly string _prefix;

            public Fixture(string normal = null, string final = null, string childId = "child", int selections = 1, long childOffset = 100, bool phased = false)
            {
                var registry = new FlowStepRegistry(new[] { new FlowStepRegistrationCandidate("step", new FlowStepDescriptor {
                    stepId = "step", typeIdentity = "Fixture.OriginalStep, Original.Assembly", implementationRevision = Revision,
                    timeoutSeconds = 1, pollIntervalSeconds = 0.01,
                }, true, () => { FactoryCalls++; throw new InvalidOperationException("Checkpoint fixtures must never create business Steps."); },
                    () => new FlowStepMetadata { argumentEncoding = "json", argumentSchema = "{}", readOnly = true,
                        outputSchema = "{\"type\":\"object\",\"properties\":{\"exists\":{\"type\":\"boolean\"}},\"required\":[\"exists\"],\"additionalProperties\":false}" }, phased ? 1 : 0) }, error => Assert.Fail(error.ToString()));
                string rows = string.Join(",", Enumerable.Range(0, selections).Select(i => "{\"selectionId\":\"row" + i + "\",\"caseId\":\"case\",\"inputs\":{}}"));
                string request = "{\"format\":\"upilot.flow\",\"schemaVersion\":2,\"name\":\"checkpoint\",\"budget\":{\"totalMs\":1000000},\"caseDefinitions\":[{\"caseId\":\"case\",\"normal\":"
                    + (normal ?? Action("first")) + ",\"finally\":" + (final ?? Seq("finally")) + "}],\"selection\":[" + rows + "]}";
                var compiled = new FlowPlanCompiler(registry, new CompileHost()).Compile(new FlowPlanRequest(request));
                Assert.That(compiled.Ok, Is.True, string.Join(";", compiled.Diagnostics.Select(d => d.Code + ":" + d.Message)));
                Plan = compiled.Plan; Reducer = new FlowControlReducer(Plan); _prefix = childId + "/case/";
                Index(Plan.Cases[0].Normal); Index(Plan.Cases[0].Finally);
                long started = SuiteStart + childOffset;
                long deadline = Math.Min(SuiteStart + Plan.TotalBudgetMs - FlowPlanCompiler.SuiteReportMs, started + Plan.Suite.Selection[0].WorstCaseMs);
                var receipts = Plan.Suite.Selection.Select((row, i) => new FlowStepSuiteCaseResult {
                    caseId = row.CaseId, rowId = row.SelectionId, caseInstanceId = i == 0 ? "case-activation" : "case-activation-" + i,
                    runId = i == 0 ? childId : childId + "-reserved-" + i, status = i == 0 ? "Running" : "NotRun",
                    originalStatus = i == 0 ? "Running" : "NotRun", startIntent = i == 0, startCommitted = i == 0,
                    startedAtUtcMs = i == 0 ? started : 0, deadlineUtcMs = i == 0 ? deadline : 0,
                }).ToArray();
                var header = new FlowStepRun {
                    version = 2, runId = childId, operationId = "operation", serviceLifecycleId = "service-lifetime", editorIdentity = "editor",
                    planHash = Plan.PlanHash, plan = null, startedAtUtcMs = started, caseDeadlineUtcMs = deadline,
                    stage = "Executing", status = "Running", cursor = 0,
                };
                Envelope = new FlowSuiteCheckpointV2 {
                    storageFormatVersion = 2, revision = 400, commitId = "storage-commit",
                    phaseProtocolVersion = phased ? 1 : 0,
                    pause = phased ? new FlowPauseCheckpoint { mode = "Running", grantId = "", grantedOccurrenceId = "",
                        commands = Array.Empty<FlowControlCommandCheckpoint>() } : null,
                    suite = new FlowStepSuiteRun {
                        version = 2, suiteRunId = "suite", operationId = header.operationId, serviceLifecycleId = header.serviceLifecycleId,
                        editorIdentity = header.editorIdentity, planHash = Plan.PlanHash, plan = null, budgetPolicyVersion = 1,
                        acceptanceSnapshot = null, acceptanceSnapshotContractVersion = 0, caseRuns = receipts, cursor = 0,
                        startedAtUtcMs = SuiteStart, deadlineUtcMs = SuiteStart + Plan.TotalBudgetMs,
                        stage = "ExecutingCase", storageCommitId = "storage-commit", childInitializationCompleted = true,
                    },
                    acceptedPlan = new FlowAcceptedPlanCheckpoint { canonicalJson = Plan.CanonicalJson, hashFormat = Plan.HashFormat,
                        sha256 = Plan.PlanHash, sourceJson = Plan.SourceJson, sourceMapJson = Plan.SourceMapJson },
                    activeChild = new FlowRunCheckpointV2 {
                        storageFormatVersion = 2, parentSuiteRunId = "suite", parentRevision = 400, commitId = "storage-commit",
                        planHash = Plan.PlanHash, identityPrefix = _prefix, header = header,
                        occurrences = Array.Empty<FlowOccurrenceCheckpoint>(), predicateDecisions = Array.Empty<FlowPredicateDecisionCheckpoint>(),
                        actionRuntime = phased ? Array.Empty<FlowActionRuntimeCheckpoint>() : null,
                        phaseReceipts = phased ? Array.Empty<FlowPhaseCheckpoint>() : null,
                        resourceReceipts = phased ? Array.Empty<FlowResourceCheckpoint>() : null,
                    },
                };
                Control = new FlowControlState(Plan.PlanHash, childId, "row0", "case", "case-activation");
                Next();
            }

            private void Index(FlowNode node)
            {
                if (node is FlowAction action) _actions.Add(node.NodeId, action);
                else if (node is FlowSequence seq) foreach (var child in seq.Children) Index(child);
                else if (node is FlowIf condition) { Index(condition.Then); if (condition.Else != null) Index(condition.Else); }
                else if (node is FlowBoundedLoop loop) { if (loop.Probe != null) Index(loop.Probe); Index(loop.Body); }
            }
            private static FlowLoopCoordinateCheckpoint[] Loops(FlowControlRequest request) => request.LoopAncestry
                .Select(l => new FlowLoopCoordinateCheckpoint { nodeId = l.NodeId, activationId = l.ActivationId, iteration = l.Iteration }).ToArray();
            private static FlowPredicateScopeCheckpoint Scope(FlowPredicateScope scope) => new() {
                runId = scope.RunId, selectionId = scope.SelectionId, caseId = scope.CaseId, caseActivationId = scope.CaseActivationId,
                loopDefinitionId = scope.LoopDefinitionId, loopActivationId = scope.LoopActivationId, iteration = scope.Iteration,
            };
            private void SaveControl() => Envelope.activeChild.control = FlowControlStorageMapper.ToCheckpoint(Plan, Control);
            private void Next(FlowControlActionCompletion completion = null, FlowControlPredicateEvidence predicate = null)
            {
                var tokens = Enumerable.Range(0, FlowPlanCompiler.MaxTransitionsPerTick).Select(i =>
                    new FlowControlIdentityToken(Control.NextOrdinal + i, _prefix + (Control.NextOrdinal + i).ToString(CultureInfo.InvariantCulture)));
                Last = Reducer.Reduce(Control, new FlowControlFacts(Control.Revision, tokens, completion, predicate)); Control = Last.State;
                Assert.That(Last.Effect, Is.Not.EqualTo(FlowControlEffectKind.Blocked), Last.ErrorCode);
                if (Last.Effect == FlowControlEffectKind.Action)
                {
                    var request = Last.Request; var action = _actions[request.NodeId]; var header = Envelope.activeChild.header;
                    int index = header.steps.Count;
                    header.steps.Add(new FlowStepRecord { instanceId = request.Id, typeIdentity = action.TypeIdentity, stage = "Pending",
                        outcome = FlowStepStatus.Running, cleanupState = "NotStarted", inputsFrozen = true,
                        boundInputsJson = "{}", boundInputsSha256 = FlowCanonicalJson.Hash("{}"),
                        boundInputSourcesJson = "{}", boundInputSourcesSha256 = FlowCanonicalJson.Hash("{}") });
                    header.cursor = index;
                    if (Envelope.phaseProtocolVersion == 1)
                    {
                        header.steps[index].admissionStartedAtUtcMs = header.startedAtUtcMs + 1;
                        Envelope.activeChild.actionRuntime = Envelope.activeChild.actionRuntime.Concat(new[] {
                            new FlowActionRuntimeCheckpoint { recordIndex = index, occurrenceId = request.Id } }).ToArray();
                    }
                    Envelope.activeChild.occurrences = Envelope.activeChild.occurrences.Concat(new[] { new FlowOccurrenceCheckpoint {
                        recordIndex = index, occurrenceId = request.Id, nodeId = request.NodeId, parentActivationId = request.ParentActivationId,
                        phase = request.Phase.ToString(), implementationRevision = action.ImplementationRevision, loopAncestry = Loops(request),
                    } }).ToArray();
                }
                SaveControl();
            }
            public void CompleteCurrent(string outputs = "{\"exists\":true}")
            {
                Assert.That(Last.Effect, Is.EqualTo(FlowControlEffectKind.Action)); var request = Last.Request;
                var header = Envelope.activeChild.header; var record = header.steps[header.cursor];
                record.startedAtUtcMs = header.startedAtUtcMs + 1000 + header.cursor * 20;
                record.cleanupStartedAtUtcMs = record.startedAtUtcMs + 1; record.finishedAtUtcMs = record.startedAtUtcMs + 2;
                record.stage = "Completed"; record.outcome = FlowStepStatus.Succeeded; record.cleanupState = "Verified";
                record.outputsJson = outputs; record.outputsSha256 = FlowCanonicalJson.Hash(outputs); record.outputsCommitted = true;
                header.cursor = header.steps.Count;
                Next(new FlowControlActionCompletion(request.Id, FlowStepStatus.Succeeded, true, true, true));
                Assert.That(Last.Effect, Is.EqualTo(FlowControlEffectKind.Commit)); Next();
            }
            public FlowPredicateResult Decide(bool missingOutput = false)
            {
                Assert.That(Last.Effect, Is.EqualTo(FlowControlEffectKind.Predicate)); var request = Last.Request; long requested = Control.Revision;
                var result = new FlowPredicateEvaluator().Evaluate(Plan, request.NodeId, request.Scope, new OutputResolver(this, missingOutput));
                var evidence = new FlowControlPredicateEvidence(request.Id, request.NodeId, request.Scope, result);
                Next(predicate: evidence); long accepted = Control.Revision;
                Assert.That(Last.Effect, Is.EqualTo(FlowControlEffectKind.Commit));
                var decision = new FlowPredicateDecisionCheckpoint {
                    requestId = request.Id, nodeId = request.NodeId, frameActivationId = request.FrameActivationId,
                    parentActivationId = request.ParentActivationId, phase = request.Phase.ToString(), loopAncestry = Loops(request),
                    requestControlRevision = requested, acceptedControlRevision = accepted, known = result.Ok, value = result.Value ?? false,
                    errorCode = result.ErrorCode ?? "", errorMessage = result.ErrorMessage ?? "", diagnostic = "",
                    operands = result.Operands.Select(o => new FlowPredicateOperandCheckpoint { kind = o.Kind, reference = o.Reference,
                        jsonPointer = o.JsonPointer, occurrenceId = o.OccurrenceId, valueJson = o.ValueJson, sourceSha256 = o.SourceSha256,
                        scope = Scope(o.Scope) }).ToArray(),
                };
                Envelope.activeChild.predicateDecisions = Envelope.activeChild.predicateDecisions.Concat(new[] { decision }).ToArray();
                Next(); return result;
            }
            public void FreezeFinally()
            {
                Assert.That(Last.Effect, Is.EqualTo(FlowControlEffectKind.Action)); Assert.That(Last.Request.Phase, Is.EqualTo(FlowControlPhase.Finally));
                var header = Envelope.activeChild.header; var record = header.steps[header.cursor]; var action = _actions[Last.Request.NodeId];
                record.startedAtUtcMs = header.startedAtUtcMs + 10; record.cleanupStartedAtUtcMs = header.startedAtUtcMs + 20;
                record.finishedAtUtcMs = header.startedAtUtcMs + 30; record.stage = "Completed"; record.outcome = FlowStepStatus.Failed;
                record.cleanupState = "SkippedByFinallyFailure"; record.error = new FlowStepError { code = "controlled", message = "controlled first Finally failure" };
                header.terminal = true; header.status = "Failed"; header.stage = "Completed"; header.finishedAtUtcMs = record.finishedAtUtcMs;
                header.finallyFailureAtUtcMs = record.finishedAtUtcMs;
                header.finallyCleanupDeadlineUtcMs = Math.Min(header.caseDeadlineUtcMs, record.cleanupStartedAtUtcMs + action.CleanupTimeoutMs);
                if (Envelope.phaseProtocolVersion == 1)
                    header.finalizationDeadlineUtcMs = Math.Min(header.caseDeadlineUtcMs,
                        checked(Math.Max(header.finallyFailureAtUtcMs, header.finallyCleanupDeadlineUtcMs) + 5000));
                Last = Reducer.Reduce(Control, new FlowControlFacts(Control.Revision, paused: true,
                    hardFinallyFailureOccurrenceId: record.instanceId), 0); Control = Last.State;
                Assert.That(Last.Effect, Is.EqualTo(FlowControlEffectKind.Abandoned)); SaveControl();
            }
        }

        private static FlowSuiteCheckpointV2 Copy(FlowSuiteCheckpointV2 value) => FlowDtoGraph.Copy(value, FlowPersistenceDtoPolicy.Instance);
        private static FlowCheckpointValidationResult Valid(FlowSuiteCheckpointV2 checkpoint)
        {
            var result = FlowV2CheckpointValidator.ValidateSuite(checkpoint);
            Assert.That(result.StructurallyValid, Is.True, string.Join(";", result.Diagnostics.Select(d => d.Code + ":" + d.Message)));
            return result;
        }
        private static FlowCheckpointValidationResult Invalid(FlowSuiteCheckpointV2 checkpoint, string code = null)
        {
            var result = FlowV2CheckpointValidator.ValidateSuite(checkpoint);
            Assert.That(result.StructurallyValid, Is.False); Assert.That(result.Diagnostics.Any(), Is.True);
            if (code != null) Assert.That(result.Diagnostics.Any(d => d.Code == code), Is.True,
                string.Join(";", result.Diagnostics.Select(d => d.Code + ":" + d.Message)));
            return result;
        }

        private static FlowV2CheckpointValidator.VerifiedPlanContext VerifiedContext(FlowSuiteCheckpointV2 checkpoint)
        {
            var artifact = checkpoint.acceptedPlan;
            var decoded = new FlowCompiledPlanReader().Read(artifact.canonicalJson, artifact.hashFormat,
                artifact.sha256, artifact.sourceJson, artifact.sourceMapJson);
            Assert.That(decoded.Ok, Is.True, string.Join(";", decoded.Diagnostics.Select(d => d.Code)));
            return new FlowV2CheckpointValidator.VerifiedPlanContext(decoded.Plan, artifact);
        }

        [Test]
        public void OwnedTransactionRetainsValidationAndExactDetachedPreparedBytes()
        {
            var fixture = new Fixture(Seq("normal"), Action("restore")); fixture.FreezeFinally();
            var frozen = Copy(fixture.Envelope);
            var context = VerifiedContext(frozen);
            Assert.That(FlowV2CheckpointValidator.ValidateOwnedSuite(frozen, context).StructurallyValid, Is.True);
            var codec = new FlowV2PersistenceCodec();
            string expected = codec.SerializeSuiteCheckpoint(frozen, false);
            Assert.That(codec.SerializeOwnedSuiteCheckpoint(frozen, false), Is.EqualTo(expected));
            var store = new FlowCheckpointFileStore(System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "upilot-owned-prepare-" + Guid.NewGuid().ToString("N"), "checkpoint.json"));
            var prepared = store.PrepareOwned(frozen, () => { }); // Prepare performs no file IO.
            Assert.That(prepared.GetBytes(), Is.EqualTo(store.Prepare(frozen, () => { }).GetBytes()));
            frozen.acceptedPlan.sha256 = "changed";
            Assert.That(FlowV2CheckpointValidator.ValidateOwnedSuite(frozen, context).StructurallyValid, Is.False);
            Assert.That(System.Text.Encoding.UTF8.GetString(prepared.GetBytes()), Is.EqualTo(expected),
                "Later owner mutation must not alias the frozen prepared bytes.");
        }

        [Test]
        public void OwnedTransactionStillRejectsOversizedGraphsAndInvalidSchema()
        {
            var fixture = new Fixture(Seq("normal"), Action("restore")); fixture.FreezeFinally();
            var frozen = Copy(fixture.Envelope); var context = VerifiedContext(frozen);
            frozen.suite.caseRuns = new FlowStepSuiteCaseResult[65537];
            var result = FlowV2CheckpointValidator.ValidateOwnedSuite(frozen, context);
            Assert.That(result.StructurallyValid, Is.False);
            Assert.That(result.Exception.Message, Is.EqualTo("SUITE_STORE_COLLECTION_LIMIT"));
            Assert.Throws<System.IO.InvalidDataException>(() => new FlowV2PersistenceCodec().SerializeOwnedSuiteCheckpoint(frozen, false));
            frozen = Copy(fixture.Envelope); frozen.storageFormatVersion = 999;
            var ownedError = Assert.Throws<FormatException>(() => new FlowV2PersistenceCodec().SerializeOwnedSuiteCheckpoint(frozen, false));
            var publicError = Assert.Throws<FormatException>(() => new FlowV2PersistenceCodec().SerializeSuiteCheckpoint(frozen, false));
            Assert.That(ownedError.Message, Is.EqualTo(publicError.Message));
        }

        [Test]
        public async System.Threading.Tasks.Task OwnedTransactionMeasuresEquivalentPreparationWithoutUnityWork()
        {
            // CPU-only comparison on a detached representative multi-selection graph. No
            // production checkpoint, Unity API, execution callback or timing threshold.
            string measurement = await System.Threading.Tasks.Task.Run(() => {
                var fixture = new Fixture(Seq("normal"), Action("restore"), selections: 5);
                fixture.FreezeFinally();
                var frozen = Copy(fixture.Envelope); var context = VerifiedContext(frozen);
                var codec = new FlowV2PersistenceCodec();
                string expected = codec.SerializeSuiteCheckpoint(frozen, false);
                var watch = new System.Diagnostics.Stopwatch();
                long copiedTicks = 0, ownedTicks = 0;
                for (int i = 0; i < 12; i++)
                {
                    watch.Restart();
                    var copyValid = FlowV2CheckpointValidator.ValidateSuite(frozen, context);
                    string copied = codec.SerializeSuiteCheckpoint(frozen, false);
                    watch.Stop(); if (i >= 2) copiedTicks += watch.ElapsedTicks;
                    watch.Restart();
                    var ownedValid = FlowV2CheckpointValidator.ValidateOwnedSuite(frozen, context);
                    string owned = codec.SerializeOwnedSuiteCheckpoint(frozen, false);
                    watch.Stop(); if (i >= 2) ownedTicks += watch.ElapsedTicks;
                    Assert.That(copyValid.StructurallyValid, Is.True);
                    Assert.That(ownedValid.StructurallyValid, Is.True);
                    Assert.That(owned, Is.EqualTo(expected).And.EqualTo(copied));
                }
                return "checkpoint preparation comparison: iterations=10 chars=" + expected.Length
                    + " copiedMs=" + copiedTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency
                    + " ownedMs=" + ownedTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            });
            TestContext.WriteLine(measurement);
        }













































        [Test]
        public void HardFinallyRetainsOriginalCleanupBudgetAndSkipsOrdinaryEvidenceBudget()
        {
            var fixture = new Fixture(Seq("normal"), Action("restore")); fixture.FreezeFinally();
            var child = fixture.Envelope.activeChild; long deadline = child.header.finallyCleanupDeadlineUtcMs;
            Valid(fixture.Envelope);
            var renewed = Copy(fixture.Envelope); renewed.activeChild.header.finallyCleanupDeadlineUtcMs = deadline + 1;
            Invalid(renewed, "FLOW_CHECKPOINT_FINALLY_BUDGET");
            var ordinaryEvidence = Copy(fixture.Envelope);
            ordinaryEvidence.activeChild.header.finalizationDeadlineUtcMs = child.header.finallyFailureAtUtcMs + FlowPlanCompiler.EvidenceMs;
            Invalid(ordinaryEvidence, "FLOW_CHECKPOINT_FINALLY_BUDGET");
            Assert.That(child.control.phase, Is.EqualTo("Abandoned")); Assert.That(child.control.pendingOccurrenceId, Is.Empty);
        }





        private static Fixture OutputDecisionFixture(bool missing)
        {
            var fixture = new Fixture(Seq("normal", Action("producer"), If("condition", OutputPredicate, Action("chosen"))), Action("restore"));
            fixture.CompleteCurrent(); var evaluated = fixture.Decide(missing);
            Assert.That(evaluated.Ok, Is.EqualTo(!missing)); return fixture;
        }















        private static void RenameRetainedActionCoordinates(FlowSuiteCheckpointV2 checkpoint, IReadOnlyDictionary<string, string> replacements)
        {
            string Rename(string value) => !string.IsNullOrEmpty(value) && replacements.TryGetValue(value, out var replacement) ? replacement : value;
            var child = checkpoint.activeChild;
            Assert.That(child.control.abandonments, Is.Empty);
            Assert.That(child.predicateDecisions, Is.Empty);
            foreach (var frame in child.control.frames)
            {
                frame.activationId = Rename(frame.activationId); frame.parentActivationId = Rename(frame.parentActivationId);
            }
            child.control.pendingOccurrenceId = Rename(child.control.pendingOccurrenceId);
            foreach (var record in child.header.steps) record.instanceId = Rename(record.instanceId);
            foreach (var occurrence in child.occurrences)
            {
                occurrence.occurrenceId = Rename(occurrence.occurrenceId);
                occurrence.parentActivationId = Rename(occurrence.parentActivationId);
                foreach (var loop in occurrence.loopAncestry) loop.activationId = Rename(loop.activationId);
            }
            child.control.nextOrdinal = 13;
        }



















        private static Fixture PhasedFixture()
        {
            var fixture = new Fixture(phased: true); var child = fixture.Envelope.activeChild;
            var record = child.header.steps[0]; record.stage = "Executing"; record.startedAtUtcMs = record.admissionStartedAtUtcMs;
            child.actionRuntime[0].executeDispatched = true; child.actionRuntime[0].executeObserved = true; child.actionRuntime[0].observationRevision = 1;
            var action = (FlowAction)fixture.Plan.Cases[0].Normal;
            long deadline = Math.Min(child.header.caseDeadlineUtcMs, record.admissionStartedAtUtcMs + action.TimeoutMs);
            child.phaseReceipts = new[] {
                new FlowPhaseCheckpoint { recordIndex = 0, occurrenceId = record.instanceId, ordinal = 0,
                    ticketId = record.instanceId + "/phase/0", phaseKey = "first", purpose = "Business", operation = "fixture.first",
                    payloadJson = "{}", predecessorTicketId = "", state = "Observed", deadlineUtcMs = deadline },
                new FlowPhaseCheckpoint { recordIndex = 0, occurrenceId = record.instanceId, ordinal = 1,
                    ticketId = record.instanceId + "/phase/1", phaseKey = "next", purpose = "Business", operation = "fixture.next",
                    payloadJson = "{}", predecessorTicketId = record.instanceId + "/phase/0", state = "IntentCommitted", deadlineUtcMs = deadline },
            };
            Valid(fixture.Envelope); return fixture;
        }









        [Test]
        public async Task ConsolePolicyLargerThanCompiledPlanRetainsAllEvidenceAndExactCaptureIdentity()
        {
            try { await Task.Run(() => {
            var fixture = PhasedFixture();
            var child = fixture.Envelope.activeChild;
            child.header.captureSessionId = "original-capture";
            child.header.captureStartSequence = 0;
            child.header.captureEndSequence = 1;
            child.header.reportCommitJson = "{}";
            child.header.logSummary = new FlowReportLogSummary {
                sessionId = "original-capture", fromSequenceInclusive = 0, toSequenceExclusive = 1
            };
            string evidence = new string('x', FlowCompiledPlanReader.MaxCompiledBytes + 4096);
            child.consolePolicyJson = "{\"version\":1,\"runId\":\"child\",\"sessionId\":\"original-capture\","
                + "\"fromSequenceInclusive\":0,\"toSequenceExclusive\":1,\"policy\":{\"record\":\"" + evidence + "\"}}";
            Valid(fixture.Envelope);
            var codec = new FlowV2PersistenceCodec();
            var copy = codec.DeserializeSuiteCheckpoint(codec.SerializeSuiteCheckpoint(fixture.Envelope, false));
            Assert.That(copy.activeChild.consolePolicyJson, Is.EqualTo(child.consolePolicyJson));
            Valid(copy);
            copy.activeChild.header.logSummary.sessionId = "another-capture";
            Invalid(copy, "FLOW_CHECKPOINT_RUNTIME_INVALID");
            child.phaseReceipts[0].payloadJson = "{\"large\":\"" + evidence + "\"}";
            Invalid(fixture.Envelope, "FLOW_CHECKPOINT_RUNTIME_INVALID");
            }); }
            catch (OperationCanceledException error) { Assert.Fail("Unexpected test cancellation: " + error); }
        }

        private static FlowResourceCheckpoint Resource(Fixture fixture, string kind = "Snapshot", bool caseOwned = false)
        {
            var child = fixture.Envelope.activeChild; var record = child.header.steps[0];
            var resource = new FlowResourceCheckpoint { recordIndex = caseOwned ? -1 : 0,
                instanceId = record.instanceId, resourceId = (caseOwned ? child.header.runId : record.instanceId) + "/resource/" + kind + "/original",
                kind = kind, operation = "Acquire", state = "Observed", ticketId = "original-resource-ticket",
                ownedFactsJson = "{}", payloadJson = "{}", errorCode = "", deadlineUtcMs = child.header.caseDeadlineUtcMs };
            child.resourceReceipts = new[] { resource }; return resource;
        }








    }
}
