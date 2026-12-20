#if UNITY_EDITOR && UPILOT
using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using CodingRiver.UPilot.Flow;
using CodingRiver.UPilot.Flow.Core;

namespace CodingRiver.UPilot.Acceptance
{
    [FlowStep("acceptance.checkpoint_json_contract", Subtitle = "验证检查点序列化", Description = "验证严格 JSON 复用、与原数据分离的缓存树，以及缓存预热读取后的检查点来源。")]
    public sealed partial class CheckpointJsonContractStep : FlowPhasedStepBase, IFlowStepMetadataProvider
    {
        private Task _work;
        private CancellationTokenSource _cancel;
        private bool _observed;
        public FlowStepMetadata DescribeMetadata() => new() {
            argumentEncoding = "json", argumentSchema = "{\"type\":\"object\",\"additionalProperties\":false}",
            inputSchema = "{}", outputSchema = "{}", allowedModes = new[] { "edit" },
            requirements = new[] { "authoritativeEditor" }, recoverySupport = "unsupported"
        };
        public override string Validate(string r, string i, string c, string a) => ValidationOk();
        public override void Execute(string r, string i, string c, string a)
            => ProposePhase(r, i, "contract", "acceptance.checkpoint-json", "{}");
        public override void ExecuteCommittedPhase(FlowCommittedPhase phase)
        {
            RequirePhase(phase, "acceptance.checkpoint-json");
            if (_work != null) throw new InvalidOperationException("Contract already dispatched.");
            string root = Path.GetFullPath(Path.Combine(UnityEngine.Application.dataPath, ".."));
            string fixture = Path.Combine(root, "Logs/UPilot/Development/checkpoint-json/fixture");
            string result = Path.Combine(root, "Logs/UPilot/Development/checkpoint-json", phase.RunId + ".json");
            _cancel = new CancellationTokenSource(); var token = _cancel.Token;
            long deadline = phase.DeadlineUtcMs;
            void Guard()
            {
                token.ThrowIfCancellationRequested();
                if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= deadline) throw new TimeoutException("Original checkpoint contract deadline expired.");
            }
            _work = Task.Run(async () => {
                VerifyMetadataIsolation();
                VerifyStrictCache(Guard);
                await Task.WhenAll(Enumerable.Range(0, 4).Select(worker => Task.Run(() => {
                    for (int index = 0; index < 32; index++)
                    {
                        Guard();
                        const string json = "{\"a\":1,\"text\":\"中文😀\",\"value\":false}";
                        var tree = Parse(json);
                        Check(FlowJsonSchema.Property(tree, "value").Value == "false", "parallel detached read");
                        FlowJsonSchema.Property(tree, "value").Value = "true";
                    }
                }, token)));
                Guard();
                string json = File.ReadAllText(Path.Combine(fixture, "checkpoint.json"), new UTF8Encoding(false, true));
                var timer = Stopwatch.StartNew();
                var checkpoint = FlowCheckpointEvidenceStore.Read(json, fixture, Guard);
                long decodeMs = timer.ElapsedMilliseconds;
                VerifyIndexedShape(checkpoint, Guard);
                timer.Restart();
                Check(FlowV2CheckpointValidator.ValidateSuite(checkpoint).StructurallyValid, "original real checkpoint");
                long firstValidateMs = timer.ElapsedMilliseconds;
                timer.Restart();
                Check(FlowV2CheckpointValidator.ValidateSuite(checkpoint).StructurallyValid, "warm real checkpoint");
                long warmValidateMs = timer.ElapsedMilliseconds;
                var record = checkpoint.activeChild.header.steps.Last(item => item.inputsFrozen && item.boundInputsJson.Contains("\"actual\":false"));
                string original = record.boundInputsJson, originalHash = record.boundInputsSha256;
                record.boundInputsSha256 = new string('0', 64);
                Check(!FlowV2CheckpointValidator.ValidateSuite(checkpoint).StructurallyValid, "warm cache still rejects a wrong hash");
                record.boundInputsJson = original.Replace("\"actual\":false", "\"actual\":true");
                record.boundInputsSha256 = FlowCanonicalJson.Hash(record.boundInputsJson);
                var changed = FlowV2CheckpointValidator.ValidateSuite(checkpoint);
                Check(!changed.StructurallyValid && changed.Diagnostics.Any(d => d.Code == "FLOW_CHECKPOINT_INPUT_PROVENANCE_INVALID"),
                    "a correct hash cannot authorize a changed source value");
                record.boundInputsJson = original; record.boundInputsSha256 = originalHash;
                Check(FlowV2CheckpointValidator.ValidateSuite(checkpoint).StructurallyValid, "rejected draft did not poison later validation");
                long originalDeadline = checkpoint.suite.deadlineUtcMs;
                checkpoint.suite.deadlineUtcMs++;
                Check(!FlowV2CheckpointValidator.ValidateSuite(checkpoint).StructurallyValid, "warm cache cannot renew the accepted deadline");
                checkpoint.suite.deadlineUtcMs = originalDeadline;
                VerifyOwnedBindingExpectations(checkpoint, Guard);
                Guard();
                File.WriteAllText(result, "{\"decodeMs\":" + decodeMs + ",\"firstValidateMs\":" + firstValidateMs
                    + ",\"warmValidateMs\":" + warmValidateMs + ",\"sourceRunId\":\"" + checkpoint.activeChild.header.runId
                    + "\",\"strictCacheVerified\":true,\"provenanceVerified\":true,\"originalDeadlineVerified\":true}", new UTF8Encoding(false));
            }, token);
        }
        public override string Poll(string r, string i, string c, string a)
        {
            if (_work?.IsCompleted == true && !_observed)
            {
                _observed = true;
                try { _work.GetAwaiter().GetResult(); Succeed(); }
                catch (Exception error) { UnityEngine.Debug.LogException(error); Fail("CHECKPOINT_JSON_CONTRACT_FAILED", error.Message, error.ToString()); }
            }
            return base.Poll(r, i, c, a);
        }
        public override void Cancel(string r, string i, string c, string a) => _cancel?.Cancel();
        public override string Cleanup(string r, string i, string c, string a)
        {
            _cancel?.Cancel();
            if (_work != null && !_work.IsCompleted) return ResultJson("Running");
            if (_work != null && !_observed)
            {
                try { _work.GetAwaiter().GetResult(); }
                catch (OperationCanceledException) { }
                catch (Exception error) { UnityEngine.Debug.LogException(error); return ResultJson("Failed", "CHECKPOINT_JSON_WORKER_FAILED"); }
                _observed = true;
            }
            _cancel?.Dispose(); _cancel = null;
            return ResultJson("Succeeded");
        }
        private static XElement Parse(string json)
        {
            try { return (XElement)typeof(FlowJsonCodec).GetMethod("ParseArtifactJson", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, new object[] { json }); }
            catch (TargetInvocationException error) { throw error.InnerException ?? error; }
        }
        private static void Reject(Action action, string label)
        {
            try { action(); }
            catch (FormatException) { return; }
            throw new InvalidDataException("CHECKPOINT_JSON_ACCEPTED_INVALID: " + label);
        }
        private static void Check(bool value, string message)
        { if (!value) throw new InvalidDataException("CHECKPOINT_JSON_ASSERT: " + message); }
        private static void VerifyMetadataIsolation()
        {
            var schema = typeof(FlowV2PersistenceCodec).Assembly.GetType("CodingRiver.UPilot.Flow.Core.FlowV2CheckpointSchema", true);
            var fields = schema.GetMethod("Fields", BindingFlags.Static | BindingFlags.NonPublic, null, new[] { typeof(Type) }, null);
            FieldInfo[] Read(Type type) => (FieldInfo[])fields.Invoke(null, new object[] { type });
            var first = Read(typeof(FlowSuiteCheckpointV2));
            var names = first.Select(field => field.Name).ToArray();
            first[0] = null;
            Check(Read(typeof(FlowSuiteCheckpointV2)).Select(field => field.Name).SequenceEqual(names), "metadata arrays remain detached after warm lookup");
            bool rejected = false;
            try { Read(typeof(CheckpointJsonContractStep)); }
            catch (TargetInvocationException error) when (error.InnerException is InvalidDataException) { rejected = true; }
            Check(rejected, "warm metadata cannot admit a project-defined type");
        }
        private static void VerifyIndexedShape(FlowSuiteCheckpointV2 checkpoint, Action guard)
        {
            var codec = new FlowV2PersistenceCodec();
            string canonical = codec.SerializeSuiteCheckpoint(checkpoint, false);
            var reordered = FlowJsonCodec.ParseJson(canonical);
            foreach (var node in reordered.DescendantsAndSelf().ToArray())
            {
                if ((string)node.Attribute("type") != "object") continue;
                var fields = node.Elements().Reverse().ToArray();
                node.RemoveNodes(); node.Add(fields);
            }
            string shuffled = FlowJsonCodec.WriteJson(reordered);
            Check(codec.SerializeSuiteCheckpoint(codec.DeserializeSuiteCheckpoint(shuffled), false) == canonical,
                "all nested object field orders preserve exact checkpoint values");
            void RejectShape(Action<XElement> change, string label)
            {
                guard();
                var root = FlowJsonCodec.ParseJson(canonical); change(root);
                bool rejected = false;
                try { codec.DeserializeSuiteCheckpoint(FlowJsonCodec.WriteJson(root)); }
                catch (Exception error) when (error is FormatException || error is InvalidDataException) { rejected = true; }
                Check(rejected, label);
            }
            RejectShape(root => FlowJsonSchema.Property(root, "revision").Remove(), "missing required field");
            RejectShape(root => root.Add(new XElement("unknown", new XAttribute("type", "null"))), "unknown field");
            RejectShape(root => root.Add(new XElement(FlowJsonSchema.Property(root, "revision"))), "duplicate field");
            RejectShape(root => FlowJsonSchema.Property(root, "revision").Name = "Revision", "field name is case sensitive");
            RejectShape(root => {
                var suite = FlowJsonSchema.Property(root, "suite");
                FlowJsonSchema.Property(suite, "cursor").SetAttributeValue("type", "string");
            }, "nested field type remains strict");
            var first = codec.DeserializeSuiteCheckpoint(shuffled);
            first.suite.suiteRunId = "changed-copy";
            Check(codec.SerializeSuiteCheckpoint(codec.DeserializeSuiteCheckpoint(shuffled), false) == canonical,
                "decoder-local index cannot leak a mutable graph across reads");
        }
        private static void VerifyStrictCache(Action guard)
        {
            const string json = "{\"a\":1,\"text\":\"中文😀\",\"value\":false}";
            var first = Parse(json); FlowJsonSchema.Property(first, "value").Value = "true";
            first.Add(new XElement("poison", new XAttribute("type", "boolean"), "true"));
            Check(FlowCanonicalJson.Write(Parse(json)) == json, "cached tree is independent of caller mutation");
            foreach (string bad in new[] { "{\"a\":1,\"a\":2}", "{\"a\":1,\"\\u0061\":2}", "{\"a\":1,}", "[1,]", "{\"a\":01}", "{\"a\":1e999}", "{}{}", "{\"a\":NaN}" })
            {
                guard(); Reject(() => Parse(bad), "cold strict syntax"); Reject(() => Parse(bad), "repeated strict syntax");
            }
            Reject(() => FlowCanonicalJson.Canonicalize("\"\\ud800\""), "decoded Unicode surrogate");
            Check(FlowCanonicalJson.Canonicalize("{\"b\":null,\"a\":1.00e0}") == "{\"a\":1,\"b\":null}", "canonical bytes and numeric spelling");
            string schema = "{\"type\":\"object\",\"properties\":{\"value\":{\"type\":\"boolean\"}},\"additionalProperties\":false}";
            FlowJsonSchema.Parse(schema);
            Reject(() => FlowJsonSchema.Parse(schema.Replace("boolean", "unsupported")), "schema checked after syntax reuse");
            Reject(() => FlowJsonSchema.Parse("[]"), "schema object requirement");
            for (int index = 0; index < 300; index++)
            {
                guard(); Parse("{\"key\":" + index + ",\"text\":\"" + new string('x', 2048) + "\"}");
            }
            var type = typeof(FlowJsonCodec);
            object gate = type.GetField("ArtifactCacheLock", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            lock (gate)
            {
                var cache = (IDictionary)type.GetField("ArtifactCache", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
                int characters = (int)type.GetField("_artifactCacheCharacters", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
                Check(cache.Count <= 256 && characters <= 262144 && characters == cache.Keys.Cast<string>().Sum(key => key.Length), "bounded cache accounting after eviction");
            }
            Check(FlowCanonicalJson.Write(Parse(json)) == json, "evicted input is revalidated without loss");
        }
    }
}
#endif
