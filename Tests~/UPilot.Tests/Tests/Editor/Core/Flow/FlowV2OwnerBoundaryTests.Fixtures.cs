using System;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed partial class FlowV2OwnerBoundaryTests
    {
        internal const string FixtureLifecycle = "{\"version\":1,\"providerId\":\"explicit-native-provider\",\"acquire\":["
            + "{\"key\":\"show\",\"resource\":\"Host\",\"operation\":\"Show\",\"arguments\":{}},"
            + "{\"key\":\"focus\",\"resource\":\"Host\",\"operation\":\"Focus\",\"arguments\":{}},"
            + "{\"key\":\"host-prepare\",\"resource\":\"Host\",\"operation\":\"Prepare\",\"arguments\":{}},"
            + "{\"key\":\"session-create\",\"resource\":\"UiSession\",\"operation\":\"Create\",\"arguments\":{}},"
            + "{\"key\":\"input-setup\",\"resource\":\"UiSession\",\"operation\":\"InputSetUp\",\"arguments\":{}},"
            + "{\"key\":\"devices\",\"resource\":\"UiSession\",\"operation\":\"CreateDevices\",\"arguments\":{}},"
            + "{\"key\":\"events\",\"resource\":\"UiSession\",\"operation\":\"EventSetUp\",\"arguments\":{}},"
            + "{\"key\":\"frame\",\"resource\":\"UiSession\",\"operation\":\"FrameUpdate\",\"arguments\":{}},"
            + "{\"key\":\"bind\",\"resource\":\"UiSession\",\"operation\":\"Bind\",\"arguments\":{}}],"
            + "\"release\":[{\"key\":\"session-detach\",\"resource\":\"UiSession\",\"operation\":\"Detach\",\"arguments\":{}},"
            + "{\"key\":\"session-dispose\",\"resource\":\"UiSession\",\"operation\":\"Dispose\",\"arguments\":{}}]}";
        private static string RuntimeFixtureRequest(string lifecycle = FixtureLifecycle)
        {
            string group = FlowFixtureGroupContractTests.FixtureGroup.Replace("\"contractVersion\":1", "\"contractVersion\":2")
                .Replace("[\"row0\",\"row1\"]", "[\"row\"]");
            group = group.Substring(0, group.Length - 1) + ",\"lifecyclePolicy\":" + lifecycle + "}";
            return Request.Substring(0, Request.Length - 1) + ",\"fixtureGroups\":[" + group + "]}";
        }
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        private static T PrivateField<T>(object owner, string name) => (T)owner.GetType().GetField(name, Private).GetValue(owner);
        private static void SetPrivate(object owner, string name, object value) => owner.GetType().GetField(name, Private).SetValue(owner, value);
        private static object InvokePrivate(object owner, string name, params object[] arguments)
        {
            try { return owner.GetType().GetMethod(name, Private).Invoke(owner, arguments); }
            catch (TargetInvocationException error) { ExceptionDispatchInfo.Capture(error.InnerException).Throw(); throw; }
        }
        private static FlowPlan FixturePlan(Fixture fixture)
        {
            var value = new FlowCompiledPlanReader().Read(fixture.Artifact.canonicalJson, fixture.Artifact.hashFormat,
                fixture.Artifact.sha256, fixture.Artifact.sourceJson, fixture.Artifact.sourceMapJson);
            Assert.That(value.Ok, Is.True); return value.Plan;
        }
        private static FlowSuiteCheckpointV2 RuntimeParent(Fixture fixture, FlowPlan plan) => new() {
            storageFormatVersion = 2, revision = 1, commitId = "fixture-initial", phaseProtocolVersion = 3,
            acceptedPlan = fixture.Artifact,
            pause = new FlowPauseCheckpoint { mode = "Running", commands = Array.Empty<FlowControlCommandCheckpoint>() },
            suite = new FlowStepSuiteRun {
                version = 2, budgetPolicyVersion = 3, suiteRunId = "fixture-suite", operationId = "fixture-operation",
                serviceLifecycleId = fixture.Host.ServiceLifecycleId, editorIdentity = fixture.Host.EditorIdentity,
                planHash = plan.PlanHash, startedAtUtcMs = fixture.Now, deadlineUtcMs = fixture.Now + plan.TotalBudgetMs,
                storageCommitId = "fixture-initial", caseRuns = plan.Suite.Selection.Select((row, i) => new FlowStepSuiteCaseResult {
                    rowId = row.SelectionId, caseId = row.CaseId, runId = "fixture-child-" + i, caseInstanceId = "fixture-case-" + i
                }).ToArray()
            },
            fixtureGroups = plan.Suite.FixtureGroups.Select(group => new FlowFixtureGroupCheckpoint {
                groupId = group.GroupId, state = "NotAcquired", sharedStateJson = group.SharedStateDefaultsJson,
                runtime = FlowFixtureRuntimeTransitions.Empty()
            }).ToArray()
        };
        private static void QueueFixture(Fixture fixture, FlowSuiteCheckpointV2 parent)
            => InvokePrivate(fixture.Executor, "QueueV2Parent", parent, "FixtureHarnessCommit", parent.suite.deadlineUtcMs,
                null, true, null, null, null, null, false, null, null, -1);
        private static async Task<FlowPlan> SeedFixtureOwner(Fixture fixture)
        {
            var plan = FixturePlan(fixture);
            fixture.Start();
            await fixture.Until(() => fixture.V2.StartReceipt.Status == FlowStartStatus.Accepted
                && !fixture.StorageOwner.StorageWorkPending, "Original StartAccepted parent commit");
            Assert.That(fixture.ExecuteCalls, Is.Zero);
            Assert.That(fixture.Host.Resources.NativeEffects, Is.Zero);
            var candidate = await fixture.ReadParent();
            FlowFixtureRuntimeTransitions.BeginAcquire(candidate, plan.Suite.FixtureGroups[0], 0, fixture.Now, "11111111222233334444555555555555");
            FlowFixtureRuntimeTransitions.AppendIntent(candidate, plan.Suite.FixtureGroups[0], 0);
            QueueFixture(fixture, candidate);
            await fixture.Until(() => !fixture.StorageOwner.StorageWorkPending, "Original fixture intent commit");
            return plan;
        }
        private static FlowSuiteCheckpointV2 ReadyParent(Fixture fixture, FlowPlan plan)
        {
            var parent = RuntimeParent(fixture, plan); var definition = plan.Suite.FixtureGroups[0];
            FlowFixtureRuntimeTransitions.BeginAcquire(parent, definition, 0, fixture.Now, "11111111222233334444555555555555");
            for (int index = 0; index < definition.LifecyclePolicy.Acquire.Count; index++)
            {
                FlowFixtureRuntimeTransitions.AppendIntent(parent, definition, 0);
                parent.commitId = "phase-" + index; parent.revision += 2; parent.suite.storageCommitId = parent.commitId;
                FlowFixtureRuntimeTransitions.StampNewIntents(null, parent);
                var effect = parent.fixtureGroups[0].runtime.effects.Last();
                FlowFixtureRuntimeTransitions.ApplyObservation(parent, definition, 0, effect.ticketId,
                    new FlowNativeResourceObservation(effect.resourceId, "{\"exactLeaseId\":\"controlled-lease\"}", true, true));
            }
            return parent;
        }

        [Test]
        public Task FreezePendingFixturePhaseRetainsKnownOwnershipWithoutVerification()
            => WithFixture(fixture => {
                var plan = FixturePlan(fixture);
                var parent = RuntimeParent(fixture, plan);
                var definition = plan.Suite.FixtureGroups[0];
                FlowFixtureRuntimeTransitions.BeginAcquire(parent, definition, 0, fixture.Now,
                    "11111111222233334444555555555555");
                FlowFixtureRuntimeTransitions.AppendIntent(parent, definition, 0);
                FlowFixtureRuntimeTransitions.StampNewIntents(null, parent);
                var runtime = parent.fixtureGroups[0].runtime;
                var observed = runtime.effects.Single();
                const string facts = "{\"exactLeaseId\":\"original-owned-host\"}";
                FlowFixtureRuntimeTransitions.ApplyObservation(parent, definition, 0, observed.ticketId,
                    new FlowNativeResourceObservation(observed.resourceId, facts, true, true));
                parent.revision++;
                parent.commitId = parent.suite.storageCommitId = "pending-focus";
                FlowFixtureRuntimeTransitions.AppendIntent(parent, definition, 0);
                FlowFixtureRuntimeTransitions.StampNewIntents(null, parent);
                var codec = new FlowV2PersistenceCodec();
                var original = codec.DeserializeSuiteCheckpoint(codec.SerializeSuiteCheckpoint(parent, false));
                var pending = runtime.effects.Last();
                var ticket = pending.ticketId;
                var deadline = pending.deadlineUtcMs;

                FlowFixtureRuntimeTransitions.Freeze(parent.fixtureGroups[0], "ORIGINAL_PHASE_EXPIRED");

                FlowFixtureRuntimeTransitions.ValidateSuccessor(original, parent);
                var validation = FlowV2CheckpointValidator.ValidateSuite(parent);
                Assert.That(validation.StructurallyValid, Is.True, validation.Exception?.ToString());
                Assert.That(pending.ticketId, Is.EqualTo(ticket));
                Assert.That(pending.deadlineUtcMs, Is.EqualTo(deadline));
                Assert.That(pending.observationJson, Is.EqualTo(facts));
                Assert.That(pending.state, Is.EqualTo("Unknown"));
                Assert.That(pending.terminal || pending.verified, Is.False);
                Assert.That(runtime.resources.Single(r => r.resourceId == pending.resourceId).ownedFactsJson, Is.EqualTo(facts));
                Assert.That(runtime.cleanupOutcome, Is.EqualTo("Unverified"));
                Assert.That(runtime.activePhaseTicketId, Is.Empty);
                Assert.That(observed.state, Is.EqualTo("Observed"));
                Assert.That(observed.verified, Is.True);
                Assert.That(observed.observationJson, Is.EqualTo(facts));
                Assert.That(fixture.Host.Resources.NativeEffects, Is.Zero);
                return Task.CompletedTask;
            }, RuntimeFixtureRequest());




















    }
}
