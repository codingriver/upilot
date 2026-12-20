using System.Linq;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;
namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed partial class FlowV2OwnerBoundaryTests
    {
        private sealed partial class Host : IFlowExecutionSettingsHost
        {
            internal string Settings;
            public string CaptureExecutionSettingsJson() { RequireMainThread(); return Settings; }
        }
        [Test]
        public async Task RestoredJournalKeepsTheOriginallyAcceptedProjectLevel()
        {
            await WithFixture(async fixture => {
                fixture.Host.Settings = "{\"projectLogLevel\":\"Debug\"}";
                await AcceptBeforeAnyBusiness(fixture);
                var suiteId = fixture.Executor.SuiteState.suiteRunId;
                Assert.That(fixture.Executor.SuiteState.logLevel, Is.EqualTo("Debug"));
                fixture.Host.Settings = "{\"projectLogLevel\":\"Error\"}";
                await WithRestoredOwner(fixture, async (restored, owner, storage) => {
                    owner.RestoreStored();
                    await fixture.UntilOwner(owner, () => fixture.Host.Journal.Any(item =>
                        item.eventType == "execution.resumed" && item.suiteRunId == suiteId),
                        "Read the frozen level from the original accepted parent");
                    Assert.That(((IFlowCallbackDiagnosticContext)restored).DiagnosticMinimum, Is.EqualTo(FlowDiagnosticLevel.Debug));
                    Assert.That(fixture.Host.Journal.Last(item => item.eventType == "execution.resumed").minimumLevel, Is.EqualTo("Debug"));
                });
            });
        }

        [Test] public async Task AcceptedSettingsAreHostCapturedOnceAndRetainedInDurableParent()
        {
            await WithFixture(async fixture => {
                const string accepted = "{\"unsavedScenePolicy\":\"ignore\"}";
                fixture.Host.Settings = accepted;
                fixture.Artifact.executionSettingsJson = "{\"unsavedScenePolicy\":\"autoSave\"}";
                fixture.Start(); fixture.Host.Settings = "{\"unsavedScenePolicy\":\"block\"}";
                await fixture.Until(() => fixture.V2.StartReceipt.Status == FlowStartStatus.Accepted, "Original acceptance commit");
                var parent = (FlowSuiteCheckpointV2)Fixture.AcceptedField.GetValue(fixture.Executor);
                var frozen = FlowJsonCodec.ParseObject(parent.acceptedPlan.executionSettingsJson);
                Assert.That(FlowJsonSchema.Property(frozen, "unsavedScenePolicy").Value, Is.EqualTo("ignore"));
                Assert.That(FlowJsonSchema.Property(frozen, "flowPerformanceDetails").Value, Is.EqualTo("false"));
                var persisted = await fixture.ReadParent();
                Assert.That(persisted.acceptedPlan.executionSettingsJson, Is.EqualTo(parent.acceptedPlan.executionSettingsJson));
            });
        }
    }
}
