using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Yaml.Tests
{
    public sealed partial class FlowYamlPlanImporterTests
    {
        private sealed class Host : IFlowPlanValidationHost
        {
            public readonly List<FlowStepItem> Validations = new();
            public readonly List<Exception> Errors = new();
            public bool Warn;
            public IEnumerable<FlowDiagnostic> ValidateArguments(FlowStepPlan plan, int index, FlowStepDescriptor descriptor, Func<IFlowStep> createStep)
            {
                Validations.Add(plan.steps[index]);
                // Production hosts may call Validate through their static callback scope.
                // This host verifies import/compiler never demand a Step instance or execution callback.
                return Warn ? new[] { new FlowDiagnostic { code = "PROVIDER_NOTE", message = "Provider note.", severity = "warning" } } : Array.Empty<FlowDiagnostic>();
            }
            public IEnumerable<FlowDiagnostic> ValidateLogPolicy(FlowLogRule[] rules) => Array.Empty<FlowDiagnostic>();
            public void ReportValidationException(Exception exception, string instanceId, int index) => Errors.Add(exception);
        }
        private static FlowStepRegistry Registry(bool readOnly = true, string outputType = "boolean", bool includeAction = true)
        {
            FlowStepRegistrationCandidate Candidate(string id, bool probe) => new(id, new FlowStepDescriptor {
                stepId = id, typeIdentity = "Project.YamlStep, Project.Tests", implementationRevision = "11111111-2222-3333-4444-555555555555",
                timeoutSeconds = 1, pollIntervalSeconds = 0.01,
            }, true, () => throw new InvalidOperationException("Importer invoked a Step factory."), () => new FlowStepMetadata {
                argumentEncoding = "json", argumentSchema = probe
                    ? "{\"type\":\"object\",\"properties\":{\"contract\":{\"type\":\"string\"},\"probeKey\":{\"type\":\"string\"},\"selector\":{\"type\":\"string\"},\"requireVisible\":{\"type\":\"boolean\"}},\"required\":[\"contract\",\"probeKey\",\"selector\",\"requireVisible\"],\"additionalProperties\":false}"
                    : "{\"type\":\"object\",\"properties\":{\"contract\":{\"type\":\"string\"},\"actionKey\":{\"type\":\"string\"},\"displayName\":{\"type\":\"string\"},\"parameters\":{\"type\":\"object\"}},\"required\":[\"contract\",\"actionKey\",\"displayName\",\"parameters\"],\"additionalProperties\":false}",
                outputSchema = probe ? "{\"type\":\"object\",\"properties\":{\"exists\":{\"type\":\"" + outputType + "\"}},\"required\":[\"exists\"]}" : "{}",
                readOnly = probe && readOnly,
            });
            var candidates = new List<FlowStepRegistrationCandidate> { Candidate("test.probe", true) };
            if (includeAction) candidates.Add(Candidate("test.action", false));
            return new FlowStepRegistry(candidates, error => Assert.Fail(error.ToString()));
        }
        private static FlowYamlImportOptions Options(string policy = null, IReadOnlyDictionary<string, string> legacy = null,
            string action = "test.action", string probe = "test.probe", long budget = 500000) =>
            new(budget, new Dictionary<string, string>(StringComparer.Ordinal) { ["record"] = action }, probe,
                defaultTimeoutMs: 1000, cleanupTimeoutMs: 1000);
        private static FlowYamlImportResult Import(string yaml, FlowYamlImportOptions options = null, FlowStepRegistry registry = null, Host host = null, string path = "", FlowYamlExternalDataReceipt receipt = null) =>
            new FlowYamlPlanImporter(registry ?? Registry(), host ?? new Host()).Import(FlowYamlImportSource.FromText(yaml, path), options ?? Options(), receipt);
        private const string Basic = "schemaVersion: 2\nname: example\nsteps:\n- action: record\n  value: hello\n";

        [TestCase("Failed", "EXPECTED")]
        [TestCase("TimedOut", "STEP_TIMEOUT")]
        public void ConciseExpectedResultReachesFrozenCase(string expected, string code)
        {
            var result = Import(Basic + "expectedResult: " + expected + "\nexpectedErrorCodes: [" + code + "]\n");
            Assert.That(result.Ok, Is.True, Describe(result));
            var restored = new FlowCompiledPlanReader().Read(result.Compilation.Plan.CanonicalJson,
                result.Compilation.Plan.HashFormat, result.Compilation.Plan.PlanHash);
            Assert.That(restored.Ok, Is.True);
            Assert.That(restored.Plan.Cases[0].ExpectedResult, Is.EqualTo(expected));
            Assert.That(restored.Plan.Cases[0].ExpectedErrorCodes, Is.EqualTo(new[] { code }));
        }
        private static XElement Field(XElement value, string key) => FlowJsonSchema.Property(value, key);
        private static XElement Parse(string json) => FlowJsonCodec.ParseJson(json);
        private static string Describe(FlowYamlImportResult result) => string.Join(";", result.Diagnostics.Select(item =>
            item.Code + " at " + item.Path + ":" + item.Line + ":" + item.Column + " " + item.Message
                + (item.Exception == null ? "" : "\n" + item.Exception.ToString())));
        private static FlowAction First(FlowYamlImportResult result) => (FlowAction)((FlowSequence)result.Compilation.Plan.Cases[0].Normal).Children[0];
        private static FlowYamlImportDiagnostic Rejected(FlowYamlImportResult result, string code)
        {
            Assert.That(result.Ok, Is.False);
            var diagnostic = result.Diagnostics.FirstOrDefault(item => item.Code == code);
            Assert.That(diagnostic, Is.Not.Null, string.Join(";", result.Diagnostics.Select(item => item.Code + ":" + item.Message)));
            return diagnostic;
        }

        [Test]
        public void BasicPathUsesActualRegistryAndSingleCompilerWithoutFactoriesOrExecution()
        {
            var host = new Host(); var result = Import(Basic, host: host);
            Assert.That(result.Ok, Is.True, Describe(result));
            Assert.That(host.Errors, Is.Empty); Assert.That(host.Validations, Has.Count.EqualTo(1));
            var action = First(result); Assert.That(action.StepId, Is.EqualTo("test.action"));
            Assert.That(action.TypeIdentity, Is.EqualTo("Project.YamlStep, Project.Tests"));
            Assert.That(action.ImplementationRevision, Is.EqualTo("11111111-2222-3333-4444-555555555555"));
            var arguments = Parse(action.ArgumentsJson);
            Assert.That(Field(arguments, "actionKey").Value, Is.EqualTo("flow.ui.action/record"));
            Assert.That(Field(Field(arguments, "parameters"), "value").Value, Is.EqualTo("hello"));
            Assert.That(action.TimeoutMs, Is.EqualTo(1000)); Assert.That(action.CleanupTimeoutMs, Is.EqualTo(1000));
            Assert.That(result.Request.Json, Does.Contain("\"schemaVersion\":2"));
        }









































        private static string ExternalRoot => Path.Combine(Path.GetTempPath(), "upilot-frozen-data-import-tests");
        private static string CasePath => Path.Combine(ExternalRoot, "cases", "case.yaml");
        private static string DataPath(string format) => Path.Combine(ExternalRoot, "data", "rows." + format);
        private static string RawHash(byte[] bytes)
        { using var sha = SHA256.Create(); return string.Concat(sha.ComputeHash(bytes).Select(value => value.ToString("x2"))); }
        private static FlowYamlExternalDataReceipt Receipt(string format, string text) =>
            Receipt(format, new UTF8Encoding(false, true).GetBytes(text));
        private static FlowYamlExternalDataReceipt Receipt(string format, byte[] bytes) => new(DataPath(format), bytes, RawHash(bytes));
        private static string ExternalYaml(string format, string steps = "- action: record\n  value: '{{value}}'\n") =>
            "schemaVersion: 2\nname: external\ndata: {from_" + format + ": '../data/rows." + format + "'}\nsteps:\n" + steps;
        private static FlowYamlImportResult External(string format, string text, FlowYamlImportOptions options = null) =>
            Import(ExternalYaml(format), options ?? Options(), path: CasePath, receipt: Receipt(format, text));












































    }
}
