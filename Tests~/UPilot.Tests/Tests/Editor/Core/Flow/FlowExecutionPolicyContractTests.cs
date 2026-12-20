using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    internal static class FlowExecutionPolicyTestData
    {
        private const string Legacy = "{\"Headed\":false,\"DebugOnFailure\":false,\"StopOnFirstFailure\":false,\"ContinueOnStepFailure\":false,\"ScreenshotOnFailure\":false,\"RequireOfficialHost\":false,\"RequireOfficialPointerDriver\":false,\"RequireInputSystemKeyboardDriver\":false,\"Unattended\":false,\"EnableVerboseLog\":false,\"GenerateSingleReport\":false,\"DefaultTimeoutMs\":1000,\"PreStepDelayMs\":0,\"PauseTimeoutMs\":1000,\"CaseIndex\":0,\"TotalCases\":0,\"ReportOutputPath\":\".upilot/legacy-reports\",\"ScreenshotPath\":\".upilot/legacy-images\",\"ExecutionSource\":\"direct-test\",\"PauseTimeoutPolicy\":\"manual\"}";
        internal static string Policy(string groups = null, Action<XElement> change = null)
        {
            var options = FlowJsonCodec.ParseObject(Legacy); change?.Invoke(options);
            return "{\"contract\":\"upilot.flow.execution-policy/2\",\"configurationPolicy\":\"project-defaults\","
                + "\"configurationIdentity\":\"" + new string('a', 64) + "\",\"runOptions\":" + FlowCanonicalJson.Write(options)
                + ",\"sourceGroups\":" + (groups ?? "[{\"sourceId\":\"source\",\"selectionIds\":[\"row\"]}]") + "}";
        }
        internal static void Set(XElement value, string field, string json) =>
            FlowJsonCodec.SetProperty(value, field, FlowJsonCodec.ParseJson(json));
        internal static string Attach(string request, string groups = null, Action<XElement> change = null)
        {
            var root = FlowJsonCodec.ParseObject(request);
            Set(root, "executionPolicy", Policy(groups, change));
            return FlowCanonicalJson.Write(root);
        }
    }

    public sealed class FlowExecutionPolicyContractTests
    {
        [Test]
        public void ProjectLogLevelWinsOnlyForNewFrozenSettings()
        {
            var options = new FlowExecutionSettings(new Dictionary<string, bool>(), new Dictionary<string, int>(),
                new Dictionary<string, string> { { "LogLevel", "Debug" } });
            Assert.That(FlowStepExecutor.AcceptedDiagnosticLevel("{\"projectLogLevel\":\"Exception\"}", options),
                Is.EqualTo(FlowDiagnosticLevel.Exception));
            Assert.That(FlowStepExecutor.AcceptedDiagnosticLevel("{\"flowLogLevel\":\"Error\"}", options),
                Is.EqualTo(FlowDiagnosticLevel.Debug), "Historical per-run overrides are retained.");
            Assert.That(FlowStepExecutor.AcceptedDiagnosticLevel("{\"flowLogLevel\":\"Warning\"}", null),
                Is.EqualTo(FlowDiagnosticLevel.Warning));
            Assert.That(FlowStepExecutor.AcceptedDiagnosticLevel(null, null), Is.EqualTo(FlowDiagnosticLevel.Info));
        }

        private sealed class Host : IFlowPlanValidationHost
        {
            public IEnumerable<FlowDiagnostic> ValidateArguments(FlowStepPlan plan, int index, FlowStepDescriptor descriptor,
                Func<IFlowStep> factory) => Array.Empty<FlowDiagnostic>();
            public IEnumerable<FlowDiagnostic> ValidateLogPolicy(FlowLogRule[] rules) => Array.Empty<FlowDiagnostic>();
            public void ReportValidationException(Exception error, string instanceId, int index) => Assert.Fail(error.ToString());
        }
        private const string Empty = "{\"format\":\"upilot.flow\",\"schemaVersion\":2,\"budget\":{\"totalMs\":1000000},"
            + "\"caseDefinitions\":[{\"caseId\":\"case\",\"normal\":{\"kind\":\"Sequence\",\"nodeId\":\"n\",\"children\":[]},"
            + "\"finally\":{\"kind\":\"Sequence\",\"nodeId\":\"f\",\"children\":[]}}],"
            + "\"selection\":[{\"selectionId\":\"row\",\"caseId\":\"case\",\"inputs\":{}}]}";
        private static FlowCompileResult Compile(string request) => new FlowPlanCompiler(
            new FlowStepRegistry(Array.Empty<FlowStepRegistrationCandidate>(), error => Assert.Fail(error.ToString())), new Host())
            .CompileSnapshot(new FlowPlanRequest(request));
        [Test]
        public void PolicyIsCanonicalHashedDecodedAndPreservesObservationalCallerFields()
        {
            var plain = Compile(Empty); var result = Compile(FlowExecutionPolicyTestData.Attach(Empty));
            Assert.That(plain.Ok && result.Ok, Is.True, string.Join(";", result.Diagnostics.Select(d => d.Code + d.Message)));
            Assert.That(result.Plan.WorstCaseMs, Is.EqualTo(plain.Plan.WorstCaseMs));
            Assert.That(result.Plan.PlanHash, Is.Not.EqualTo(plain.Plan.PlanHash));
            var decoded = new FlowCompiledPlanReader().Read(result.Plan.CanonicalJson, result.Plan.HashFormat,
                result.Plan.PlanHash, result.Plan.SourceJson, result.Plan.SourceMapJson);
            Assert.That(decoded.Ok, Is.True, string.Join(";", decoded.Diagnostics.Select(d => d.Code + d.Message)));
            Assert.That(decoded.Plan.ExecutionPolicy.RunOptions.ExecutionSource, Is.EqualTo("direct-test"));
            Assert.That(decoded.Plan.ExecutionPolicy.SourceGroups.Single().SelectionIds, Is.EqualTo(new[] { "row" }));
            Assert.That(plain.Plan.ExecutionPolicy, Is.Null);
            Assert.That(plain.Plan.CanonicalJson, Does.Not.Contain("executionPolicy"));
        }


    }
}
