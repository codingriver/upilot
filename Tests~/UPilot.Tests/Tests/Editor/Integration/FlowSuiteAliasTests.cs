using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests
{
    [Parallelizable(ParallelScope.None)]
    public sealed class FlowSuiteAliasTests
    {
        private static string Json(string field) => "{\"format\":\"upilot.flow\",\"schemaVersion\":2,\"name\":\"alias\",\"budget\":{\"totalMs\":500000},"
            + "\"caseDefinitions\":[{\"caseId\":\"case\",\"subtitle\":\"登录检查\",\"parametersSchema\":{\"type\":\"object\",\"properties\":{\"role\":{\"type\":\"string\"}}},\"parameterDefaults\":{\"role\":\"默认\"},"
            + "\"normal\":{\"kind\":\"Sequence\",\"nodeId\":\"normal\",\"children\":[]},\"finally\":{\"kind\":\"Sequence\",\"nodeId\":\"finally\",\"children\":[]}}],"
            + "\"" + field + "\":[{\"selectionId\":\"admin\",\"subtitle\":\"管理员\",\"caseId\":\"case\",\"inputs\":{\"role\":\"管理员\"}},{\"selectionId\":\"guest\",\"caseId\":\"case\",\"inputs\":{}}]}";
        private static string Yaml(string field, string role = "管理员") => "format: upilot.flow\nschemaVersion: 2\nname: alias\nbudget: {totalMs: 500000}\ncaseDefinitions:\n  - caseId: case\n    parametersSchema: {type: object, properties: {role: {type: string}}}\n    parameterDefaults: {role: 默认}\n    normal: {kind: Sequence, nodeId: normal, children: []}\n    finally: {kind: Sequence, nodeId: finally, children: []}\n"
            + field + ":\n  - selectionId: admin\n    caseId: case\n    inputs: {role: " + role + "}\n  - selectionId: guest\n    caseId: case\n    inputs: {}\n";
        private static async Task<FlowSourceValidationResult> Validate(string format, string text, string[] ids = null)
        {
            try { return await FlowExecutionService.ValidateFlowSourceAsync(new FlowSourceValidationRequest { sourceFormat = format, sourceText = text, selectionIds = ids }); }
            catch (OperationCanceledException error) { Assert.Fail("Unexpected cancellation: " + error); throw; }
        }
        private static void Passed(FlowSourceValidationResult result) => Assert.That(result.ok, Is.True,
            string.Join(";", result.diagnostics.Select(d => d.code + ": " + d.message)));

        [TestCase("json")]
        [TestCase("yaml")]
        public async Task AliasValidationAndReorderedSelectionPreserveSemantics(string format)
        {
            string Source(string field) => format == "json" ? Json(field) : Yaml(field);
            var legacy = await Validate(format, Source("selection"), new[] { "guest", "admin" });
            var suite = await Validate(format, Source("suite"), new[] { "guest", "admin" });
            Passed(legacy); Passed(suite);
            Assert.That(suite.planHash, Is.EqualTo(legacy.planHash));
            Assert.That(suite.compiledPlan.Suite.Selection.Select(row => row.SelectionId), Is.EqualTo(new[] { "guest", "admin" }));
            Assert.That(suite.compiledPlan.Suite.Selection.First().InputsJson, Is.EqualTo("{\"role\":\"默认\"}"));
            Assert.That(suite.document.selection.Select(row => row.selectionId), Is.EqualTo(new[] { "admin", "guest" }));
            if (format == "yaml")
            {
                var map = FlowStepJsonCodec.ParseObject(suite.compiledPlan.SourceMapJson);
                Assert.That(FlowSchemaApi.Property(FlowSchemaApi.Property(map, "selection[0]"), "line")?.Value,
                    Is.EqualTo("15"), "Runtime/history lookup uses the canonical selection index.");
            }
        }

        [TestCase("suite")]
        [TestCase("selection")]
        public async Task YamlInputErrorsKeepAuthoredCoordinatesAfterReordering(string field)
        {
            Logger.CloseDiagnostics("");
            try
            {
                LogAssert.Expect(LogType.Error, new Regex("Plan validation rejected"));
                var result = await Validate("yaml", Yaml(field, "42"), new[] { "guest", "admin" });
                Assert.That(result.ok, Is.False);
                var error = result.diagnostics.First(d => d.severity == "error");
                Assert.That(error.path, Is.EqualTo(field + "[1].inputs.role"));
                Assert.That(error.line, Is.EqualTo(14));
                Assert.That(error.column, Is.GreaterThan(0));
            }
            finally { Logger.CloseDiagnostics(""); }
        }

        [Test]
        public async Task YamlAliasConflictKeepsDefinitionLocation()
        {
            Logger.CloseDiagnostics("");
            try
            {
                LogAssert.Expect(LogType.Error, new Regex("Source validation failed: FLOW_SUITE_ALIAS_CONFLICT"));
                var result = await Validate("yaml", Yaml("suite") + "selection: null\n");
                Assert.That(result.ok, Is.False);
                Assert.That(result.diagnostics.Single().code, Is.EqualTo("FLOW_SUITE_ALIAS_CONFLICT"));
                Assert.That(result.diagnostics.Single().path, Is.EqualTo("suite"));
                Assert.That(result.diagnostics.Single().line, Is.EqualTo(12));
            }
            finally { Logger.CloseDiagnostics(""); }
        }

        [Test]
        public void PreviewAndSplitSupportSuiteWithoutExecutingCases()
        {
            var preview = FlowExecutionService.DescribeFlowSourcePreview(Json("suite"), false, CancellationToken.None);
            Assert.That(preview.cases.Single().title, Is.EqualTo("登录检查"));
            Assert.That(preview.document.selection.First().subtitle, Is.EqualTo("管理员"));
            Assert.That(preview.document.selection, Has.Length.EqualTo(2));
            var units = FlowExecutionService.SplitRunnerNativeUnits(Json("suite"), new[] { "guest", "admin" });
            Assert.That(units, Has.Length.EqualTo(2));
            Assert.That(FlowExecutionService.DescribeFlowSourcePreview(units[0].Json, false, CancellationToken.None)
                .document.selection.Single().selectionId, Is.EqualTo("guest"));
            Assert.Throws<FlowArgumentValidationException>(() => FlowExecutionService.DescribeFlowSourcePreview(
                Json("suite").Insert(1, "\"selection\":null,"), false, CancellationToken.None));
            var incomplete = FlowExecutionService.DescribeFlowSourcePreview("{\"caseDefinitions\":[{\"caseId\":\"draft\"}]}", false, CancellationToken.None);
            Assert.That(incomplete.cases.Single().caseId, Is.EqualTo("draft"));
        }

        [Test]
        public async Task StepGroupParametersUseSuiteInputOverrides()
        {
            string project = Path.Combine(Path.GetTempPath(), "upilot-suite-alias-" + Guid.NewGuid().ToString("N"));
            try
            {
                await Task.Run(() => {
                    Directory.CreateDirectory(Path.Combine(project, "Assets"));
                    File.WriteAllText(Path.Combine(project, "Assets", "role.stepgroup.json"),
                        "{\"schema\":\"upilot.flow.stepgroup\",\"schemaVersion\":1,\"parametersSchema\":{\"type\":\"object\",\"properties\":{\"role\":{\"type\":\"string\"}},\"required\":[\"role\"]},\"steps\":[]}");
                    foreach (string field in new[] { "suite", "selection" })
                    {
                        var root = FlowStepJsonCodec.ParseObject(Json(field));
                        var definition = FlowSchemaApi.Property(root, "caseDefinitions").Elements().Single();
                        FlowSchemaApi.Property(definition, "parameterDefaults").Remove();
                        FlowSuiteSource.Read(root, out _).Elements().Last().Remove();
                        FlowStepJsonCodec.SetProperty(definition, "normal", FlowStepJsonCodec.ParseObject(
                            "{\"kind\":\"StepGroup\",\"nodeId\":\"group\",\"path\":\"Assets/role.stepgroup.json\",\"bindings\":{\"role\":{\"input\":{\"name\":\"role\"}}}}"));
                        string expanded = new FlowStepGroupExpander(project).Expand(FlowStepJsonCodec.WriteJson(root));
                        Assert.That(expanded, Does.Contain("Sequence"));
                        var row = FlowSuiteSource.Read(root, out _).Elements().Single();
                        FlowStepJsonCodec.SetProperty(row, "inputs", FlowStepJsonCodec.ParseObject("{}"));
                        var error = Assert.Throws<FlowArgumentValidationException>(() =>
                            new FlowStepGroupExpander(project).Expand(FlowStepJsonCodec.WriteJson(root)));
                        Assert.That(error.Code, Is.EqualTo("FLOW_STEPGROUP_INPUT_UNBOUND"));
                    }
                });
            }
            catch (OperationCanceledException error) { Assert.Fail("Unexpected cancellation: " + error); }
            finally { await Task.Run(() => { if (Directory.Exists(project)) Directory.Delete(project, true); }); }
        }

        [Test]
        public async Task MixedAliasesComposeAndRunnerPolicyAcceptsSuite()
        {
            try
            {
                var merged = await FlowExecutionService.ValidateFlowSourceSetAsync(new[] {
                    new FlowSourceValidationRequest { sourceFormat = "json", sourceText = Json("selection"), selectionIds = new[] { "guest" } },
                    new FlowSourceValidationRequest { sourceFormat = "yaml", sourceText = Yaml("suite"), selectionIds = new[] { "admin" } } });
                Passed(merged);
                Assert.That(merged.compiledPlan.Suite.Selection.Select(row => row.SelectionId), Is.EqualTo(new[] { "file0000_guest", "file0001_admin" }));
                var policy = FlowExecutionService.CaptureFlowRunnerPolicy(1);
                var runner = await FlowExecutionService.ValidateFlowSourceForRunnerAsync(new FlowSourceValidationRequest {
                    sourceFormat = "json", sourceText = Json("suite") }, policy, CancellationToken.None);
                Passed(runner);
                Assert.That(runner.compiledPlan.Suite.Selection, Has.Count.EqualTo(2));
            }
            catch (OperationCanceledException error) { Assert.Fail("Unexpected cancellation: " + error); }
        }
    }
}
