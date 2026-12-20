using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed class FlowStepSubtitleContractTests
    {
        private const string Request = "{\"format\":\"upilot.flow\",\"schemaVersion\":2,\"budget\":{\"totalMs\":1000000},"
            + "\"caseDefinitions\":[{\"caseId\":\"case\",\"normal\":{\"kind\":\"Sequence\",\"nodeId\":\"normal\",\"children\":["
            + "{\"kind\":\"Action\",\"nodeId\":\"one\",\"stepId\":\"fixture.subtitle\",\"arguments\":{}},"
            + "{\"kind\":\"Action\",\"nodeId\":\"two\",\"stepId\":\"fixture.subtitle\",\"arguments\":{}}]},"
            + "\"finally\":{\"kind\":\"Sequence\",\"nodeId\":\"finally\",\"children\":[]}}],"
            + "\"selection\":[{\"selectionId\":\"row\",\"caseId\":\"case\",\"inputs\":{}}]}";

        private sealed class Host : IFlowPlanValidationHost
        {
            public IEnumerable<FlowDiagnostic> ValidateArguments(FlowStepPlan plan, int index, FlowStepDescriptor descriptor, Func<IFlowStep> createStep)
                => Array.Empty<FlowDiagnostic>();
            public IEnumerable<FlowDiagnostic> ValidateLogPolicy(FlowLogRule[] rules) => Array.Empty<FlowDiagnostic>();
            public void ReportValidationException(Exception exception, string instanceId, int index) => Assert.Fail(exception.ToString());
        }

        private static FlowPlan Compile(string subtitle)
        {
            var registry = new FlowStepRegistry(new[] { new FlowStepRegistrationCandidate("fixture.subtitle", new FlowStepDescriptor {
                stepId = "fixture.subtitle", subtitle = subtitle, typeIdentity = "Fixture.Step, Missing.Assembly",
                implementationRevision = "11111111-2222-3333-4444-555555555555", timeoutSeconds = 1, pollIntervalSeconds = 0,
            }, true, () => throw new InvalidOperationException("Display data must not execute a Step."), () => new FlowStepMetadata()) },
                error => Assert.Fail(error.ToString()));
            var result = new FlowPlanCompiler(registry, new Host()).Compile(new FlowPlanRequest(Request));
            Assert.That(result.Ok, Is.True, string.Join(";", result.Diagnostics.Select(item => item.Message)));
            return result.Plan;
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase(" \t\r\n ")]
        public void EmptySubtitlePreservesLegacyCanonicalBytesAndHash(string subtitle)
        {
            var legacy = Compile(null);
            var plan = Compile(subtitle);
            var actions = FlowJsonCodec.ParseJson(plan.CanonicalJson).Descendants()
                .Where(node => FlowJsonSchema.Property(node, "kind")?.Value == "Action").ToArray();
            Assert.That(actions.Length, Is.EqualTo(2));
            Assert.That(actions.All(node => FlowJsonSchema.Property(node, "subtitle") == null), Is.True,
                "Legacy compiled Actions must omit the display field entirely.");
            Assert.That(plan.CanonicalJson, Is.EqualTo(legacy.CanonicalJson));
            Assert.That(plan.PlanHash, Is.EqualTo(legacy.PlanHash));
            var read = new FlowCompiledPlanReader().Read(plan.CanonicalJson, plan.HashFormat, plan.PlanHash);
            Assert.That(read.Ok, Is.True);
            Assert.That(((FlowAction)((FlowSequence)read.Plan.Cases[0].Normal).Children[0]).Subtitle, Is.Empty);
        }

        [Test]
        public void FrozenSubtitleRoundTripsWithoutBusinessAssemblyAndChangesOnlyDisplayDefinition()
        {
            const string subtitle = "等待场景加载 😀 <准备>";
            var plan = Compile("  " + subtitle + "  ");
            var read = new FlowCompiledPlanReader().Read(plan.CanonicalJson, plan.HashFormat, plan.PlanHash);
            Assert.That(read.Ok, Is.True, string.Join(";", read.Diagnostics.Select(item => item.Message)));
            Assert.That(read.Plan.CanonicalJson, Is.EqualTo(plan.CanonicalJson));
            Assert.That(read.Plan.PlanHash, Is.EqualTo(plan.PlanHash));
            var actions = ((FlowSequence)read.Plan.Cases[0].Normal).Children.Cast<FlowAction>().ToArray();
            Assert.That(actions.Select(item => item.Subtitle), Is.All.EqualTo(subtitle));
            Assert.That(actions.Select(item => item.NodeId), Is.EqualTo(new[] { "one", "two" }));
            var changed = Compile("新副标题");
            Assert.That(changed.PlanHash, Is.Not.EqualTo(plan.PlanHash));
            Assert.That(changed.WorstCaseMs, Is.EqualTo(plan.WorstCaseMs));
            Assert.That(actions[0].Subtitle, Is.EqualTo(subtitle), "A later declaration cannot relabel accepted history.");
        }

        [TestCase("123")]
        [TestCase("null")]
        [TestCase("\" \"")]
        public void InvalidFrozenSubtitleIsRejected(string value)
        {
            var plan = Compile("原始副标题");
            var root = FlowJsonCodec.ParseJson(plan.CanonicalJson);
            var action = root.Descendants().First(node => FlowJsonSchema.Property(node, "kind")?.Value == "Action");
            FlowJsonCodec.SetProperty(action, "subtitle", FlowJsonCodec.ParseJson(value));
            string changed = FlowCanonicalJson.Write(root);
            var result = new FlowCompiledPlanReader().Read(changed, plan.HashFormat, FlowCanonicalJson.Hash(changed));
            Assert.That(result.Ok, Is.False);
            Assert.That(result.Diagnostics.Any(item => item.Code == "FLOW_STRING_REQUIRED"), Is.True);
        }

        [Test]
        public void SameStepCannotCarryConflictingFrozenDefaultSubtitles()
        {
            var plan = Compile("原始副标题");
            var root = FlowJsonCodec.ParseJson(plan.CanonicalJson);
            var action = root.Descendants().Last(node => FlowJsonSchema.Property(node, "kind")?.Value == "Action");
            FlowJsonCodec.SetProperty(action, "subtitle", FlowJsonCodec.ParseJson("\"另一标题\""));
            string changed = FlowCanonicalJson.Write(root);
            var result = new FlowCompiledPlanReader().Read(changed, plan.HashFormat, FlowCanonicalJson.Hash(changed));
            Assert.That(result.Ok, Is.False);
            Assert.That(result.Diagnostics.Any(item => item.Code == "FLOW_STEP_SNAPSHOT_CONFLICT"), Is.True);
        }
    }

    public sealed partial class FlowV2OwnerBoundaryTests
    {
        [Test]
        public async Task ReportRetainsSubtitleFromAcceptedPlanThroughExecutionAndCleanup()
        {
            await WithFixture(async fixture => {
                fixture.AllowSuccess = true;
                fixture.Start();
                await fixture.Until(() => fixture.Executor.SuiteState?.terminal == true && !fixture.Executor.Busy, "Subtitle report completion");
                Assert.That(fixture.Executor.SuiteState.status, Is.EqualTo("Succeeded"));
                var declaration = fixture.Executor.SuiteState.caseRuns.Single().artifacts.Single(a => a.kind == "summary");
                var summary = await Task.Run(() => fixture.Host.ReportCodec.DecodeSummary(FlowReportStream.ReadValue(declaration, () => { })));
                Assert.That(summary.cases.Single().subtitle, Is.EqualTo("执行并验证中文步骤"));
                Assert.That(summary.cases.Single().stepId, Is.EqualTo("fixture.subtitle"));
                Assert.That(fixture.ExecuteCalls, Is.EqualTo(1));
            }, request: Request.Replace("fixture.phased", "fixture.subtitle"), extraRegistrations: fixture => new[] {
                new FlowStepRegistrationCandidate("fixture.subtitle", new FlowStepDescriptor {
                    stepId = "fixture.subtitle", subtitle = "执行并验证中文步骤", typeIdentity = "Fixture.PhasedStep, Fixture.Assembly",
                    implementationRevision = Revision, timeoutSeconds = 120, pollIntervalSeconds = 0.001,
                }, true, () => new PhasedStep(fixture), () => new FlowStepMetadata { recoverySupport = "checkpoint",
                    outputSchema = "{\"type\":\"object\",\"properties\":{\"value\":{\"type\":\"number\"}},\"required\":[\"value\"]}" }, 1)
            });
        }
    }
}
