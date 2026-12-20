using System;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed partial class FlowV2OwnerBoundaryTests
    {
        [Test]
        public async Task FocusBudgetPersistsAcrossCommittedStepsAndRejectsFifthAcquisition()
        {
            string request = PlanRequest(Case("case", Sequence("sequence", Enumerable.Range(0, 5).Select(i => ActionNode("a" + i)).ToArray())));
            await WithFixture(async fixture => {
                int permitted = 0; fixture.AllowSuccess = true;
                fixture.AfterCommittedPhase = phase => {
                    new FlowFocusBudget("exact-receiver").BeforeAcquire(); permitted++;
                    if (permitted == 4) fixture.AllowSuccess = false;
                };
                fixture.Start();
                await fixture.Until(() => fixture.Executor.State?.sharedCheckpointJson?.Contains("\"recoveryAttempts\":3") == true,
                    "focus budget adopted in the original Case");
                var parent = await fixture.ReadParent();
                var shared = CodingRiver.UPilot.Flow.Core.FlowJsonCodec.ParseObject(parent.activeChild.header.sharedCheckpointJson);
                var state = CodingRiver.UPilot.Flow.Core.FlowJsonSchema.Property(shared, "__upilot_focus_budgets_v1").Elements().Single();
                Assert.That(state.Element("recoveryAttempts").Value, Is.EqualTo("3"));
                Assert.That(state.Element("initialAttempted").Value, Is.EqualTo("true"));
                fixture.AllowSuccess = true;
                await fixture.Until(() => fixture.Executor.SuiteState?.terminal == true, "focus budget terminal");
                Assert.That(permitted, Is.EqualTo(4));
                Assert.That(fixture.Executor.SuiteState.status, Is.EqualTo("Failed"));
            }, request);
        }
        [Test]
        public async Task FocusAcquisitionIsRejectedDuringExecuteBeforeCommittedPhase()
        {
            await WithFixture(async fixture => {
                fixture.AfterExecuteProposal = () => new FlowFocusBudget("receiver").BeforeAcquire();
                fixture.Start();
                await fixture.Until(() => fixture.Executor.SuiteState?.terminal == true, "rejected uncommitted focus");
                Assert.That(fixture.Effects, Is.Zero);
                Assert.That(fixture.Executor.SuiteState.status, Is.EqualTo("Failed"));
            });
        }
    }
}
