using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Xml.Linq;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed class FlowCompiledPlanReaderTests
    {
        private const string Revision = "11111111-2222-3333-4444-555555555555";
        private const string True = "{\"op\":\"eq\",\"left\":{\"literal\":true},\"right\":{\"literal\":true}}";
        private sealed class Step : IFlowStep
        {
            public int Validations;
            public string Validate(string a, string b, string c, string d) { Validations++; return "{}"; }
            public void Execute(string a, string b, string c, string d) => throw new InvalidOperationException();
            public string Poll(string a, string b, string c, string d) => throw new InvalidOperationException();
            public string GetError(string a, string b, string c, string d, string e) => throw new InvalidOperationException();
            public void Cancel(string a, string b, string c, string d) => throw new InvalidOperationException();
            public string Cleanup(string a, string b, string c, string d) => throw new InvalidOperationException();
            public string Restore(string a, string b, string c, string d) => throw new InvalidOperationException();
        }
        private sealed class Host : IFlowPlanValidationHost
        {
            public int Calls;
            public IEnumerable<FlowDiagnostic> ValidateArguments(FlowStepPlan plan, int index, FlowStepDescriptor descriptor, Func<IFlowStep> factory)
            { Calls++; factory().Validate("", "", "{}", plan.steps[index].arguments); return Array.Empty<FlowDiagnostic>(); }
            public IEnumerable<FlowDiagnostic> ValidateLogPolicy(FlowLogRule[] rules) => Array.Empty<FlowDiagnostic>();
            public void ReportValidationException(Exception exception, string instanceId, int index) => Assert.Fail(exception.ToString());
        }
        private static string Sequence(string id, params string[] children) => "{\"kind\":\"Sequence\",\"nodeId\":\"" + id + "\",\"children\":[" + string.Join(",", children) + "]}";
        private static string Action(string id, string stepId = "json", string arguments = "{}") => "{\"kind\":\"Action\",\"nodeId\":\"" + id + "\",\"stepId\":\"" + stepId + "\",\"arguments\":" + arguments + "}";
        private static string Request(string normal = null, string caseExtra = "", string rows = null, string name = "n") =>
            "{\"format\":\"upilot.flow\",\"schemaVersion\":2,\"name\":\"" + name + "\",\"budget\":{\"totalMs\":1000000000000},\"caseDefinitions\":[{\"caseId\":\"c\",\"normal\":"
            + (normal ?? Sequence("normal")) + ",\"finally\":" + Sequence("finally") + caseExtra + "}],\"selection\":["
            + (rows ?? "{\"selectionId\":\"s\",\"caseId\":\"c\",\"inputs\":{}}") + "]}";
        private static FlowCompileResult CompileResult(string request, FlowStepMetadata jsonMetadata = null, Step step = null, Host host = null)
        {
            step ??= new Step(); host ??= new Host();
            jsonMetadata ??= new FlowStepMetadata { argumentEncoding = "json", argumentSchema = "{\"type\":\"object\"}", readOnly = true };
            FlowStepRegistrationCandidate Candidate(string id, bool declared) => new(id, new FlowStepDescriptor {
                stepId = id, typeIdentity = "Does.Not.Exist, No.Business.Assembly", implementationRevision = Revision,
                timeoutSeconds = 1, pollIntervalSeconds = 0,
            }, true, () => step, declared ? (() => jsonMetadata) : null);
            var registry = new FlowStepRegistry(new[] { Candidate("json", true), Candidate("legacy", false) }, exception => Assert.Fail(exception.ToString()));
            return new FlowPlanCompiler(registry, host).Compile(new FlowPlanRequest(request));
        }
        private static FlowPlan Compile(string request, FlowStepMetadata jsonMetadata = null, Step step = null, Host host = null)
        {
            var result = CompileResult(request, jsonMetadata, step, host);
            Assert.That(result.Ok, Is.True, string.Join(";", result.Diagnostics.Select(item => item.Code + ":" + item.Message)));
            return result.Plan;
        }
        private static void Rejected(FlowCompileResult result, string code = null)
        {
            Assert.That(result.Ok, Is.False); Assert.That(result.Plan, Is.Null);
            if (code != null) Assert.That(result.Diagnostics.Any(item => item.Code == code), Is.True, string.Join(";", result.Diagnostics.Select(item => item.Code + ":" + item.Message)));
        }
        private static FlowCompileResult Read(FlowPlan plan, string source = "{}", string map = "{}") =>
            new FlowCompiledPlanReader().Read(plan.CanonicalJson, plan.HashFormat, plan.PlanHash, source, map);
        private static XElement Property(XElement root, string name) => FlowJsonSchema.Property(root, name);
        private static void Set(XElement root, string name, string json) => FlowJsonCodec.SetProperty(root, name, FlowJsonCodec.ParseJson(json));
        private static XElement FirstAction(XElement root) => root.Descendants().First(value => Property(value, "kind")?.Value == "Action");
        private static FlowCompileResult Mutate(FlowPlan plan, Action<XElement> mutation, bool rehash = true)
        {
            var root = FlowJsonCodec.ParseJson(plan.CanonicalJson); mutation(root); string json = FlowCanonicalJson.Write(root);
            return new FlowCompiledPlanReader().Read(json, plan.HashFormat, rehash ? FlowCanonicalJson.Hash(json) : plan.PlanHash);
        }

        [Test]
        public void NestedControlLegacyJsonAndUnicodeRoundtripWithoutResolvingBusinessTypes()
        {
            string branch = "{\"kind\":\"If\",\"nodeId\":\"if\",\"predicate\":" + True + ",\"then\":" + Action("legacy", "legacy", "\"汉字😀\\n\"") + "}";
            string loop = "{\"kind\":\"BoundedLoop\",\"nodeId\":\"loop\",\"maxIterations\":2,\"predicate\":" + True + ",\"probe\":" + Action("probe") + ",\"body\":" + Sequence("body", branch) + "}";
            var step = new Step(); var host = new Host();
            var original = Compile(Request(Sequence("normal", Action("first", arguments: "{\"n\":1e-7,\"label\":\"中😀\"}"), loop)), step: step, host: host);
            int validationCount = step.Validations, hostCalls = host.Calls;
            var decoded = Read(original); Assert.That(decoded.Ok, Is.True);
            Assert.That(decoded.Plan.CanonicalJson, Is.EqualTo(original.CanonicalJson)); Assert.That(decoded.Plan.PlanHash, Is.EqualTo(original.PlanHash));
            Assert.That(step.Validations, Is.EqualTo(validationCount)); Assert.That(host.Calls, Is.EqualTo(hostCalls));
            Assert.That(decoded.Plan.Cases[0].Normal, Is.TypeOf<FlowSequence>());
            Assert.That(new FlowCompiledPlanReader().Decode(new UTF8Encoding(false, true).GetBytes(original.CanonicalJson), original.HashFormat, original.PlanHash).Ok, Is.True);
        }

























        private static string NestedEnumSchema(int depth)
        {
            string literal = "{}";
            for (int index = 0; index < depth; index++) literal = "{\"x\":" + literal + "}";
            return "{\"type\":\"object\",\"enum\":[" + literal + "]}";
        }
















    }
}
