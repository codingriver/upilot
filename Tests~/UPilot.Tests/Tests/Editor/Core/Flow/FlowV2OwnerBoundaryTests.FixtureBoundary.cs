using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed partial class FlowV2OwnerBoundaryTests
    {
        private static string BoundaryFixtureRequest(bool splitGroups = false, bool failingFinally = false)
        {
            string definitions = failingFinally
                ? Case("case", ActionNode("normal-action"), Sequence("finally", ActionNode("finally-fails"), ActionNode("must-never-run")))
                : Case("case", ActionNode("normal-action"));
            var request = FlowJsonCodec.ParseObject(PlanRequest(definitions,
                "{\"selectionId\":\"row0\",\"caseId\":\"case\",\"inputs\":{}},{\"selectionId\":\"row1\",\"caseId\":\"case\",\"inputs\":{}}"));
            const string lifecycle = "{\"version\":1,\"providerId\":\"controlled-boundary-provider\",\"acquire\":["
                + "{\"key\":\"baseline\",\"resource\":\"Host\",\"operation\":\"Prepare\",\"arguments\":{}},"
                + "{\"key\":\"session\",\"resource\":\"UiSession\",\"operation\":\"Create\",\"arguments\":{}},"
                + "{\"key\":\"bind\",\"resource\":\"UiSession\",\"operation\":\"Bind\",\"arguments\":{}}],\"release\":["
                + "{\"key\":\"detach\",\"resource\":\"UiSession\",\"operation\":\"Detach\",\"arguments\":{}},"
                + "{\"key\":\"dispose\",\"resource\":\"UiSession\",\"operation\":\"Dispose\",\"arguments\":{}}]}";
            XElement Group(string id, string rows)
            {
                var group = FlowJsonCodec.ParseObject(FlowFixtureGroupContractTests.FixtureGroup.Replace("\"contractVersion\":1", "\"contractVersion\":2"));
                FlowJsonCodec.SetProperty(group, "groupId", FlowJsonCodec.ParseJson("\"" + id + "\""));
                FlowJsonCodec.SetProperty(group, "selectionIds", FlowJsonCodec.ParseJson(rows));
                FlowJsonCodec.SetProperty(group, "lifecyclePolicy", FlowJsonCodec.ParseObject(lifecycle)); return group;
            }
            var groups = new XElement("root", new XAttribute("type", "array"));
            groups.Add(Group("group-a", splitGroups ? "[\"row0\"]" : "[\"row0\",\"row1\"]"));
            if (splitGroups) groups.Add(Group("group-b", "[\"row1\"]"));
            FlowJsonCodec.SetProperty(request, "fixtureGroups", groups); return FlowCanonicalJson.Write(request);
        }
        private static async Task SeedBoundaryFixture(Fixture fixture)
        {
            // Boundary execution needs a genuinely accepted original plan, not a synthetic
            // initial parent submitted as a successor without its verified-plan context.
            fixture.Start();
            await fixture.Until(() => fixture.V2.StartReceipt.Status == FlowStartStatus.Accepted
                && !fixture.StorageOwner.StorageWorkPending, "Accept the original fixture parent before boundary scheduling");
            var parent = await fixture.ReadParent();
            Assert.That(parent.suite.suiteRunId, Is.EqualTo(fixture.V2.StartReceipt.SuiteRunId));
            Assert.That(parent.suite.operationId, Is.EqualTo(fixture.V2.StartReceipt.OperationId));
            Assert.That(parent.acceptedPlan.sha256, Is.EqualTo(fixture.PlanHash));
            Assert.That(fixture.ExecuteCalls, Is.Zero);
            Assert.That(fixture.Host.Resources.NativeEffects, Is.Zero);
        }









    }
}
