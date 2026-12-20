using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using CodingRiver.UPilot.Flow.Core;
using CodingRiver.UPilot.Flow.Yaml;
using NUnit.Framework;

namespace CodingRiver.UPilot.Tests
{
    public sealed class FlowYamlExpansionContractTests
    {
        private static string Hash(byte[] bytes) { using var sha = SHA256.Create(); return string.Concat(sha.ComputeHash(bytes).Select(b => b.ToString("x2"))); }
        private static string Repository => Path.GetFullPath(Path.Combine(UnityEngine.Application.dataPath, "../../.."));
        private static string Read(string text, out string receipt)
        { var bytes = new UTF8Encoding(false, true).GetBytes(text); return FlowPlanSourceReader.Read(bytes, "test.flow.yaml", Hash(bytes), out receipt).Json; }
        private static string Request(string path)
        {
            var bytes = File.ReadAllBytes(path);
            return new FlowYamlCodec().SerializeJsonCompatible(new System.Collections.Generic.Dictionary<string, object> {
                ["contract"] = "upilot.flow.yaml-import/3", ["sourceFormat"] = "native-yaml", ["source"] = new System.Collections.Generic.Dictionary<string, object> {
                    ["rawBase64"] = Convert.ToBase64String(bytes), ["sourcePath"] = path, ["expectedSha256"] = Hash(bytes) } });
        }
        [Test] public void EscapedOccurrencePropertyRoundTripsAsAnIndependentJsonValue()
        {
            var shared = FlowStepJsonCodec.ParseObject("{\"created/run/1\":{\"kind\":\"folder\",\"nested/id\":true},\"created/run/10\":null}");
            var receipt = FlowSchemaApi.Property(shared, "created/run/1");
            var copy = FlowStepJsonCodec.ParseObject(FlowCapabilityJson.Json(receipt));
            Assert.That(FlowCapabilityJson.String(copy, "kind"), Is.EqualTo("folder"));
            Assert.That(FlowSchemaApi.Property(copy, "nested/id").Value, Is.EqualTo("true"));
            Assert.That(FlowCapabilityJson.Json(FlowSchemaApi.Property(shared, "created/run/10")), Is.EqualTo("null"));
            Assert.That(FlowSchemaApi.Property(shared, "created/other/1"), Is.Null);
        }

        [Test] public void NativeReaderPreservesTypesNumericTokensAndSourceCoordinates()
        {
            var json = Read("format: upilot.flow\nschemaVersion: 2\nvalues: [9007199254740993, 1.234567890123456789, true, null, 'true', yes]\n", out var receipt);
            StringAssert.Contains("9007199254740993", json); StringAssert.Contains("1.234567890123456789", json);
            var root = FlowJsonCodec.ParseObject(json); var values = FlowSchemaApi.Property(root, "values").Elements().ToArray();
            Assert.That(values.Select(v => (string)v.Attribute("type")), Is.EqualTo(new[] { "number", "number", "boolean", "null", "string", "string" }));
            Assert.That(FlowSchemaApi.Property(FlowSchemaApi.Property(root, "sourceMap"), "values[0]"), Is.Not.Null);
            StringAssert.Contains("rawBase64", receipt);
        }
        [Test] public void NativeReaderBindsHashToOriginalBomBytes()
        {
            var bytes = new byte[] { 239, 187, 191 }.Concat(Encoding.UTF8.GetBytes("format: upilot.flow\nschemaVersion: 2\n")).ToArray();
            var request = FlowPlanSourceReader.Read(bytes, "bom.yaml", Hash(bytes), out var receipt);
            StringAssert.Contains("\"hasUtf8Bom\":true", receipt); StringAssert.Contains(Hash(bytes), request.Json);
            Assert.Throws<FormatException>(() => FlowPlanSourceReader.Read(bytes, "bom.yaml", new string('0', 64), out _));
        }
        [Test] public void NativeReaderRejectsAmbiguousOrExpandableYamlBeforeCompilation()
        {
            foreach (string source in new[] { "a: 1\na: 2", "a: &x 1\nb: *x", "a: !custom value", "a: 1\n---\nb: 2", "? [a,b]\n: 1", "<<: {}", "format: wrong", "format: upilot.flow\nsource: {}" })
                Assert.Catch<Exception>(() => Read(source, out _), source);
            Assert.Catch<Exception>(() => Read("format: upilot.flow\na: " + new string('[', 70) + "0" + new string(']', 70), out _));
        }
        [Test] public void TypedComparisonsKeepIntegerPrecisionAndNullSemantics()
        {
            Assert.That(OutputAssertionStep.Compare("integer", "9007199254740993", "9007199254740992", "gt"), Is.True);
            Assert.That(OutputAssertionStep.Compare("integer", "9223372036854775807", "-9223372036854775808", "approx", 1), Is.False);
            Assert.That(OutputAssertionStep.Compare("number", "9007199254740993.1", "9007199254740993.2", "ne"), Is.True);
            Assert.That(OutputAssertionStep.Compare("number", "1.005", "1.0", "approx", 0.01), Is.True);
            Assert.That(OutputAssertionStep.Compare("string", "\"Flow YAML\"", "\"Flow\"", "contains"), Is.True);
            Assert.That(OutputAssertionStep.Compare("boolean", "true", "false", "ne"), Is.True);
            Assert.That(OutputAssertionStep.Compare("null", "null", "null", "eq"), Is.True);
            Assert.Throws<FormatException>(() => OutputAssertionStep.Compare("null", "\"null\"", "null", "eq"));
        }
        [Test] public void AssertionMetadataRequiresConcreteBindingsAndExplicitTolerance()
        {
            foreach (var step in new OutputAssertionStep[] { new StringOutputAssertionStep(), new BooleanOutputAssertionStep(), new IntegerOutputAssertionStep(), new NumberOutputAssertionStep(), new NullOutputAssertionStep() })
            {
                var metadata = step.DescribeMetadata(); Assert.That(metadata.supportsBoundInputs && metadata.readOnly, Is.True);
                var schema = FlowStepJsonCodec.ParseObject(metadata.inputSchema);
                Assert.That(FlowSchemaApi.Property(FlowSchemaApi.Property(FlowSchemaApi.Property(schema, "properties"), "actual"), "type").Value, Is.Not.Empty);
            }
            StringAssert.Contains("false", new NumberOutputAssertionStep().Validate("", "", "{}", "{\"op\":\"approx\"}"));
            StringAssert.Contains("false", new BooleanOutputAssertionStep().Validate("", "", "{}", "{\"op\":\"gt\"}"));
            StringAssert.Contains("true", new IntegerOutputAssertionStep().Validate("", "", "{}", "{\"op\":\"ge\"}"));
        }
        private static FlowNativeResourceRequest Resource(string payload) => new("run-test", "op-test", "create", "run-test/resource/Workspace/case", FlowNativeResourceKind.Workspace, payload, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 60000);
        private static FlowCommittedResourcePhase Phase(FlowNativeResourceRequest request, FlowNativeResourceObservation facts, FlowNativeResourceOperation operation) => new(request, operation, Guid.NewGuid().ToString("N"), facts.FactsJson);
        [Test] public async Task WorkspaceWorkerVerifiesFilesAndReleasesOnlyItsExactDirectory()
        {
            var native = new FlowUnityNativeResources(null, Path.GetDirectoryName(UnityEngine.Application.dataPath), "editor-test");
            var request = Resource("{\"files\":[{\"path\":\"nested/file.txt\",\"content\":\"hello\"}]}");
            var prepared = native.Prepare(request);
            var acquired = await Task.Run(() => native.ExecuteFrozen(Phase(request, prepared, FlowNativeResourceOperation.Acquire), () => { }));
            var verified = await Task.Run(() => native.ExecuteFrozen(Phase(request, acquired, FlowNativeResourceOperation.Verify), () => { }));
            Assert.That(verified.Verified, Is.True, verified.ErrorCode);
            string path = FlowCapabilityJson.String(FlowStepJsonCodec.ParseObject(verified.FactsJson), "path");
            string project = Path.GetDirectoryName(UnityEngine.Application.dataPath);
            Assert.That(Path.GetDirectoryName(path), Is.EqualTo(UPilotOutputPaths.Resolve(UPilotOutputPaths.FlowWorkspaces, project)));
            Assert.That(File.ReadAllText(Path.Combine(path, "nested/file.txt")), Is.EqualTo("hello"));
            var released = await Task.Run(() => native.ExecuteFrozen(Phase(request, verified, FlowNativeResourceOperation.Release), () => { }));
            Assert.That(released.Verified, Is.True, released.ErrorCode); Assert.That(Directory.Exists(path), Is.False);
        }
        [Test] public void WorkspaceRejectsTraversalDuplicatePathsAndCodeImport()
        {
            var native = new FlowUnityNativeResources(null, Path.GetDirectoryName(UnityEngine.Application.dataPath), "editor-test");
            foreach (string payload in new[] { "{\"ownedPaths\":[\"../outside\"]}", "{\"ownedPaths\":[\"a\",\"A\"]}", "{\"importAssets\":true,\"ownedPaths\":[\"script.cs\"]}" })
                Assert.Throws<FormatException>(() => native.Prepare(Resource(payload)), payload);
            Assert.That((int)FlowNativeResourceKind.UnityTestRun, Is.EqualTo(7)); Assert.That((int)FlowNativeResourceKind.Workspace, Is.EqualTo(8));
        }
        [Test] public async Task WorkspaceLeavesForeignInventoryUntouchedWhenReleaseIsUnverified()
        {
            var native = new FlowUnityNativeResources(null, Path.GetDirectoryName(UnityEngine.Application.dataPath), "editor-test");
            var request = Resource("{}"); var prepared = native.Prepare(request);
            var acquired = await Task.Run(() => native.ExecuteFrozen(Phase(request, prepared, FlowNativeResourceOperation.Acquire), () => { }));
            string path = FlowCapabilityJson.String(FlowStepJsonCodec.ParseObject(acquired.FactsJson), "path");
            var released = await Task.Run(() => {
                File.WriteAllText(Path.Combine(path, "foreign.txt"), "preserve");
                return native.ExecuteFrozen(Phase(request, acquired, FlowNativeResourceOperation.Release), () => { });
            });
            Assert.That(released.Verified, Is.False); Assert.That(File.ReadAllText(Path.Combine(path, "foreign.txt")), Is.EqualTo("preserve"));
            // Unit fixture owns the intentionally foreign file; remove it explicitly, then use the resource's release.
            await Task.Run(() => File.Delete(Path.Combine(path, "foreign.txt")));
            var cleanup = await Task.Run(() => native.ExecuteFrozen(Phase(request, acquired, FlowNativeResourceOperation.Release), () => { }));
            Assert.That(cleanup.Verified, Is.True);
        }
        [Test] public async Task NativeSmokeCompilesEightCasesThroughPublicImportWithoutStarting()
        {
            string path = Path.Combine(Repository, "Tests~/UPilot.Tests/Tests/Flow/Suites/NativeSmoke.flow.yaml");
            string request = await Task.Run(() => Request(path));
            string json = await FlowClient.ImportFlowYamlPlanJsonAsync(request);
            var result = FlowStepJsonCodec.ParseObject(json);
            Assert.That(FlowCapabilityJson.Boolean(result, "ok"), Is.True, json);
            Assert.That(FlowCapabilityJson.Boolean(result, "started"), Is.False);
            string authored = FlowCapabilityJson.String(result, "authoredPlanJson");
            var plan = FlowStepJsonCodec.ParseObject(authored);
            Assert.That(FlowSchemaApi.Property(plan, "caseDefinitions").Elements().Count(), Is.EqualTo(8));
            var items = FlowSuiteSource.Read(plan, out var field, out var group, required: true);
            Assert.That(field, Is.EqualTo("suite.items"));
            Assert.That(group, Is.EqualTo("流程编排"));
            Assert.That(items.Elements().Count(), Is.EqualTo(8));
            var source = FlowSchemaApi.Property(result, "sources").Elements().Single();
            Assert.That(FlowSchemaApi.Property(source, "selectionIds").Elements().Select(value => value.Value),
                Is.EqualTo(items.Elements().Select(row => FlowCapabilityJson.String(row, "selectionId"))));
        }
        [Test] public void ExpectedFailureRemainsAnExplicitCasePolicy()
        {
            var plan = FlowStepJsonCodec.ParseObject(Read(File.ReadAllText(Path.Combine(Repository, "Tests~/UPilot.Tests/Tests/Flow/Suites/NativeSmoke.flow.yaml")), out _));
            var negative = FlowSchemaApi.Property(plan, "caseDefinitions").Elements().Single(c => FlowCapabilityJson.String(c, "caseId") == "expected_failure");
            Assert.That(FlowSchemaApi.Property(negative, "expectedErrorCodes").Elements().Single().Value, Is.EqualTo("FLOW_ASSERT_OUTPUT_MISMATCH"));
            Assert.That(FlowSchemaApi.Property(negative, "finally"), Is.Not.Null);
        }
    }
}
