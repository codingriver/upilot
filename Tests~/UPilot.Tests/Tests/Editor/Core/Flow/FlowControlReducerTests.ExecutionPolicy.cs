using System.Collections.Generic;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed partial class FlowControlReducerTests
    {
        private static FlowPlan ContinuingPlan(FlowNode normal, FlowNode final = null)
        {
            var plan = Plan(normal, final);
            var options = new FlowExecutionSettings(new Dictionary<string, bool> { ["ContinueOnStepFailure"] = true },
                new Dictionary<string, int>(), new Dictionary<string, string>());
            var policy = new FlowExecutionPolicy("project-defaults", new string('a', 64), options,
                new[] { new FlowExecutionSourceGroup("source", new[] { "row" }) }, "{}");
            return new FlowPlan(plan.Name, plan.Cases, plan.Suite, plan.RequirementsJson, plan.SourceJson, plan.SourceMapJson,
                plan.TotalBudgetMs, plan.WorstCaseMs, plan.CanonicalJson, plan.PlanHash, policy);
        }



    }
}
