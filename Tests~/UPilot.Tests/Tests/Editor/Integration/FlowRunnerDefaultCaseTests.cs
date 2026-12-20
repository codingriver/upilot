using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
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
    public sealed class FlowRunnerDefaultCaseTests
    {
        private static string Case(string id) => "{\"caseId\":\"" + id + "\",\"subtitle\":\"用例" + id
            + "\",\"caseTimeoutMs\":1000,\"finallyTimeoutMs\":1000,"
            + "\"parametersSchema\":{\"type\":\"object\",\"properties\":{\"role\":{\"type\":\"string\"}},\"required\":[\"role\"]},"
            + "\"parameterDefaults\":{\"role\":\"默认\"},\"normal\":{\"kind\":\"Sequence\",\"nodeId\":\"" + id + "-normal\",\"children\":[]},"
            + "\"finally\":{\"kind\":\"Sequence\",\"nodeId\":\"" + id + "-finally\",\"children\":[]}}";
        private static string Plan(string field = "suite") => "{\"format\":\"upilot.flow\",\"schemaVersion\":2,\"name\":\"defaults\",\"budget\":{\"totalMs\":500000},"
            + "\"caseDefinitions\":[" + Case("one") + "," + Case("two") + "]"
            + (field == null ? "" : ",\"" + field + "\":[{\"selectionId\":\"admin\",\"caseId\":\"one\",\"subtitle\":\"管理员\",\"inputs\":{\"role\":\"覆盖\"}}]") + "}";
        private static FlowSourceSelectionSummary[] Rows(string json) => FlowExecutionService.DescribeFlowSourcePreview(json, false, default).document.selection;
        private static async Task<FlowSourceValidationResult> Validate(string json)
        {
            try { return await FlowExecutionService.ValidateFlowSourceAsync(new FlowSourceValidationRequest { sourceFormat = "json", sourceText = json }); }
            catch (OperationCanceledException error) { Assert.Fail("Unexpected validation cancellation: " + error); throw; }
        }

        [TestCase("suite")]
        [TestCase("selection")]
        [TestCase(null)]
        public async Task DefaultCaseUsesDefaultsAndFileScopeUsesAuthoredSuiteWhenPresent(string field)
        {
            string source = Plan(field);
            string defaults = FlowExecutionService.ProjectRunnerChoices(source, Array.Empty<string>(), new[] { "one" });
            Assert.That(Rows(defaults).Select(row => row.selectionId), Is.EqualTo(new[] { "case-default:one" }));
            var result = await Validate(defaults);
            Assert.That(result.ok, Is.True, string.Join(";", result.diagnostics.Select(d => d.message)));
            Assert.That(result.compiledPlan.Suite.Selection.Single().InputsJson, Is.EqualTo("{\"role\":\"默认\"}"));
            string file = FlowExecutionService.ProjectRunnerChoices(source, null, null);
            Assert.That(Rows(file).Select(row => row.selectionId), Is.EqualTo(field == null
                ? new[] { "case-default:one", "case-default:two" } : new[] { "admin" }));
            var fileResult = await Validate(file);
            Assert.That(fileResult.ok, Is.True, string.Join(";", fileResult.diagnostics.Select(d => d.message)));
            Assert.That(fileResult.compiledPlan.Suite.Selection.First().InputsJson,
                Is.EqualTo(field == null ? "{\"role\":\"默认\"}" : "{\"role\":\"覆盖\"}"));
            Assert.That(source, Is.EqualTo(Plan(field)), "Projection must not mutate the source definition.");
        }

        [Test]
        public void MixedChoicesKeepDefaultAndConfiguredRunsDistinctAndAvoidAuthoredIdCollisions()
        {
            string source = Plan().Replace("\"selectionId\":\"admin\"", "\"selectionId\":\"case-default:one\"");
            var file = FlowExecutionService.PresentationFile("Assets/collision.flow.json",
                FlowExecutionService.DescribeFlowSourcePreview(source, false, default));
            var tree = FlowManagementWindow.BuildCatalogTree(file);
            Assert.That(tree.Children.Concat(FlowManagementWindow.BuildCatalogTree(file, FlowManagementWindow.CatalogViewMode.Suites).Children).Select(item => item.Key).Distinct().Count(), Is.EqualTo(3));
            string id = tree.Children.First(item => item.DefaultCase && item.CaseId == "one").SelectionId;
            Assert.That(id, Is.Not.EqualTo("case-default:one"));
            string projected = FlowExecutionService.ProjectRunnerChoices(source, new[] { "case-default:one" }, new[] { "one" });
            Assert.That(Rows(projected).Select(row => row.selectionId), Is.EqualTo(new[] { id, "case-default:one" }));
            Assert.That(Rows(projected).Select(row => row.inputsJson), Is.EqualTo(new[] { "{}", "{\"role\":\"覆盖\"}" }));
            string fileAndDefault = FlowExecutionService.ProjectRunnerChoices(Plan(), null, new[] { "one" });
            Assert.That(Rows(fileAndDefault).Select(row => row.selectionId), Is.EqualTo(new[] { "case-default:one", "admin" }));
            string noSuite = FlowExecutionService.ProjectRunnerChoices(Plan(null), null, new[] { "one" });
            Assert.That(Rows(noSuite).Select(row => row.selectionId), Is.EqualTo(new[] { "case-default:one", "case-default:two" }));
        }

        [Test]
        public void EmptySuiteUsesAllDefaultsButMalformedOrAmbiguousSuiteIsRejected()
        {
            var root = FlowStepJsonCodec.ParseObject(Plan());
            FlowSuiteSource.Read(root, out _).RemoveNodes();
            Assert.That(Rows(FlowExecutionService.ProjectRunnerChoices(FlowStepJsonCodec.WriteJson(root), null, null)).Length, Is.EqualTo(2));
            foreach (string value in new[] { "null", "{}", "42" })
                Assert.Throws<FormatException>(() => FlowExecutionService.ProjectRunnerChoices(
                    Plan(null).Insert(1, "\"suite\":" + value + ","), null, null));
            Assert.Throws<FlowArgumentValidationException>(() => FlowExecutionService.ProjectRunnerChoices(
                Plan().Insert(1, "\"selection\":[],"), Array.Empty<string>(), new[] { "one" }));
        }

        [TestCase("")]
        [TestCase("missing")]
        public void MissingOrBlankCaseCannotTurnIntoWholeSourceRun(string id)
        {
            Assert.Throws<FlowArgumentValidationException>(() => FlowExecutionService.ProjectRunnerChoices(
                Plan(), Array.Empty<string>(), new[] { id }));
            Assert.Throws<FlowArgumentValidationException>(() => FlowExecutionService.ProjectRunnerChoices(
                Plan(), Array.Empty<string>(), new[] { "one", "one" }));
            Assert.Throws<FlowArgumentValidationException>(() => FlowExecutionService.ProjectRunnerChoices(
                Plan(), Array.Empty<string>(), null));
        }

        [Test]
        public async Task IncompleteDefaultParametersFailNormalValidationWithoutBorrowingSuiteOverrides()
        {
            Logger.CloseDiagnostics("");
            try
            {
                string source = Plan().Replace("\"parameterDefaults\":{\"role\":\"默认\"}", "\"parameterDefaults\":{}");
                LogAssert.Expect(LogType.Error, new Regex("Plan validation rejected"));
                var result = await Validate(FlowExecutionService.ProjectRunnerChoices(source, Array.Empty<string>(), new[] { "one" }));
                Assert.That(result.ok, Is.False);
                Assert.That(result.diagnostics.Any(item => item.severity == "error"), Is.True);
                var configured = await Validate(FlowExecutionService.ProjectRunnerChoices(source, new[] { "admin" }, null));
                Assert.That(configured.ok, Is.True, string.Join(";", configured.diagnostics.Select(d => d.message)));
            }
            finally { Logger.CloseDiagnostics(""); }
        }

        private static int _builds;
        public static string BuildDefaults() { _builds++; return Plan(); }
        private static FlowPlanSourceDiscovery Discovery() => new(new[] {
            new KeyValuePair<MethodInfo, FlowPlanSourceAttribute>(typeof(FlowRunnerDefaultCaseTests).GetMethod(nameof(BuildDefaults)),
                new FlowPlanSourceAttribute("runner-default-case-tests"))
        });

        [TestCase("json", FlowPreparationTiming.BeforeRun)]
        [TestCase("json", FlowPreparationTiming.BeforeCase)]
        [TestCase("yaml", FlowPreparationTiming.BeforeRun)]
        [TestCase("yaml", FlowPreparationTiming.BeforeCase)]
        [TestCase("csharp", FlowPreparationTiming.BeforeRun)]
        [TestCase("csharp", FlowPreparationTiming.BeforeCase)]
        public async Task PreparationUsesDefaultChoiceForJsonYamlAndCSharpAtTheChosenBoundary(string format, FlowPreparationTiming timing)
        {
            string relative = "Assets/flow-default-case-" + Guid.NewGuid().ToString("N") + ".flow." + format;
            string absolute = Path.Combine(Path.GetFullPath(Path.Combine(Application.dataPath, "..")), relative);
            string source = Plan(); // JSON is also valid native YAML; the YAML importer is selected by sourceFormat.
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            long deadline = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 60000;
            _builds = 0;
            try
            {
                var file = FlowExecutionService.PresentationFile(relative, FlowExecutionService.DescribeFlowSourcePreview(source, false, default));
                file.sourceFormat = format;
                if (format == "csharp") { file.csharpSource = Discovery().Catalog().Single(); file.sourcePath = file.csharpSource.sourceKey; }
                else await Task.Run(() => File.WriteAllText(absolute, source));
                var batch = await FlowExecutionService.FreezeRunnerSourceBatchAsync("default-case-preparation", new[] { file },
                    new[] { Array.Empty<string>() }, timing, timing, FlowExecutionService.CaptureFlowRunnerPolicy(1),
                    deadline, 60000, null, cancellation.Token, Discovery, new[] { new[] { "one" } });
                var item = batch.items.Single();
                Assert.That(item.preparedPlan != null, Is.EqualTo(timing == FlowPreparationTiming.BeforeRun));
                Assert.That(_builds, Is.EqualTo(format == "csharp" && timing == FlowPreparationTiming.BeforeRun ? 1 : 0));
                var plan = item.preparedPlan ?? await FlowExecutionService.PrepareRunnerSourceItemAsync(item.payloadJson, null, cancellation.Token, Discovery);
                var root = FlowStepJsonCodec.ParseObject(plan.canonicalJson);
                var row = FlowSuiteSource.Read(root, out _).Elements().Single();
                Assert.That(FlowSchemaApi.Property(row, "selectionId").Value, Is.EqualTo("case-default:one"));
                Assert.That(FlowSchemaApi.Property(FlowSchemaApi.Property(row, "inputs"), "role").Value, Is.EqualTo("默认"));
                Assert.That(plan.sourceMapJson, Does.Contain(file.sourcePath.Replace("\\", "\\\\")));
                if (format == "csharp") Assert.That(_builds, Is.EqualTo(1));
                else Assert.That(await Task.Run(() => File.ReadAllText(absolute)), Is.EqualTo(source));
            }
            catch (OperationCanceledException error) { Assert.Fail("Default preparation exceeded its original deadline: " + error); }
            finally { if (format != "csharp") await Task.Run(() => { File.Delete(absolute); File.Delete(absolute + ".meta"); }); }
        }

        [Test]
        public async Task DefaultCaseCompletesThroughTheProductionRunnerWithoutRunningItsSuiteSibling()
        {
            string relative = "Assets/flow-default-run-" + Guid.NewGuid().ToString("N") + ".flow.json";
            string absolute = Path.Combine(Path.GetFullPath(Path.Combine(Application.dataPath, "..")), relative);
            string operation = "default-case-run-" + Guid.NewGuid().ToString("N"), batchId = null;
            var deadline = DateTime.UtcNow.AddSeconds(90);
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(75));
            try
            {
                Assert.That(FlowExecutionService.GetCurrentSnapshot().busy, Is.False);
                await Task.Run(() => File.WriteAllText(absolute, Plan()));
                var batch = await FlowExecutionService.StartRunnerSourceBatchAsync(operation,
                    new[] { new FlowSourceCatalogFile { sourcePath = relative, sourceFormat = "json" } },
                    new[] { Array.Empty<string>() }, null, cancellation.Token, defaultCaseIds: new[] { new[] { "one" } });
                batchId = batch.batchId;
                while (!batch.terminal || batch.reportOutcome == "Pending")
                {
                    Assert.That(DateTime.UtcNow, Is.LessThan(deadline.AddSeconds(-15)), "Default Case run exceeded its observation deadline.");
                    await Task.Delay(25);
                    batch = FlowExecutionService.GetCurrentSnapshot().sourceBatch;
                    Assert.That(batch?.batchId, Is.EqualTo(batchId));
                }
                Assert.That(batch.status, Is.EqualTo("Succeeded"), JsonUtility.ToJson(batch));
                Assert.That(batch.items.Length, Is.EqualTo(1));
                Assert.That(batch.reportOutcome, Is.EqualTo("Written"));
                var snapshot = FlowExecutionService.GetCurrentSnapshot();
                Assert.That(snapshot.suite.caseRuns.Single().rowId, Is.EqualTo("case-default:one"));
                Assert.That(snapshot.acceptedPlan.Suite.Selection.Single().InputsJson, Is.EqualTo("{\"role\":\"默认\"}"));
                Assert.That(await Task.Run(() => File.ReadAllText(absolute)), Is.EqualTo(Plan()));
            }
            catch (OperationCanceledException error) { Assert.Fail("Unexpected default run cancellation: " + error); }
            finally
            {
                var current = FlowExecutionService.GetCurrentSnapshot().sourceBatch;
                if (batchId != null && current?.batchId == batchId && !current.terminal)
                {
                    FlowExecutionService.CancelRunnerSourceBatch(batchId);
                    while (DateTime.UtcNow < deadline && FlowExecutionService.GetCurrentSnapshot().busy) await Task.Delay(25);
                }
                await Task.Run(() => { File.Delete(absolute); File.Delete(absolute + ".meta"); });
            }
        }
    }
}
