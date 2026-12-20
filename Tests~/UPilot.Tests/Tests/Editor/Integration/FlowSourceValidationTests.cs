using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests
{
    [Parallelizable(ParallelScope.None)]
    public sealed class FlowSourceValidationTests
    {
        private static async Task<FlowSourceValidationResult> Validate(FlowSourceValidationRequest request)
        {
            try { return await FlowExecutionService.ValidateFlowSourceAsync(request); }
            catch (OperationCanceledException error)
            { Assert.Fail("Unexpected source validation cancellation: " + error); throw; }
        }

        private static string Diagnostics(FlowSourceValidationResult result) =>
            string.Join("\n", result.diagnostics.Select(item => item.code + ": " + item.message));

        [Test]
        public async Task ConciseYamlProducesSelectablePreparedPlan()
        {
            var result = await Validate(new FlowSourceValidationRequest { sourceFormat = "yaml",
                sourceText = "schemaVersion: 2\nname: concise\nsubtitle: '  简写测试  '\nsteps:\n  - action: wait\n    duration: 10ms\n" });
            Assert.That(result.ok, Is.True, Diagnostics(result));
            Assert.That(result.document.subtitle, Is.EqualTo("简写测试"));
            Assert.That(result.compiledPlan.Subtitle, Is.EqualTo("简写测试"));
            Assert.That(result.compiledPlan.Cases.Single().Subtitle, Is.EqualTo("简写测试"));
            Assert.That(result.compiledPlan.Suite.Selection.Single().Subtitle, Is.EqualTo("简写测试"));
            Assert.That(result.document.caseIds, Has.Length.EqualTo(1));
            Assert.That(result.compiledPlan, Is.Not.Null, "Runner preview must reuse the existing compiler result.");
            Assert.That(result.document.selection, Has.Length.EqualTo(1));
            Assert.That(result.authoredPlanJson, Does.Contain("upilot.flow"));
            Assert.That(result.authoredPlanJson, Does.Contain("executionPolicy"));
            Assert.That(result.sourceSha256, Has.Length.EqualTo(64));
        }

        [TestCase("json")]
        [TestCase("yaml")]
        public async Task NativeSourcesKeepTheirCaseAndSelectionIdentities(string format)
        {
            const string json = "{\"format\":\"upilot.flow\",\"schemaVersion\":2,\"name\":\"native\",\"budget\":{\"totalMs\":500000},\"caseDefinitions\":[{\"caseId\":\"native.case\",\"normal\":{\"kind\":\"Sequence\",\"nodeId\":\"normal\",\"children\":[]},\"finally\":{\"kind\":\"Sequence\",\"nodeId\":\"finally\",\"children\":[]}}],\"selection\":[{\"selectionId\":\"native.row\",\"caseId\":\"native.case\",\"inputs\":{}}]}";
            const string yaml = "format: upilot.flow\nschemaVersion: 2\nname: native\nbudget: {totalMs: 500000}\ncaseDefinitions:\n  - caseId: native.case\n    normal: {kind: Sequence, nodeId: normal, children: []}\n    finally: {kind: Sequence, nodeId: finally, children: []}\nselection:\n  - selectionId: native.row\n    caseId: native.case\n    inputs: {}\n";
            var result = await Validate(new FlowSourceValidationRequest { sourceFormat = format,
                sourceText = format == "json" ? json.Insert(1, "\"subtitle\":\"  原生测试 😀  \",")
                    .Replace("\"caseId\":\"native.case\",\"normal\"", "\"caseId\":\"native.case\",\"subtitle\":\"  原生用例  \",\"normal\"")
                    .Replace("\"selectionId\":\"native.row\"", "\"subtitle\":\"  原生数据行  \",\"selectionId\":\"native.row\"")
                    : (yaml + "subtitle: '  原生测试 😀  '\n").Replace("    normal:", "    subtitle: '  原生用例  '\n    normal:")
                    .Replace("    inputs:", "    subtitle: '  原生数据行  '\n    inputs:") });
            Assert.That(result.ok, Is.True, Diagnostics(result));
            Assert.That(result.document.subtitle, Is.EqualTo("原生测试 😀"));
            Assert.That(result.document.caseIds, Is.EqualTo(new[] { "native.case" }));
            Assert.That(result.compiledPlan.Cases.Single().CaseId, Is.EqualTo("native.case"));
            Assert.That(result.document.selection.Single().selectionId, Is.EqualTo("native.row"));
            Assert.That(result.document.cases.Single().subtitle, Is.EqualTo("原生用例"));
            Assert.That(result.document.selection.Single().subtitle, Is.EqualTo("原生数据行"));
            Assert.That(result.compiledPlan.Subtitle, Is.EqualTo("原生测试 😀"));
            Assert.That(result.compiledPlan.Cases.Single().Subtitle, Is.EqualTo("原生用例"));
            Assert.That(result.compiledPlan.Suite.Selection.Single().Subtitle, Is.EqualTo("原生数据行"));
            Assert.That(FlowManagementWindow.AcceptedCaseTitle(result.compiledPlan, "native.case", "native.row"),
                Is.EqualTo("原生用例 / 原生数据行"));
        }

        // Empty policy fixtures use explicit local timeouts, independent of project defaults.
        private static FlowSourceValidationRequest SuitePolicySource(bool? policy) => new() {
            sourceFormat = "json",
            sourceText = "{\"format\":\"upilot.flow\",\"schemaVersion\":2,\"budget\":{\"totalMs\":180000},"
                + "\"caseDefinitions\":[{\"caseId\":\"case\",\"caseTimeoutMs\":1000,\"finallyTimeoutMs\":1000,\"normal\":{\"kind\":\"Sequence\",\"nodeId\":\"normal\",\"children\":[]},"
                + "\"finally\":{\"kind\":\"Sequence\",\"nodeId\":\"finally\",\"children\":[]}}],"
                + "\"selection\":[{\"selectionId\":\"row\",\"caseId\":\"case\",\"inputs\":{}}]"
                + (policy.HasValue ? ",\"continueOnCaseFailure\":" + (policy.Value ? "true" : "false") : "") + "}"
        };

        private static async Task<FlowSourceValidationResult> ValidateSuitePolicies(bool? first, bool? second)
        {
            try { return await FlowExecutionService.ValidateFlowSourceSetAsync(new[] { SuitePolicySource(first), SuitePolicySource(second) }); }
            catch (OperationCanceledException error)
            { Assert.Fail("Unexpected source-set validation cancellation: " + error); throw; }
        }

        [TestCase(null, null, true)]
        [TestCase(null, true, true)]
        [TestCase(true, null, true)]
        [TestCase(false, false, false)]
        public async Task SourceSetCombinesMatchingEffectiveSuitePolicies(bool? first, bool? second, bool expected)
        {
            var result = await ValidateSuitePolicies(first, second);
            Assert.That(result.ok, Is.True, Diagnostics(result));
            Assert.That(result.compiledPlan.Suite.ContinueOnCaseFailure, Is.EqualTo(expected));
            Assert.That(result.compiledPlan.Suite.Selection, Has.Count.EqualTo(2));
        }

        [TestCase(null, false)]
        [TestCase(false, null)]
        [TestCase(true, false)]
        public async Task SourceSetPreservesExplicitStopPolicyConflicts(bool? first, bool? second)
        {
            // Identical terminal failures are deduplicated until their diagnostic scope closes.
            Logger.CloseDiagnostics("");
            try
            {
                LogAssert.Expect(LogType.Error, new Regex("Selected Flow sources could not be composed"));
                var result = await ValidateSuitePolicies(first, second);
                Assert.That(result.ok, Is.False);
                Assert.That(result.diagnostics.Any(item => item.code == "FLOW_SOURCE_SET_POLICY_CONFLICT"
                    && item.path == "continueOnCaseFailure"), Is.True, Diagnostics(result));
            }
            finally { Logger.CloseDiagnostics(""); }
        }

        [Test]
        public async Task RunnerSelectionCompilesOnlyItsCaseDefinitions()
        {
            const string sourcePath = "Packages/io.github.codingriver.upilot.tests/Tests/Flow/Suites/UIToolkit/UIToolkit-Editor.flow.json";
            string source = File.ReadAllText(FlowSourcePaths.Capture().Resolve(sourcePath));
            string projected = FlowExecutionService.ProjectRunnerChoices(source, new[] { "form/default", "cross-window/default" }, null);
            var result = await Validate(new FlowSourceValidationRequest {
                sourceFormat = "json",
                sourceText = projected
            });
            Assert.That(result.ok && result.executionSupported, Is.True, Diagnostics(result));
            Assert.That(result.document.selection, Has.Length.EqualTo(2));
            Assert.That(result.compiledPlan.Cases.Select(item => item.CaseId), Is.EqualTo(new[] { "form", "cross-window" }));
            Assert.That(result.compiledPlan.Suite.FixtureGroups.Single().SelectionIds,
                Is.EqualTo(new[] { "form/default", "cross-window/default" }));
        }

        [Test]
        public async Task RunnerNativeSelectionDoesNotExpandAnUnselectedStepGroup()
        {
            var request = SuitePolicySource(null);
            request.sourceText = request.sourceText
                .Replace("\"caseDefinitions\":[", "\"caseDefinitions\":[{\"caseId\":\"unselected\","
                    + "\"normal\":{\"kind\":\"StepGroup\",\"nodeId\":\"unselected-group\","
                    + "\"path\":\"Assets/UPilotMissingUnselected.stepgroup.json\"},"
                    + "\"finally\":{\"kind\":\"Sequence\",\"nodeId\":\"unselected-finally\",\"children\":[]}},")
                .Replace("\"selection\":[", "\"selection\":[{\"selectionId\":\"unselected-row\",\"caseId\":\"unselected\",\"inputs\":{}},");
            request.sourceText = FlowExecutionService.ProjectRunnerChoices(request.sourceText, new[] { "row" }, null);
            var result = await Validate(request);
            Assert.That(result.ok, Is.True, Diagnostics(result));
            Assert.That(result.document.caseIds, Is.EqualTo(new[] { "case" }));
            Assert.That(result.compiledPlan.Cases.Single().CaseId, Is.EqualTo("case"));
        }
    }
}
