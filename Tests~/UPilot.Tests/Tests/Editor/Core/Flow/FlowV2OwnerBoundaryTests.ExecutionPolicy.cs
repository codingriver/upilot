using System;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed partial class FlowV2OwnerBoundaryTests
    {
        private static string FailurePolicyRequest(string policy)
        {
            return FlowExecutionPolicyTestData.Attach(PlanRequest(Case("case",
                Sequence("normal", ActionNode("fails"), ActionNode("later")))), change: options => {
                FlowExecutionPolicyTestData.Set(options, "Headed", "true");
                FlowExecutionPolicyTestData.Set(options, "DebugOnFailure", "true");
                FlowExecutionPolicyTestData.Set(options, "ContinueOnStepFailure", "true");
                FlowExecutionPolicyTestData.Set(options, "Unattended", policy == "manual" ? "false" : "true");
                FlowExecutionPolicyTestData.Set(options, "PauseTimeoutPolicy", "\"" + policy + "\"");
            });
        }



    }
}
