using System;
using System.Collections.Generic;
using System.Linq;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed partial class FlowPlanV2CompilerTests
    {
        private const string Revision = "11111111-2222-3333-4444-555555555555";
        private sealed class Step : IFlowStep
        {
            public int Executions;
            public string Validate(string runId, string instanceId, string contextJson, string arguments) => "{\"ok\":true}";
            public void Execute(string runId, string instanceId, string contextJson, string arguments) { Executions++; throw new InvalidOperationException("Compile executed a Step."); }
            public string Poll(string a, string b, string c, string d) => throw new InvalidOperationException("Compile polled a Step.");
            public string GetError(string a, string b, string c, string d, string e) => throw new InvalidOperationException();
            public void Cancel(string a, string b, string c, string d) => throw new InvalidOperationException();
            public string Cleanup(string a, string b, string c, string d) => throw new InvalidOperationException();
            public string Restore(string a, string b, string c, string d) => throw new InvalidOperationException();
        }
        private sealed class Host : IFlowPlanValidationHost
        {
            public int Validations;
            public readonly List<Exception> Errors = new();
            public Exception Failure, ReportFailure;
            public string ReportedNode;
            public IEnumerable<FlowDiagnostic> ValidateArguments(FlowStepPlan plan, int index, FlowStepDescriptor descriptor, Func<IFlowStep> createStep)
            {
                Validations++; Assert.That(plan.steps.Length, Is.EqualTo(1));
                if (Failure != null) throw Failure;
                createStep().Validate("", plan.steps[index].instanceId, "{}", plan.steps[index].arguments);
                return Array.Empty<FlowDiagnostic>();
            }
            public IEnumerable<FlowDiagnostic> ValidateLogPolicy(FlowLogRule[] rules) => Array.Empty<FlowDiagnostic>();
            public void ReportValidationException(Exception exception, string instanceId, int index)
            { Errors.Add(exception); ReportedNode = instanceId; if (ReportFailure != null) throw ReportFailure; }
        }
        private static FlowStepRegistry Registry(Step step, string revision = Revision, bool readOnly = true)
        {
            FlowStepRegistrationCandidate Candidate(string id) => new(id, new FlowStepDescriptor {
                stepId = id, typeIdentity = "Project.OriginalStep, Original.Assembly", implementationRevision = revision,
                timeoutSeconds = 1, pollIntervalSeconds = 0.01,
            }, true, () => step, () => new FlowStepMetadata {
                argumentEncoding = "json", argumentSchema = "{\"type\":\"object\",\"properties\":{\"value\":{\"type\":\"number\"}},\"additionalProperties\":false}",
                inputSchema = "{\"type\":\"object\",\"properties\":{\"enabled\":{\"type\":\"boolean\"}},\"additionalProperties\":false}",
                outputSchema = "{\"type\":\"object\",\"properties\":{\"exists\":{\"type\":\"boolean\"}},\"required\":[\"exists\"]}",
                supportsBoundInputs = true, readOnly = readOnly,
            });
            return new FlowStepRegistry(new[] { Candidate("test.action"), Candidate("upilot.console_capture_start") }, error => Assert.Fail(error.ToString()));
        }
        private static string Sequence(string id, params string[] children) => "{\"kind\":\"Sequence\",\"nodeId\":\"" + id + "\",\"children\":[" + string.Join(",", children) + "]}";
        private static string Action(string id, string extra = "", string args = "{}", string step = "test.action") =>
            "{\"kind\":\"Action\",\"nodeId\":\"" + id + "\",\"stepId\":\"" + step + "\",\"arguments\":" + args + extra + "}";
        private const string True = "{\"op\":\"eq\",\"left\":{\"literal\":true},\"right\":{\"literal\":true}}";
        private static string Output(string node, string scope = "currentCase") => "{\"output\":{\"nodeId\":\"" + node + "\",\"scope\":\"" + scope + "\",\"path\":\"/exists\"}}";
        private static string Check(string operand) => "{\"op\":\"eq\",\"left\":" + operand + ",\"right\":{\"literal\":true}}";
        private static string Branch(string id, string predicate, string thenNode, string elseNode = null) =>
            "{\"kind\":\"If\",\"nodeId\":\"" + id + "\",\"predicate\":" + predicate + ",\"then\":" + thenNode + (elseNode == null ? "" : ",\"else\":" + elseNode) + "}";
        private static string Loop(string id, string predicate, string body, string probe = null, int count = 3) =>
            "{\"kind\":\"BoundedLoop\",\"nodeId\":\"" + id + "\",\"maxIterations\":" + count + ",\"predicate\":" + predicate + ",\"body\":" + body + (probe == null ? "" : ",\"probe\":" + probe) + "}";
        private static string Request(string normal, long cap = 500000, string finallyNode = null, string caseExtra = "", string inputs = "{}") =>
            "{\"format\":\"upilot.flow\",\"schemaVersion\":2,\"name\":\"example\",\"budget\":{\"totalMs\":" + cap + "},\"caseDefinitions\":[{\"caseId\":\"case\",\"normal\":" + normal
            + ",\"finally\":" + (finallyNode ?? Sequence("finally")) + caseExtra + "}],\"selection\":[{\"selectionId\":\"row\",\"caseId\":\"case\",\"inputs\":" + inputs + "}]}";
        private static FlowCompileResult Compile(string json, string revision = Revision, bool readOnly = true)
        { var step = new Step(); var result = new FlowPlanCompiler(Registry(step, revision, readOnly), new Host()).Compile(new FlowPlanRequest(json)); Assert.That(step.Executions, Is.Zero); return result; }
        private static void Rejected(FlowCompileResult result, string code = null)
        { Assert.That(result.Ok, Is.False); Assert.That(result.Plan, Is.Null); if (code != null) Assert.That(result.Diagnostics.Any(item => item.Code == code), Is.True, string.Join(";", result.Diagnostics.Select(item => item.Code + ":" + item.Message))); }

        [Test]
        public void StrictArtifactTreePreservesValuesAndRejectsInvalidGrammar()
        {
            const string valid = "{\"message\":\"中\\n\\\"\",\"values\":[null,true,9007199254740993]}";
            var tree = FlowJsonCodec.ParseArtifactJson(valid);
            Assert.That(FlowCanonicalJson.Write(tree), Is.EqualTo(FlowCanonicalJson.Canonicalize(valid)));
            foreach (string invalid in new[] { "{} trailing", "{\"a\":1,}", "{\"a\":1,\"a\":2}", "{\"a\":NaN}", "{\"a\":01}" })
            {
                Assert.Throws<FormatException>(() => FlowJsonCodec.ParseArtifactJson(invalid), invalid);
                Assert.Throws<FormatException>(() => FlowJsonCodec.ValidateArtifactJson(invalid), invalid);
            }
        }

        [TestCase("")]
        [TestCase("  ")]
        [TestCase("测试副标题")]
        public void FileSubtitleIsFrozenWhenPresentAndRejectsNonStringValues(string subtitle)
        {
            string json = Request(Sequence("normal"));
            var original = Compile(json);
            var titled = Compile(json.Insert(1, "\"subtitle\":\"" + subtitle + "\","));
            Assert.That(original.Ok, Is.True);
            Assert.That(titled.Ok, Is.True);
            Assert.That(titled.Plan.Subtitle, Is.EqualTo(subtitle.Trim()));
            Assert.That(titled.Plan.PlanHash == original.Plan.PlanHash, Is.EqualTo(string.IsNullOrWhiteSpace(subtitle)));
            Assert.That(titled.Plan.Cases.Single().CaseId, Is.EqualTo("case"));
            Rejected(Compile(json.Insert(1, "\"subtitle\":42,")));
        }

        [Test]
        public void SuiteCaseAndSelectionSubtitlesRoundTripWithoutChangingIdentities()
        {
            var root = FlowJsonCodec.ParseJson(Request(Sequence("normal")));
            var definition = FlowJsonSchema.Property(root, "caseDefinitions").Elements().Single();
            var row = FlowJsonSchema.Property(root, "selection").Elements().Single();
            foreach (var pair in new[] { (root, " 套件 😀 "), (definition, " 用例 "), (row, " 数据行 ") })
                FlowJsonCodec.SetProperty(pair.Item1, "subtitle", FlowJsonCodec.ParseJson("\"" + pair.Item2 + "\""));
            var compiled = Compile(FlowJsonCodec.WriteJson(root));
            Assert.That(compiled.Ok, Is.True);
            var restored = new FlowCompiledPlanReader().Read(compiled.Plan.CanonicalJson, compiled.Plan.HashFormat, compiled.Plan.PlanHash);
            Assert.That(restored.Ok, Is.True, string.Join(";", restored.Diagnostics.Select(item => item.Message)));
            Assert.That(restored.Plan.Subtitle, Is.EqualTo("套件 😀"));
            Assert.That(restored.Plan.Cases.Single().Subtitle, Is.EqualTo("用例"));
            Assert.That(restored.Plan.Suite.Selection.Single().Subtitle, Is.EqualTo("数据行"));
            Assert.That(restored.Plan.Cases.Single().CaseId, Is.EqualTo("case"));
            Assert.That(restored.Plan.Suite.Selection.Single().SelectionId, Is.EqualTo("row"));
            foreach (var node in new[] { definition, row })
            {
                FlowJsonCodec.SetProperty(node, "subtitle", FlowJsonCodec.ParseJson("42"));
                Rejected(Compile(FlowJsonCodec.WriteJson(root)), "FLOW_STRING_REQUIRED");
                FlowJsonCodec.SetProperty(node, "subtitle", FlowJsonCodec.ParseJson("\"\""));
            }
        }

        [Test]
        public async System.Threading.Tasks.Task LargeCheckpointStringRoundTripsWithoutChangingBytes()
        {
            await System.Threading.Tasks.Task.Run(() => {
                const string segment = "message\\n\"quoted\"\\path中";
                string value = string.Concat(Enumerable.Repeat(segment, 300000));
                string escaped = segment.Replace("\\", "\\\\").Replace("\"", "\\\"");
                string json = "\"" + string.Concat(Enumerable.Repeat(escaped, 300000)) + "\"";
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                var tree = FlowJsonCodec.ParseArtifactJson(json);
                long parseMs = elapsed.ElapsedMilliseconds;
                Assert.That(tree.Value == value, Is.True, "Long JSON text must retain every original character.");
                Assert.That(FlowJsonCodec.ParseJson(FlowJsonCodec.WriteJson(tree)).Value == value, Is.True);
                Assert.That(parseMs, Is.LessThan(15000), "Long text chunk assembly must remain bounded.");
                TestContext.WriteLine("Large checkpoint string chars=" + value.Length
                    + "; parseMs=" + parseMs + "; roundTripMs=" + elapsed.ElapsedMilliseconds);
            });
        }

        [Test]
        public void CanonicalGoldenSortsEscapesNumbersAndHashesExactUtf8()
        {
            const string input = "{\"z\":-0.0,\"s\":\"中\\n\\\"\\\\\\u0001\",\"a\":[1.2300,1e-7,1e20,1e21,9007199254740993]}";
            const string expected = "{\"a\":[1.23,1e-7,100000000000000000000,1e21,9007199254740993],\"s\":\"中\\n\\\"\\\\\\u0001\",\"z\":0}";
            Assert.That(FlowCanonicalJson.Canonicalize(input), Is.EqualTo(expected));
            Assert.That(FlowCanonicalJson.Canonicalize(expected), Is.EqualTo(expected));
            Assert.That(FlowCanonicalJson.Hash(expected), Is.EqualTo("49d315602a1ae906d5db4e9f7c73464e2ed2fb4aec3ad342cf8dcf241cfb5bc9"));
            var document = FlowJsonCodec.ParseObject("{\"inputs\":{\"value\":3},\"values\":[true,null,\"x\"]}");
            var before = document.ToString();
            Assert.That(FlowJsonCodec.WriteJson(document.Element("inputs")), Is.EqualTo("{\"value\":3}"));
            Assert.That(FlowJsonCodec.WriteJson(document.Element("values")), Is.EqualTo("[true,null,\"x\"]"));
            FlowJsonCodec.SetProperty(document, "non/xml", FlowJsonCodec.ParseJson("7"));
            Assert.That(FlowJsonCodec.WriteJson(document.Elements().Last()), Is.EqualTo("7"));
            document.Elements().Last().Remove();
            Assert.That(document.ToString(), Is.EqualTo(before));
        }
































    }
}
