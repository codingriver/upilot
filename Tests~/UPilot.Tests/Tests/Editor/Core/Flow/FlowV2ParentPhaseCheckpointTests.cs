using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    // Authored offline. Accepted artifacts come from the production compiler and reader.
    // Receipt/time values below are test facts, never original owner receipts or authenticated history.
    // No file IO, Unity APIs, clock reads, Step factory, execution or Restore callback is used.
    public sealed class FlowV2ParentPhaseCheckpointTests
    {
        private const string Revision = "11111111-2222-3333-4444-555555555555";
        private const long SuiteStart = 10000000;
        private static readonly string[] GlobalUnsupported = {
            "FLOW_CHECKPOINT_RAW_JSON_UNVERIFIED", "FLOW_CHECKPOINT_OWNER_FENCES_UNVERIFIED",
            "FLOW_CHECKPOINT_RUNTIME_ADMISSION_UNVERIFIED", "FLOW_CHECKPOINT_HISTORY_TRACE_UNVERIFIED",
            "FLOW_CHECKPOINT_PERSISTENCE_CAPACITY_UNVERIFIED", "FLOW_CHECKPOINT_SESSION_NATIVE_RECEIPTS_UNSUPPORTED",
        };

        private sealed class CompileHost : IFlowPlanValidationHost
        {
            public int ArgumentValidations;
            public IEnumerable<FlowDiagnostic> ValidateArguments(FlowStepPlan plan, int index,
                FlowStepDescriptor descriptor, Func<IFlowStep> factory)
            {
                ArgumentValidations++;
                // Deliberately do not invoke the business factory. Only structural plan compilation is needed.
                return Array.Empty<FlowDiagnostic>();
            }
            public IEnumerable<FlowDiagnostic> ValidateLogPolicy(FlowLogRule[] rules) => Array.Empty<FlowDiagnostic>();
            public void ReportValidationException(Exception exception, string node, int index) => Assert.Fail(exception.ToString());
        }

        private sealed class Fixture
        {
            public readonly FlowPlan Plan;
            public readonly FlowSuiteCheckpointV2 Envelope;
            public readonly CompileHost Host = new();
            public int FactoryCalls;

            public Fixture(int selections = 3)
            {
                var registry = new FlowStepRegistry(new[] {
                    new FlowStepRegistrationCandidate("fixture.action", new FlowStepDescriptor {
                        stepId = "fixture.action", typeIdentity = "Does.Not.Exist.ParentPhaseStep, No.Business.Assembly",
                        implementationRevision = Revision, timeoutSeconds = 1, pollIntervalSeconds = 0.01,
                    }, true, () => { FactoryCalls++; throw new InvalidOperationException("Parent validation created a business Step."); },
                        () => new FlowStepMetadata { argumentEncoding = "json", argumentSchema = "{}", readOnly = true }),
                }, error => Assert.Fail(error.ToString()));
                string rows = string.Join(",", Enumerable.Range(0, selections).Select(i =>
                    "{\"selectionId\":\"row" + i + "\",\"caseId\":\"case\",\"inputs\":{}}"));
                string request = "{\"format\":\"upilot.flow\",\"schemaVersion\":2,\"name\":\"parent phases\","
                    + "\"budget\":{\"totalMs\":1000000},\"caseDefinitions\":[{\"caseId\":\"case\","
                    + "\"normal\":{\"kind\":\"Action\",\"nodeId\":\"action\",\"stepId\":\"fixture.action\",\"arguments\":{}},"
                    + "\"finally\":{\"kind\":\"Sequence\",\"nodeId\":\"finally\",\"children\":[]}}],\"selection\":[" + rows + "]}";
                var compiled = new FlowPlanCompiler(registry, Host).Compile(new FlowPlanRequest(request));
                Assert.That(compiled.Ok, Is.True, Diagnostics(compiled.Diagnostics));
                Assert.That(compiled.Plan, Is.Not.Null);
                var accepted = compiled.Plan;
                var decoded = new FlowCompiledPlanReader().Read(accepted.CanonicalJson, accepted.HashFormat,
                    accepted.PlanHash, accepted.SourceJson, accepted.SourceMapJson);
                Assert.That(decoded.Ok, Is.True, Diagnostics(decoded.Diagnostics));
                Plan = decoded.Plan;
                Assert.That(Plan.CanonicalJson, Is.EqualTo(accepted.CanonicalJson));
                Assert.That(Plan.PlanHash, Is.EqualTo(accepted.PlanHash));
                Assert.That(Plan.SourceJson, Is.EqualTo(accepted.SourceJson));
                Assert.That(Plan.SourceMapJson, Is.EqualTo(accepted.SourceMapJson));
                Assert.That(Host.ArgumentValidations, Is.GreaterThan(0));
                Envelope = new FlowSuiteCheckpointV2 {
                    storageFormatVersion = 2, revision = 71, commitId = "original-parent-commit",
                    acceptedPlan = new FlowAcceptedPlanCheckpoint {
                        canonicalJson = Plan.CanonicalJson, hashFormat = Plan.HashFormat, sha256 = Plan.PlanHash,
                        sourceJson = Plan.SourceJson, sourceMapJson = Plan.SourceMapJson,
                    },
                    suite = new FlowStepSuiteRun {
                        version = 2, suiteRunId = "suite-original", operationId = "operation-original",
                        serviceLifecycleId = "lifetime-original", editorIdentity = "editor-original",
                        planHash = Plan.PlanHash, plan = null, budgetPolicyVersion = 1,
                        acceptanceSnapshot = null, acceptanceSnapshotContractVersion = 0,
                        startedAtUtcMs = SuiteStart, deadlineUtcMs = SuiteStart + Plan.TotalBudgetMs,
                        status = "Running", stage = "BetweenCases", storageCommitId = "original-parent-commit",
                        caseRuns = Plan.Suite.Selection.Select((row, i) => new FlowStepSuiteCaseResult {
                            caseId = row.CaseId, rowId = row.SelectionId, runId = "child-original-" + i,
                            caseInstanceId = "case-activation-original-" + i,
                        }).ToArray(),
                    },
                    activeChild = null,
                };
                Assert.That(FactoryCalls, Is.Zero);
            }

            public FlowStepSuiteRun Suite => Envelope.suite;
            public FlowStepSuiteCaseResult Current => Suite.caseRuns[Suite.cursor];

            public void CommitRow(int index, string status = "Succeeded", string originalStatus = null, long start = 0)
            {
                var row = Suite.caseRuns[index];
                row.startIntent = true; row.startCommitted = true;
                row.startedAtUtcMs = start == 0 ? SuiteStart + 100 + index * 1000 : start;
                row.deadlineUtcMs = Math.Min(Suite.deadlineUtcMs - FlowPlanCompiler.SuiteReportMs,
                    row.startedAtUtcMs + Plan.Suite.Selection[index].WorstCaseMs);
                row.finishedAtUtcMs = row.startedAtUtcMs + 10;
                row.status = status; row.originalStatus = originalStatus ?? status;
            }

            public void Archive(int count, string status = "Succeeded")
            {
                for (int i = 0; i < count; i++) CommitRow(i, status);
                Suite.cursor = count;
                Suite.childInitializationCompleted = count > 0;
            }

            public void Phase(string phase)
            {
                Suite.stage = phase;
                if (phase == "StartingCase") Current.startIntent = true;
                else if (phase == "CaseArchived") Archive(1);
                else if (phase == "Finalizing" || phase == "Completed")
                {
                    Suite.status = "Failed"; Suite.finishedAtUtcMs = SuiteStart + 500;
                    Suite.terminal = phase == "Completed";
                    Suite.reportDeadlineUtcMs = phase == "Finalizing" ? SuiteStart + 1000 : 0;
                }
            }

            public void Successful(string phase, bool warnings = false)
            {
                Archive(Suite.caseRuns.Length);
                if (warnings)
                {
                    Suite.caseRuns[1].status = "SucceededWithWarnings";
                    Suite.caseRuns[1].originalStatus = "SucceededWithWarnings";
                }
                Suite.stage = phase; Suite.status = warnings ? "SucceededWithWarnings" : "Succeeded";
                Suite.terminal = phase == "Completed";
                Suite.finishedAtUtcMs = SuiteStart + 10000;
                Suite.reportDeadlineUtcMs = SuiteStart + 20000;
                Suite.reportOutcome = "Written";
            }
        }

        private static string Diagnostics(IEnumerable<FlowCompileDiagnostic> diagnostics) =>
            string.Join(";", diagnostics.Select(d => d.Code + ":" + d.Path + ":" + d.Message));
        private static FlowSuiteCheckpointV2 Copy(FlowSuiteCheckpointV2 value) =>
            FlowDtoGraph.Copy(value, FlowPersistenceDtoPolicy.Instance);
        private static FlowCheckpointValidationResult Valid(Fixture fixture) => Valid(fixture.Envelope, fixture);
        private static FlowCheckpointValidationResult Valid(FlowSuiteCheckpointV2 checkpoint, Fixture fixture)
        {
            int validations = fixture.Host.ArgumentValidations;
            var result = FlowV2CheckpointValidator.ValidateSuite(checkpoint);
            Assert.That(result.StructurallyValid, Is.True, Diagnostics(result.Diagnostics));
            Assert.That(result.Diagnostics, Is.Empty); Assert.That(result.Exception, Is.Null);
            Assert.That(result.UnsupportedReasons, Does.Not.Contain("FLOW_CHECKPOINT_NO_ACTIVE_CHILD_UNSUPPORTED"));
            foreach (string gate in GlobalUnsupported) Assert.That(result.UnsupportedReasons, Does.Contain(gate));
            Assert.That(fixture.FactoryCalls, Is.Zero);
            Assert.That(fixture.Host.ArgumentValidations, Is.EqualTo(validations));
            return result;
        }
        private static FlowCheckpointValidationResult Invalid(Fixture fixture, string code) => Invalid(fixture.Envelope, fixture, code);
        private static FlowCheckpointValidationResult Invalid(FlowSuiteCheckpointV2 checkpoint, Fixture fixture, string code)
        {
            int validations = fixture.Host.ArgumentValidations;
            var result = FlowV2CheckpointValidator.ValidateSuite(checkpoint);
            Assert.That(result.StructurallyValid, Is.False);
            Assert.That(result.Diagnostics.Any(d => d.Code == code), Is.True, Diagnostics(result.Diagnostics));
            Assert.That(result.Exception, Is.Not.Null);
            Assert.That(result.Exception, Is.Not.InstanceOf<NullReferenceException>());
            Assert.That(fixture.FactoryCalls, Is.Zero);
            Assert.That(fixture.Host.ArgumentValidations, Is.EqualTo(validations));
            foreach (string gate in GlobalUnsupported.Take(5)) Assert.That(result.UnsupportedReasons, Does.Contain(gate));
            return result;
        }













































































































        [Test]
        public void ValidationDetachesInputAndLeavesOriginalAcceptedGraphUnchangedOnFailure()
        {
            var fixture = new Fixture(); var invalid = Copy(fixture.Envelope);
            var codec = new FlowV2PersistenceCodec(); string original = codec.SerializeSuiteCheckpoint(fixture.Envelope, false);
            invalid.suite.caseRuns[2].reportOutcome = "Written";
            Invalid(invalid, fixture, "FLOW_CHECKPOINT_PARENT_RECEIPT");
            Assert.That(codec.SerializeSuiteCheckpoint(fixture.Envelope, false), Is.EqualTo(original));
            Assert.That(invalid.suite.caseRuns[2].reportOutcome, Is.EqualTo("Written"));
            Valid(fixture);
        }


    }
}
