using System;
using System.Linq;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed partial class FlowV2OwnerBoundaryTests
    {
        private static string ExtendedLoopNode(string body, string probe = null, string predicate = null, long? timeout = null)
            => "{\"kind\":\"BoundedLoop\",\"nodeId\":\"loop\",\"maxIterations\":1,\"finalProbeOnLimit\":true,\"predicate\":"
                + (predicate ?? Compare("{\"literal\":true}", "{\"literal\":true}"))
                + (timeout.HasValue ? ",\"timeoutMs\":" + timeout.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : "")
                + (probe == null ? "" : ",\"probe\":" + probe) + ",\"body\":" + body + "}";

        [Test] public Task LoopExhaustionWithoutLocalTimeoutFailsTheCase() => CheckLoopExhaustion(null);
        [Test] public Task LoopExhaustionWithLocalTimeoutFailsTheCase() => CheckLoopExhaustion(10000);

        private static Task CheckLoopExhaustion(int? timeout)
        {
            string loop = "{\"kind\":\"BoundedLoop\",\"nodeId\":\"bounded\",\"maxIterations\":2"
                + (timeout.HasValue ? ",\"timeoutMs\":" + timeout.Value : "")
                + ",\"predicate\":" + Compare("{\"literal\":true}", "{\"literal\":true}") + ",\"body\":" + ActionNode("body") + "}";
            string request = ExpectResult(PlanRequest(Case("case", Sequence("normal", loop, ActionNode("forbidden")),
                Sequence("finally", ActionNode("restore")))), "Failed", "FLOW_LOOP_LIMIT_EXCEEDED");
            return WithFixture(async fixture => {
                fixture.AllowSuccess = true;
                fixture.Start();
                await fixture.Until(() => fixture.Executor.SuiteState?.terminal == true && !fixture.Executor.Busy, "original bounded loop terminal");
                var row = fixture.Executor.SuiteState.caseRuns.Single();
                Assert.That(fixture.Invocations.Select(item => item.Tag), Is.EqualTo(new[] { "body", "body", "restore" }));
                Assert.That(row.originalStatus, Is.EqualTo("Failed"));
                Assert.That(row.errorCode, Is.EqualTo("FLOW_LOOP_LIMIT_EXCEEDED"));
                Assert.That(row.expectedFailureMatched, Is.True);
                Assert.That(row.cleanupOutcome, Is.EqualTo("Verified"));
                Assert.That(row.reportOutcome, Is.EqualTo("Written"));
            }, request);
        }

    }
}
