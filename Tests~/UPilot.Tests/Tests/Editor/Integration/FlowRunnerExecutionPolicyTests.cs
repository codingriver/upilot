using System;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using CodingRiver.UPilot.Flow;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests
{
    [Parallelizable(ParallelScope.None)]
    public sealed class FlowRunnerExecutionPolicyTests
    {
        // Empty policy fixtures use explicit local timeouts, independent of project defaults.
        private const string Native = "{\"format\":\"upilot.flow\",\"schemaVersion\":2,\"budget\":{\"totalMs\":360000},"
            + "\"continueOnCaseFailure\":false,\"requirements\":{\"editorModes\":[\"EditMode\"]},"
            + "\"caseDefinitions\":[{\"caseId\":\"case\",\"caseTimeoutMs\":1000,\"finallyTimeoutMs\":1000,\"normal\":{\"kind\":\"Sequence\",\"nodeId\":\"normal\",\"children\":[]},"
            + "\"finally\":{\"kind\":\"Sequence\",\"nodeId\":\"finally\",\"children\":[]}}],"
            + "\"selection\":[{\"selectionId\":\"first\",\"caseId\":\"case\",\"inputs\":{}},{\"selectionId\":\"second\",\"caseId\":\"case\",\"inputs\":{}}]}";
        private const string NativeYaml = "format: upilot.flow\nschemaVersion: 2\nbudget: {totalMs: 180000}\ncontinueOnCaseFailure: false\n"
            + "caseDefinitions:\n  - caseId: case\n    caseTimeoutMs: 1000\n    finallyTimeoutMs: 1000\n    normal: {kind: Sequence, nodeId: normal, children: []}\n"
            + "    finally: {kind: Sequence, nodeId: finally, children: []}\nselection:\n  - {selectionId: first, caseId: case, inputs: {}}\n";
        private const string Concise = "schemaVersion: 2\nname: runner-policy\nsteps:\n  - action: wait\n    duration: 10ms\n";
        private string _operationBefore, _suiteBefore;

        [TestCase(false)]
        [TestCase(true)]
        public async Task NativeHistoryUsesAcceptedPlanDespiteEmptyLegacyProjection(bool materializedLegacyPlan)
        {
            var validation = await Validate(Native, Policy());
            Assert.That(validation.ok, Is.True, Diagnostics(validation));
            var hash = new string('a', 64);
            var item = new FlowStepSuiteCaseResult {
                caseId = "case", rowId = "first", caseInstanceId = "instance", runId = "history-run",
                status = "Succeeded", originalStatus = "Succeeded", summarySha256 = hash,
                reportDirectory = "reports/case", artifacts = new[] { new FlowReportArtifact {
                    kind = "summary", instanceId = "instance/", path = "reports/case/summary.json",
                    projectRelativePath = "reports/case/summary.json", sha256 = hash, bytes = 100 }
                }
            };
            var suite = new FlowStepSuiteRun {
                operationId = "history-operation", suiteRunId = "history-suite", planHash = validation.planHash,
                caseRuns = new[] { item }, plan = materializedLegacyPlan ? new FlowStepSuitePlan() : null
            };
            var request = FlowManagementWindow.CreateHistoryRequest(suite, item, "project", validation.compiledPlan);
            Assert.That(request.native, Is.True);
            Assert.That(request.planHash, Is.EqualTo(validation.planHash));
            Assert.That(request.runId, Is.EqualTo(item.runId));
            Assert.That(request.steps, Is.Empty);
            suite.planHash = "different-plan";
            Assert.Throws<System.IO.InvalidDataException>(() =>
                FlowManagementWindow.CreateHistoryRequest(suite, item, "project", validation.compiledPlan));
            suite.planHash = validation.planHash;
            item.rowId = "different-selection";
            Assert.Throws<System.IO.InvalidDataException>(() =>
                FlowManagementWindow.CreateHistoryRequest(suite, item, "project", validation.compiledPlan));
        }

        [SetUp]
        public void SetUp()
        {
            var before = FlowExecutionService.GetCurrentSnapshot();
            _operationBefore = before.run?.operationId; _suiteBefore = before.suite?.suiteRunId;
            Logger.CloseDiagnostics("");
        }

        [TearDown]
        public void TearDown()
        {
            Logger.CloseDiagnostics("");
            var after = FlowExecutionService.GetCurrentSnapshot();
            Assert.That(after.run?.operationId, Is.EqualTo(_operationBefore), "Validation must not start an execution.");
            Assert.That(after.suite?.suiteRunId, Is.EqualTo(_suiteBefore));
        }

        // Detached options: tests never edit or save the user's project settings.
        private static FlowRunnerExecutionPolicy Policy(int sources = 1, bool continueCases = true, bool continueSteps = false,
            bool pause = false, Action<XElement> configure = null)
        {
            var captured = FlowExecutionService.CaptureFlowRunnerPolicy(sources);
            var values = FlowStepJsonCodec.ParseObject(captured.RunOptionsJson);
            Put(values, "StopOnFirstFailure", !continueCases);
            Put(values, "ContinueOnStepFailure", continueSteps);
            Put(values, "DebugOnFailure", pause);
            configure?.Invoke(values);
            return new FlowRunnerExecutionPolicy(captured.ProjectDefaultsJson, captured.ConfigurationIdentity,
                FlowStepJsonCodec.WriteJson(values), continueCases);
        }

        private static void Put(XElement root, string name, bool value) => FlowStepJsonCodec.SetProperty(root, name,
            new XElement("root", new XAttribute("type", "boolean"), value ? "true" : "false"));

        private static string Diagnostics(FlowSourceValidationResult result) => string.Join("\n", result.diagnostics.Select(d => d.code + ": " + d.message));

        private static async Task<FlowSourceValidationResult> Validate(string text, FlowRunnerExecutionPolicy policy,
            string format = "json", string[] selected = null)
        {
            try { return await FlowExecutionService.ValidateFlowSourceForRunnerAsync(new FlowSourceValidationRequest {
                sourceText = text, sourceFormat = format, selectionIds = selected }, policy, CancellationToken.None); }
            catch (OperationCanceledException error) { Assert.Fail("Unexpected validation cancellation: " + error); throw; }
        }

        private static async Task<FlowSourceValidationResult> Combine(params FlowSourceValidationResult[] sources)
        {
            try { return await FlowExecutionService.ValidateFlowSourceResultsAsync(sources, CancellationToken.None); }
            catch (OperationCanceledException error) { Assert.Fail("Unexpected composition cancellation: " + error); throw; }
        }

        private static void AssertPolicy(FlowSourceValidationResult result, bool continueCases, bool continueSteps, bool pause)
        {
            Assert.That(result.ok, Is.True, Diagnostics(result));
            Assert.That(result.started, Is.False);
            Assert.That(result.compiledPlan.Suite.ContinueOnCaseFailure, Is.EqualTo(continueCases));
            var policy = result.compiledPlan.ExecutionPolicy;
            Assert.That(policy, Is.Not.Null);
            Assert.That(policy.RunOptions.StopOnFirstFailure, Is.EqualTo(!continueCases));
            Assert.That(policy.RunOptions.ContinueOnStepFailure, Is.EqualTo(continueSteps));
            Assert.That(policy.RunOptions.DebugOnFailure, Is.EqualTo(pause));
            Assert.That(policy.SourceGroups.SelectMany(g => g.SelectionIds),
                Is.EqualTo(result.compiledPlan.Suite.Selection.Select(row => row.SelectionId)));
            Assert.That(result.planHash, Is.EqualTo(result.compiledPlan.PlanHash));
        }

        [Test]
        public void CaptureReadsRunnerSettingsAndRealProjectIdentity()
        {
            var captured = FlowExecutionService.CaptureFlowRunnerPolicy(3);
            var settings = UPilotFlowProjectSettings.instance;
            var options = FlowStepJsonCodec.ParseObject(captured.RunOptionsJson);
            Assert.That(captured.ContinueOnCaseFailure, Is.EqualTo(settings.RunnerContinueOnCaseFailure));
            Assert.That(FlowSchemaApi.Property(options, "StopOnFirstFailure").Value, Is.EqualTo(settings.RunnerContinueOnCaseFailure ? "false" : "true"));
            Assert.That(FlowSchemaApi.Property(options, "ContinueOnStepFailure").Value, Is.EqualTo(settings.RunnerContinueOnStepFailure ? "true" : "false"));
            Assert.That(FlowSchemaApi.Property(options, "DebugOnFailure").Value, Is.EqualTo(settings.RunnerDebugOnFailure ? "true" : "false"));
            Assert.That(FlowSchemaApi.Property(options, "TotalCases").Value, Is.EqualTo("3"));
            Assert.That(FlowSchemaApi.Property(options, "GenerateSingleReport").Value, Is.EqualTo(settings.RunnerGenerateMarkdown ? "true" : "false"));
            Assert.That(captured.ConfigurationIdentity, Has.Length.EqualTo(64));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task MarkdownChoiceReachesAcceptedRunnerPlan(bool enabled)
        {
            var defaults = FlowExecutionService.CaptureFlowRunnerPolicy(1);
            var policy = CodingRiver.UPilot.Flow.Integration.FlowRegistryIntegration.CaptureRunnerPolicy(
                System.IO.Path.GetFullPath(System.IO.Path.Combine(Application.dataPath, "..")), defaults.ProjectDefaultsJson,
                true, false, false, 1, generateMarkdown: enabled);
            var result = await Validate(Native, policy);
            Assert.That(result.ok, Is.True, Diagnostics(result));
            Assert.That(result.compiledPlan.ExecutionPolicy.RunOptions.GenerateSingleReport, Is.EqualTo(enabled));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task PausePolicyUsesDetachedSettingsAndRemainsFrozen(bool manual)
        {
            var captured = FlowExecutionService.CaptureFlowRunnerPolicy(1);
            var defaults = FlowStepJsonCodec.ParseObject(captured.ProjectDefaultsJson);
            Put(defaults, "FailurePauseManual", manual);
            FlowSchemaApi.Property(defaults, "FailurePauseTimeoutMs").Value = "17000";
            var policy = CodingRiver.UPilot.Flow.Integration.FlowRegistryIntegration.CaptureRunnerPolicy(
                System.IO.Path.GetFullPath(System.IO.Path.Combine(Application.dataPath, "..")),
                FlowStepJsonCodec.WriteJson(defaults), true, false, true, 1);
            Put(defaults, "FailurePauseManual", !manual);
            FlowSchemaApi.Property(defaults, "FailurePauseTimeoutMs").Value = "9000";
            var result = await Validate(Native, policy);
            Assert.That(result.ok, Is.True, Diagnostics(result));
            var options = result.compiledPlan.ExecutionPolicy.RunOptions;
            Assert.That(options.Unattended, Is.EqualTo(!manual));
            Assert.That(options.PauseTimeoutPolicy, Is.EqualTo(manual ? "manual" : "auto_abort"));
            Assert.That(options.PauseTimeoutMs, Is.EqualTo(17000));
            var restored = new CodingRiver.UPilot.Flow.Core.FlowCompiledPlanReader().Read(result.compiledPlan.CanonicalJson,
                result.compiledPlan.HashFormat, result.planHash, result.compiledPlan.SourceJson, result.compiledPlan.SourceMapJson);
            Assert.That(restored.Ok, Is.True);
            Assert.That(restored.Plan.ExecutionPolicy.RunOptions.PauseTimeoutPolicy, Is.EqualTo(options.PauseTimeoutPolicy));
        }

        [TestCase("json", true, false, true)]
        [TestCase("json", false, true, false)]
        [TestCase("nativeYaml", true, false, true)]
        [TestCase("nativeYaml", false, true, false)]
        [TestCase("concise", true, false, true)]
        [TestCase("concise", false, true, false)]
        public async Task SingleSourceUsesRunnerPolicy(string kind, bool continueCases, bool continueSteps, bool pause)
        {
            var policy = Policy(continueCases: continueCases, continueSteps: continueSteps, pause: pause);
            string text = kind == "json" ? Native : kind == "nativeYaml" ? NativeYaml : Concise;
            var result = await Validate(text, policy, kind == "json" ? "json" : "yaml");
            var combined = await Combine(result);
            AssertPolicy(combined, continueCases, continueSteps, pause);
            Assert.That(FlowServiceBinding.RequireService<IFlowYamlAggregatePlanImportService>().CheckStartConfiguration(combined.compiledPlan), Is.Empty);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task MixedJsonNativeYamlConciseYamlAndFreshCSharpComposeInEitherOrder(bool reverse)
        {
            var policy = Policy(4, continueSteps: true, pause: true);
            var json = await Validate(Native, policy);
            var nativeYaml = await Validate(NativeYaml, policy, "yaml");
            var concise = await Validate(Concise, policy, "yaml");
            var source = new FlowPlanSourceDiscovery().Catalog().Single(item => item.id == "acceptance.thin");
            FlowPreparedCSharpSource prepared;
            FlowSourceValidationResult code;
            try
            {
                prepared = await FlowExecutionService.PrepareCSharpFlowSourceAsync(source);
                string original = prepared.PlanJson;
                Assert.That(original, Is.Not.Null);
                code = await FlowExecutionService.ValidatePreparedCSharpFlowSourceForRunnerAsync(prepared, null, policy, CancellationToken.None);
                Assert.That(prepared.PlanJson, Is.EqualTo(original), "Run policy cannot mutate the C# source snapshot.");
            }
            catch (OperationCanceledException error) { Assert.Fail("Unexpected C# preparation cancellation: " + error); throw; }
            var sources = new[] { json, nativeYaml, concise, code };
            foreach (var result in sources) AssertPolicy(result, true, true, true);
            AssertPolicy(await Combine(code), true, true, true);
            if (reverse) Array.Reverse(sources);
            var originalJson = sources.Select(s => s.authoredPlanJson).ToArray();
            var combined = await Combine(sources);
            AssertPolicy(combined, true, true, true);
            Assert.That(combined.compiledPlan.Suite.Selection, Has.Count.EqualTo(sources.Sum(s => s.compiledPlan.Suite.Selection.Count)));
            Assert.That(combined.compiledPlan.ExecutionPolicy.SourceGroups, Has.Count.EqualTo(4));
            Assert.That(combined.compiledPlan.ExecutionPolicy.RunOptions.TotalCases, Is.EqualTo(4));
            Assert.That(sources.Select(s => s.authoredPlanJson), Is.EqualTo(originalJson));
            Assert.That(combined.authoredPlanJson, Does.Contain("file0000_").And.Contain("file0003_"));
            var sourceMap = FlowSchemaApi.Property(FlowStepJsonCodec.ParseObject(combined.authoredPlanJson), "sourceMap");
            Assert.That(sourceMap.Elements().Select(location => FlowSchemaApi.Property(location, "sourcePath")?.Value), Does.Contain(source.sourceKey));
            Assert.That(FlowServiceBinding.RequireService<IFlowYamlAggregatePlanImportService>().CheckStartConfiguration(combined.compiledPlan), Is.Empty);
        }

        [Test]
        public async Task AuthoredPoliciesAreOverriddenBeforeValidationAndDoNotChangeFrozenSettings()
        {
            var authored = Policy(continueCases: false, continueSteps: true, pause: true).Apply(Native);
            var root = FlowStepJsonCodec.ParseObject(authored);
            FlowStepJsonCodec.SetProperty(FlowSchemaApi.Property(root, "executionPolicy"), "configurationIdentity",
                new XElement("root", new XAttribute("type", "string"), new string('0', 64)));
            authored = FlowStepJsonCodec.WriteJson(root);
            var runner = Policy(continueCases: true);
            string frozen = runner.RunOptionsJson;
            var result = await Validate(authored, runner, selected: new[] { "second" });
            AssertPolicy(result, true, false, false);
            Assert.That(result.compiledPlan.Suite.Selection.Single().SelectionId, Is.EqualTo("second"));
            Assert.That(result.compiledPlan.ExecutionPolicy.ConfigurationIdentity, Is.EqualTo(runner.ConfigurationIdentity));
            Assert.That(result.compiledPlan.ExecutionPolicy.SourceGroups.Single().SelectionIds, Is.EqualTo(new[] { "second" }));
            Assert.That(runner.RunOptionsJson, Is.EqualTo(frozen));
            Assert.That(authored, Does.Contain(new string('0', 64)));
            Assert.That(FlowServiceBinding.RequireService<IFlowYamlAggregatePlanImportService>().CheckStartConfiguration(result.compiledPlan), Is.Empty);
        }

        [Test]
        public async Task ConciseLoweringReceivesFrozenOptionsBeforeGeneratingNodes()
        {
            var policy = Policy(configure: values => {
                Put(values, "ScreenshotOnFailure", false);
                FlowStepJsonCodec.SetProperty(values, "DefaultTimeoutMs", new XElement("root", new XAttribute("type", "number"), "1234"));
            });
            var result = await Validate(Concise, policy, "yaml");
            AssertPolicy(result, true, false, false);
            Assert.That(result.authoredPlanJson, Does.Not.Contain("upilot.flow.failure_snapshot"));
            var nodes = FlowStepJsonCodec.ParseObject(result.authoredPlanJson).Descendants()
                .Where(node => FlowSchemaApi.Property(node, "kind")?.Value == "Action").ToArray();
            Assert.That(nodes.Any(node => FlowSchemaApi.Property(node, "timeoutMs")?.Value == "1234"), Is.True);
            var delays = nodes.Where(node => FlowSchemaApi.Property(node, "nodeId")?.Value.EndsWith("_pre_delay") == true).ToArray();
            int delay = result.compiledPlan.ExecutionPolicy.RunOptions.PreStepDelayMs;
            Assert.That(delays.Length, Is.EqualTo(delay == 0 ? 0 : 1));
            if (delay > 0) Assert.That(decimal.Parse(FlowSchemaApi.Property(FlowSchemaApi.Property(delays[0], "arguments"), "seconds").Value,
                System.Globalization.CultureInfo.InvariantCulture), Is.EqualTo(delay / 1000m));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task ConciseActionBudgetDefaultsToThirtySecondsAndHonorsExplicitTimeout(bool explicitTimeout)
        {
            var policy = Policy();
            Assert.That(FlowSchemaApi.Property(FlowStepJsonCodec.ParseObject(policy.RunOptionsJson),
                "DefaultTimeoutMs").Value, Is.EqualTo("30000"));
            Assert.That(new CodingRiver.UPilot.Flow.Yaml.FlowYamlImportOptions(60000, null).DefaultTimeoutMs,
                Is.EqualTo(30000));
            var result = await Validate(Concise + (explicitTimeout ? "    timeout: 7s\n" : ""), policy, "yaml");
            Assert.That(result.ok, Is.True, Diagnostics(result));
            var action = FlowStepJsonCodec.ParseObject(result.authoredPlanJson).Descendants().Single(node =>
                FlowSchemaApi.Property(node, "kind")?.Value == "Action"
                && FlowSchemaApi.Property(node, "stepId")?.Value == CodingRiver.UPilot.Flow.Yaml.FlowYamlPlanImporter.WaitSecondsStepId
                && FlowSchemaApi.Property(node, "nodeId")?.Value.EndsWith("_pre_delay") != true);
            Assert.That(FlowSchemaApi.Property(action, "timeoutMs").Value,
                Is.EqualTo(explicitTimeout ? "7000" : "30000"));
        }

        [Test]
        public async Task GenericSourceSetStillRejectsMixedPolicyPresence()
        {
            FlowSourceValidationResult json, yaml;
            try
            {
                json = await FlowExecutionService.ValidateFlowSourceAsync(new FlowSourceValidationRequest { sourceFormat = "json", sourceText = Native.Replace("\"continueOnCaseFailure\":false", "\"continueOnCaseFailure\":true") });
                yaml = await FlowExecutionService.ValidateFlowSourceAsync(new FlowSourceValidationRequest { sourceFormat = "yaml", sourceText = Concise });
            }
            catch (OperationCanceledException error) { Assert.Fail("Unexpected generic validation cancellation: " + error); throw; }
            Assert.That(json.ok && yaml.ok, Is.True, Diagnostics(json) + Diagnostics(yaml));
            LogAssert.Expect(LogType.Error, new Regex("Selected Flow sources could not be composed"));
            var result = await Combine(json, yaml);
            Assert.That(result.ok, Is.False);
            Assert.That(result.diagnostics.Single().code, Is.EqualTo("FLOW_SOURCE_SET_POLICY_CONFLICT"));
        }

        [Test]
        public async Task InvalidSourceGroupsStillFailAfterPolicyOverride()
        {
            var runner = Policy();
            var root = FlowStepJsonCodec.ParseObject(runner.Apply(Native));
            var group = FlowSchemaApi.Property(FlowSchemaApi.Property(root, "executionPolicy"), "sourceGroups").Elements().Single();
            FlowStepJsonCodec.SetProperty(group, "selectionIds", FlowStepJsonCodec.ParseObject("{\"ids\":[\"missing\"]}").Elements().Single());
            LogAssert.Expect(LogType.Error, new Regex("Plan validation rejected: FLOW_EXECUTION_POLICY_INVALID"));
            var result = await Validate(FlowStepJsonCodec.WriteJson(root), runner);
            Assert.That(result.ok, Is.False);
            Assert.That(result.diagnostics.Any(d => d.code == "FLOW_EXECUTION_POLICY_INVALID"), Is.True, Diagnostics(result));
        }

        [Test]
        public async Task UnknownSelectedRowStillFails()
        {
            LogAssert.Expect(LogType.Error, new Regex("Source validation failed: FLOW_SELECTION_NOT_FOUND"));
            var result = await Validate(Native, Policy(), selected: new[] { "removed-row" });
            Assert.That(result.ok, Is.False);
            Assert.That(result.diagnostics.Single().code, Is.EqualTo("FLOW_SELECTION_NOT_FOUND"));
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task InvalidStepOrArgumentsStillFail(bool unknownStep)
        {
            var root = FlowStepJsonCodec.ParseObject(Native);
            var action = FlowStepJsonCodec.ParseObject("{\"kind\":\"Action\",\"nodeId\":\"invalid-action\",\"stepId\":\""
                + (unknownStep ? "missing.runner-policy-step" : "upilot.wait_seconds")
                + "\",\"arguments\":{\"seconds\":-1},\"timeoutMs\":1000,\"cleanupTimeoutMs\":1000}");
            FlowStepJsonCodec.SetProperty(FlowSchemaApi.Property(root, "caseDefinitions").Elements().Single(), "normal", action);
            LogAssert.Expect(LogType.Error, new Regex("Plan validation rejected:"));
            var result = await Validate(FlowStepJsonCodec.WriteJson(root), Policy());
            Assert.That(result.ok, Is.False);
            Assert.That(result.diagnostics.Any(d => d.severity == "error"), Is.True);
            if (unknownStep) Assert.That(result.diagnostics.Any(d => d.code == "FLOW_STEP_NOT_FOUND"), Is.True, Diagnostics(result));
        }

        [Test]
        public async Task IncompatibleInitialModesStillFail()
        {
            var policy = Policy(2);
            var edit = await Validate(Native, policy);
            var play = await Validate(Native.Replace("EditMode", "PlayMode"), policy);
            Assert.That(edit.ok && play.ok, Is.True, Diagnostics(edit) + Diagnostics(play));
            LogAssert.Expect(LogType.Error, new Regex("Selected Flow sources could not be composed"));
            var result = await Combine(edit, play);
            Assert.That(result.ok, Is.False);
            Assert.That(result.diagnostics.Single().code, Is.EqualTo("FLOW_SOURCE_SET_MODE_CONFLICT"));
        }

        [Test]
        public async Task ConfigurationIdentityAndRequiredFixturesRemainAdmissionChecks()
        {
            var runner = Policy();
            var stale = new FlowRunnerExecutionPolicy(runner.ProjectDefaultsJson, new string('0', 64), runner.RunOptionsJson, true);
            var staleResult = await Validate(Native, stale);
            AssertPolicy(staleResult, true, false, false);
            var boundary = FlowServiceBinding.RequireService<IFlowYamlAggregatePlanImportService>();
            Assert.That(boundary.CheckStartConfiguration(staleResult.compiledPlan), Is.EqualTo("FLOW_YAML_PROJECT_DEFAULTS_CHANGED"));
            var strict = Policy(configure: values => Put(values, "RequireOfficialHost", true));
            var missing = await Validate(Native, strict);
            AssertPolicy(missing, true, false, false);
            Assert.That(boundary.CheckStartConfiguration(missing.compiledPlan), Is.EqualTo("FLOW_YAML_REQUIRED_FIXTURE_SCOPE_MISSING"));
        }
    }
}
