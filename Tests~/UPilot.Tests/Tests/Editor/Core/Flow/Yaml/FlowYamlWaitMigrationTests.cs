using System;
using System.Collections.Generic;
using System.Linq;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Yaml.Tests
{
    public sealed class FlowYamlWaitMigrationTests
    {
        private sealed class Host : IFlowPlanValidationHost
        {
            public readonly List<FlowStepItem> Validations = new();
            public IEnumerable<FlowDiagnostic> ValidateArguments(FlowStepPlan plan, int index, FlowStepDescriptor descriptor, Func<IFlowStep> createStep)
            { Validations.Add(plan.steps[index]); return Array.Empty<FlowDiagnostic>(); }
            public IEnumerable<FlowDiagnostic> ValidateLogPolicy(FlowLogRule[] rules) => Array.Empty<FlowDiagnostic>();
            public void ReportValidationException(Exception exception, string instanceId, int index) => Assert.Fail(exception.ToString());
        }
        private static FlowYamlImportResult Import(string yaml, string mapping = FlowYamlPlanImporter.WaitSecondsStepId,
            int phase = 1, bool registered = true, string encoding = "json")
        {
            var candidates = new List<FlowStepRegistrationCandidate>();
            if (registered) candidates.Add(new FlowStepRegistrationCandidate(mapping, new FlowStepDescriptor {
                stepId = mapping, typeIdentity = "Project.Wait, Project.Tests",
                implementationRevision = "11111111-2222-3333-4444-555555555555", timeoutSeconds = 1, pollIntervalSeconds = .01,
            }, true, () => throw new InvalidOperationException("Static import constructed a Step."),
                encoding == null ? null : () => new FlowStepMetadata { argumentEncoding = encoding }, phase));
            var registry = new FlowStepRegistry(candidates, error => Assert.Fail(error.ToString()));
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            if (mapping != null) map.Add("wait", mapping);
            return new FlowYamlPlanImporter(registry, new Host()).Import(FlowYamlImportSource.FromText(yaml),
                new FlowYamlImportOptions(500000, map, defaultTimeoutMs: 2000, cleanupTimeoutMs: 1000));
        }
        private static FlowAction Action(FlowYamlImportResult result) => (FlowAction)((FlowSequence)result.Compilation.Plan.Cases[0].Normal).Children[0];







        [Test]
        public void NoImplicitBuiltinAliasAndCustomMappingUsesUiContract()
        {
            var missing = Import("schemaVersion: 2\nname: missing\nsteps: [{action: wait, duration: 1s}]\n", mapping: null, registered: false);
            Assert.That(missing.Diagnostics.Single().Code, Is.EqualTo("FLOW_YAML_ACTION_MAPPING_REQUIRED"));
            var custom = Import("schemaVersion: 2\nname: custom\nsteps: [{action: wait, duration: 1s}]\n", mapping: "project.wait", encoding: "json");
            Assert.That(custom.Ok, Is.True);
            Assert.That(Action(custom).ArgumentsJson, Does.Contain("\"actionKey\":\"flow.ui.action/wait\""));
            Assert.That(Action(custom).ArgumentsJson, Does.Contain("\"duration\":\"1s\""));
        }
    }
}
