using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System.Xml.Linq;
using CodingRiver.UPilot.Flow.Core;
using CodingRiver.UPilot.Flow.Yaml;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow
{
    // Import/compiler contracts only. These registrations declare test metadata, never native providers.
    public sealed class UPilotFlowUnifiedImportTests
    {
        private const string ActionId = "sample.import.action";
        private const string ProbeId = "sample.import.exists";
        private const string ActionSchema = "{\"type\":\"object\",\"properties\":{\"contract\":{\"type\":\"string\"},\"actionKey\":{\"type\":\"string\"},\"displayName\":{\"type\":\"string\"},\"parameters\":{\"type\":\"object\"}},\"required\":[\"contract\",\"actionKey\",\"displayName\",\"parameters\"],\"additionalProperties\":false}";
        private const string ProbeSchema = "{\"type\":\"object\",\"properties\":{\"contract\":{\"type\":\"string\"},\"probeKey\":{\"type\":\"string\"},\"selector\":{\"type\":\"string\"},\"requireVisible\":{\"type\":\"boolean\"}},\"required\":[\"contract\",\"probeKey\",\"selector\",\"requireVisible\"],\"additionalProperties\":false}";

        private sealed class ImportHarness : IFlowPlanValidationHost
        {
            public int FactoryCalls { get; private set; }
            public int Validations { get; private set; }
            public readonly List<Exception> Errors = new();
            private readonly FlowStepRegistry _registry;

            public ImportHarness()
            {
                _registry = new FlowStepRegistry(new[] {
                    Candidate(ActionId, new FlowStepMetadata { argumentSchema = ActionSchema }),
                    Candidate(ProbeId, new FlowStepMetadata {
                        argumentSchema = ProbeSchema, readOnly = true,
                        outputSchema = "{\"type\":\"object\",\"properties\":{\"exists\":{\"type\":\"boolean\"}},\"required\":[\"exists\"]}"
                    }),
                    Candidate(FlowYamlPlanImporter.WaitSecondsStepId, new FlowStepMetadata { argumentEncoding = "json", argumentSchema = "{\"type\":\"object\"}" }, 1)
                }, exception => Errors.Add(exception));
            }

            private FlowStepRegistrationCandidate Candidate(string id, FlowStepMetadata metadata, int phase = 0) =>
                new(id, new FlowStepDescriptor {
                    stepId = id, typeIdentity = "Sample.MetadataOnlyStep, UPilot.Flow.Tests",
                    implementationRevision = "11111111-2222-3333-4444-555555555555",
                    timeoutSeconds = 1, pollIntervalSeconds = .01
                }, true, () => {
                    FactoryCalls++;
                    throw new InvalidOperationException("Import/compiler test invoked a Step factory.");
                }, () => metadata.Copy(), phase);

            public FlowYamlImportResult Import(FlowYamlImportSource source, FlowYamlImportOptions options,
                FlowYamlExternalDataReceipt receipt = null) =>
                new FlowYamlPlanImporter(_registry, this).Import(source, options, receipt);

            public IEnumerable<FlowDiagnostic> ValidateArguments(FlowStepPlan plan, int index,
                FlowStepDescriptor descriptor, Func<IFlowStep> createStep)
            {
                Validations++;
                return Array.Empty<FlowDiagnostic>();
            }
            public IEnumerable<FlowDiagnostic> ValidateLogPolicy(FlowLogRule[] rules) => Array.Empty<FlowDiagnostic>();
            public void ReportValidationException(Exception exception, string instanceId, int index) => Errors.Add(exception);

            public void AssertNoExecution()
            {
                Assert.That(FactoryCalls, Is.Zero);
                Assert.That(Errors, Is.Empty, string.Join("\n", Errors.Select(item => item.ToString())));
            }
        }

        private static FlowYamlImportOptions Options(IReadOnlyDictionary<string, string> legacy = null,
            FlowYamlFixtureBinding fixture = null, IReadOnlyDictionary<string, string> actions = null) =>
            new(500000, actions ?? new Dictionary<string, string>(StringComparer.Ordinal) {
                ["wait"] = FlowYamlPlanImporter.WaitSecondsStepId, ["type_text_fast"] = ActionId,
                ["click"] = ActionId, ["assert_text_contains"] = ActionId
            }, ProbeId, defaultTimeoutMs: 1000, cleanupTimeoutMs: 1000,
                fixtureBinding: fixture);

        private static XElement Field(XElement value, string name) => FlowJsonSchema.Property(value, name);
        private static XElement Parse(string json) => FlowJsonCodec.ParseJson(json);
        private static FlowSequence Normal(FlowYamlImportResult result, int row = 0) =>
            (FlowSequence)result.Compilation.Plan.Cases[row].Normal;
        private static XElement Parameters(FlowAction action) => Field(Parse(action.ArgumentsJson), "parameters");
        private static string Describe(FlowYamlImportResult result) => string.Join("\n", result.Diagnostics.Select(item =>
            item.Code + " at " + item.Path + ":" + item.Line + ":" + item.Column + " " + item.Message
            + (item.Exception == null ? "" : "\n" + item.Exception)));
        private static void Imported(FlowYamlImportResult result, ImportHarness harness)
        {
            Assert.That(result.Ok, Is.True, Describe(result));
            harness.AssertNoExecution();
        }
        private static void Wait10Ms(FlowNode node)
        {
            Assert.That(node, Is.TypeOf<FlowAction>());
            var action = (FlowAction)node;
            Assert.That(action.StepId, Is.EqualTo(FlowYamlPlanImporter.WaitSecondsStepId));
            Assert.That(action.ArgumentsJson, Is.EqualTo("{\"seconds\":0.01}"));
            Assert.That(action.PhaseProtocolVersion, Is.EqualTo(1));
        }

        // This is a frozen compile-only declaration; it does not discover, close or create a window/session.
        private static FlowYamlFixtureBinding CsvFixture()
        {
            var acquire = new[] {
                new FlowFixtureOperationTemplate("host-baseline", FlowNativeResourceKind.Host, FlowNativeResourceOperation.Prepare, "{}"),
                new FlowFixtureOperationTemplate("host-create", FlowNativeResourceKind.Host, FlowNativeResourceOperation.Create, "{}"),
                new FlowFixtureOperationTemplate("session-create", FlowNativeResourceKind.UiSession, FlowNativeResourceOperation.Create, "{}"),
                new FlowFixtureOperationTemplate("session-bind", FlowNativeResourceKind.UiSession, FlowNativeResourceOperation.Bind, "{}")
            };
            var release = new[] {
                new FlowFixtureOperationTemplate("session-detach", FlowNativeResourceKind.UiSession, FlowNativeResourceOperation.Detach, "{}"),
                new FlowFixtureOperationTemplate("session-dispose", FlowNativeResourceKind.UiSession, FlowNativeResourceOperation.Dispose, "{}"),
                new FlowFixtureOperationTemplate("host-close", FlowNativeResourceKind.Host, FlowNativeResourceOperation.CloseOwned, "{}")
            };
            return new FlowYamlFixtureBinding("definition_scope",
                new FlowFixtureHost("CodingRiver.UPilot.Flow.Examples.UPilotEditorAutomationToolkitWindow", "CreateOwned", "CloseOwned", null),
                "sample.compile-only-ui-provider", "{\"type\":\"object\",\"additionalProperties\":false}", "{}",
                1000, 1000, new FlowFixtureLifecyclePolicy(1, "sample.compile-only-native-provider", acquire, release));
        }

        [Test]
        public async Task Importer_BuildsTwoCasesFromOriginalCsvSample()
        {
            try
            {
                string yamlPath = Path.GetFullPath("Assets/Examples/Yaml/02-data-driven-csv.flow.yaml");
                string csvPath = Path.Combine(Path.GetDirectoryName(yamlPath), "users.csv");
                // Keep fixture reads and hashing off the Editor main thread; no Unity API is used here.
                var input = await Task.Run(() => {
                    byte[] yaml = File.ReadAllBytes(yamlPath);
                    byte[] csv = File.ReadAllBytes(csvPath);
                    using var hash = SHA256.Create();
                    string sha = string.Concat(hash.ComputeHash(csv).Select(item => item.ToString("x2", CultureInfo.InvariantCulture)));
                    return (Source: new FlowYamlImportSource(yaml, yamlPath), Receipt: new FlowYamlExternalDataReceipt(csvPath, csv, sha));
                });
                var harness = new ImportHarness();
                var result = harness.Import(input.Source, Options(fixture: CsvFixture()), input.Receipt);
                Imported(result, harness);
                var plan = result.Compilation.Plan;
                Assert.That(plan.Name, Is.EqualTo("02-data-driven-csv"));
                Assert.That(plan.Cases, Has.Count.EqualTo(2));
                Assert.That(plan.Suite.Selection, Has.Count.EqualTo(2));
                Assert.That(plan.Cases.Sum(item => ((FlowSequence)item.Normal).Children.Count), Is.EqualTo(10));
                for (int row = 0; row < 2; row++)
                {
                    var actions = Normal(result, row).Children.Cast<FlowAction>().ToArray();
                    Assert.That(actions, Has.Length.EqualTo(5));
                    Assert.That(Field(Parameters(actions[0]), "selector").Value, Is.EqualTo("#fixture-form"));
                    Assert.That(Field(Parse(actions[1].ArgumentsJson), "actionKey").Value, Is.EqualTo("flow.ui.action/type_text_fast"));
                    Assert.That(Field(Parameters(actions[1]), "value").Value, Is.EqualTo(row == 0 ? "alice" : "bob"));
                    Assert.That(Field(Parameters(actions[2]), "value").Value, Is.EqualTo(row == 0 ? "secret" : "123456"));
                    Assert.That(Field(Parameters(actions[4]), "expected").Value, Is.EqualTo(row == 0 ? "Welcome alice" : "Welcome bob"));
                }
                var group = plan.Suite.FixtureGroups.Single();
                Assert.That(group.SelectionIds, Is.EqualTo(plan.Suite.Selection.Select(item => item.SelectionId)));
                Assert.That(group.DefinitionContractVersion, Is.EqualTo(FlowFixtureGroup.RuntimeContractVersion));
                Assert.That(group.Host.TypeName, Is.EqualTo("CodingRiver.UPilot.Flow.Examples.UPilotEditorAutomationToolkitWindow"));
                Assert.That(group.Host.AcquisitionPolicy, Is.EqualTo("CreateOwned"));
                Assert.That(group.Host.ClosePolicy, Is.EqualTo("CloseOwned"));
                Assert.That(result.ExternalData.ResolvedPath, Is.EqualTo(csvPath));
                Assert.That(result.ExternalData.RawSha256, Is.EqualTo(input.Receipt.ExpectedSha256));
                Assert.That(result.ExternalData.GetBytes(), Is.EqualTo(input.Receipt.GetBytes()));
                Assert.That(harness.Validations, Is.EqualTo(10));
            }
            catch (OperationCanceledException exception)
            {
                UnityEngine.Debug.LogException(exception);
                Assert.Fail("CSV import test was unexpectedly canceled. " + exception);
            }
        }

        [Test]
        public void Importer_ExpandsSetupMainAndFinallyForEveryRow()
        {
            const string yaml = "schemaVersion: 2\nname: Plan Expansion\ndata:\n  rows:\n  - username: alice\n  - username: bob\nfixture:\n  setup: [{action: wait, duration: 10ms}]\n  teardown: [{action: wait, duration: 10ms}]\nsteps:\n- name: 'Type {{ username }}'\n  action: type_text_fast\n  selector: '#username-input'\n  value: '{{ username }}'\n";
            var harness = new ImportHarness();
            var result = harness.Import(FlowYamlImportSource.FromText(yaml, "inline.yaml"), Options());
            Imported(result, harness);
            Assert.That(result.Compilation.Plan.Cases, Has.Count.EqualTo(2));
            int count = 0;
            for (int row = 0; row < 2; row++)
            {
                var normal = Normal(result, row);
                var finallyNode = (FlowSequence)result.Compilation.Plan.Cases[row].Finally;
                Assert.That(normal.Children, Has.Count.EqualTo(2));
                Assert.That(finallyNode.Children, Has.Count.EqualTo(1));
                Wait10Ms(normal.Children[0]); Wait10Ms(finallyNode.Children[0]);
                var main = (FlowAction)normal.Children[1];
                string username = row == 0 ? "alice" : "bob";
                Assert.That(Field(Parse(main.ArgumentsJson), "displayName").Value, Is.EqualTo("Type " + username));
                Assert.That(Field(Parameters(main), "selector").Value, Is.EqualTo("#username-input"));
                Assert.That(Field(Parameters(main), "value").Value, Is.EqualTo(username));
                count += normal.Children.Count + finallyNode.Children.Count;
            }
            Assert.That(count, Is.EqualTo(6));
            Assert.That(harness.Validations, Is.EqualTo(6));
        }



        [Test]
        public void Importer_CompilesLoopAndConditionSelectorsPredicatesAndBounds()
        {
            const string yaml = "schemaVersion: 2\nname: LoopCompile\ndata:\n  rows: [{idx: '1'}]\nsteps:\n- name: Loop Step\n  if: {exists: '#foo'}\n  repeat_while:\n    condition: {exists: '#target-{{ idx }}'}\n    max_iterations: 5\n    steps: [{action: wait, duration: 10ms}]\n";
            var harness = new ImportHarness();
            var result = harness.Import(FlowYamlImportSource.FromText(yaml, "loop.yaml"), Options());
            Imported(result, harness);
            var outer = (FlowSequence)Normal(result).Children.Single();
            Assert.That(outer.Children, Has.Count.EqualTo(2));
            var outerProbe = (FlowAction)outer.Children[0];
            var branch = (FlowIf)outer.Children[1];
            var loop = (FlowBoundedLoop)branch.Then;
            Assert.That(outerProbe.StepId, Is.EqualTo(ProbeId));
            Assert.That(Field(Parse(outerProbe.ArgumentsJson), "selector").Value, Is.EqualTo("#foo"));
            AssertPredicate(branch.PredicateJson, outerProbe.NodeId, "currentCase");
            Assert.That(branch.Else, Is.Null);
            Assert.That(loop.MaxIterations, Is.EqualTo(5));
            Assert.That(loop.TimeoutMs, Is.EqualTo(1000));
            Assert.That(loop.FinalProbeOnLimit, Is.True);
            var loopProbe = (FlowAction)loop.Probe;
            Assert.That(loopProbe.StepId, Is.EqualTo(ProbeId));
            Assert.That(Field(Parse(loopProbe.ArgumentsJson), "selector").Value, Is.EqualTo("#target-1"));
            AssertPredicate(loop.PredicateJson, loopProbe.NodeId, "currentIteration");
            Wait10Ms(((FlowSequence)loop.Body).Children.Single());
        }

        private static void AssertPredicate(string json, string probeId, string scope)
        {
            var predicate = Parse(json);
            Assert.That(Field(predicate, "op").Value, Is.EqualTo("eq"));
            var output = Field(Field(predicate, "left"), "output");
            Assert.That(Field(output, "nodeId").Value, Is.EqualTo(probeId));
            Assert.That(Field(output, "scope").Value, Is.EqualTo(scope));
            Assert.That(Field(output, "path").Value, Is.EqualTo("/exists"));
            Assert.That(Field(Field(predicate, "right"), "literal").Value, Is.EqualTo("true"));
        }


    }
}
