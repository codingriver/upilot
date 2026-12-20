using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Text.RegularExpressions;
using CodingRiver.UPilot.Execution;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests
{
    public sealed class UPilotExecutionResourceTests
    {
        private sealed class DumpCallbackFixture
        {
            public int Calls;
            public int FailingValue
            {
                get
                {
                    Calls++;
                    throw new InvalidOperationException("OBJECT_DUMP_CONTROLLED_GETTER_FAILURE");
                }
            }
            public int OtherValue => 17;
        }

        [Test]
        public async Task ObjectDumpRequiresOptInAndPreservesCallbackFailure()
        {
            var service = new UPilotExecutionService(null);
            int enqueued = 0;
            ExecutionContractException rejected = null;
            await service.HandleObjectDumpAsync("dump-denied", JsonUtility.ToJson(new ObjectDumpMessage
            {
                payload = new ObjectDumpPayload { sessionId = "not-resolved", handle = "not-resolved" },
            }), CancellationToken.None,
                action => { enqueued++; action(); },
                result => { Assert.Fail("An unacknowledged dump must not run."); return Task.CompletedTask; },
                error => { rejected = error; return Task.CompletedTask; });
            Assert.That(enqueued, Is.Zero);
            Assert.That(rejected?.Code, Is.EqualTo("OBJECT_DUMP_OPT_IN_REQUIRED"));
            Assert.That(rejected.Detail["sideEffectsMayHaveOccurred"], Is.False);

            var session = service.Sessions.Open("object dump contract", 60, 4, 1, 1, 1);
            try
            {
                var fixture = new DumpCallbackFixture();
                var handle = session.Store("object", fixture);
                ObjectDumpResultPayload observed = null;
                foreach (var ignored in new[] { Array.Empty<string>(), new[] { "System.Int32" } })
                {
                    await service.HandleObjectDumpAsync("dump-capped", JsonUtility.ToJson(new ObjectDumpMessage
                    {
                        payload = new ObjectDumpPayload { sessionId = session.Id, handle = handle, allowUserCode = true,
                            maxFieldsPerNode = 1, maxTotalNodes = 2, ignoreTypes = ignored },
                    }), CancellationToken.None,
                        action => { enqueued++; action(); },
                        result => { observed = result; return Task.CompletedTask; },
                        error => { Assert.Fail(error.Code + ": " + error.Message); return Task.CompletedTask; });
                    Assert.That(observed.root.children.Length, Is.EqualTo(1));
                    Assert.That(observed.totalNodes, Is.EqualTo(2));
                    Assert.That(fixture.Calls, Is.Zero, "The per-node limit must prevent property invocation.");
                }
                LogAssert.Expect(LogType.Error, new Regex(@"csharp_object_dump failed reading .*FailingValue:[\s\S]*OBJECT_DUMP_CONTROLLED_GETTER_FAILURE[\s\S]*get_FailingValue"));
                await service.HandleObjectDumpAsync("dump-opted-in", JsonUtility.ToJson(new ObjectDumpMessage
                {
                    payload = new ObjectDumpPayload { sessionId = session.Id, handle = handle, allowUserCode = true },
                }), CancellationToken.None,
                    action => { enqueued++; action(); },
                    result => { observed = result; return Task.CompletedTask; },
                    error => { Assert.Fail(error.Code + ": " + error.Message); return Task.CompletedTask; });
                Assert.That(enqueued, Is.EqualTo(3));
                Assert.That(fixture.Calls, Is.EqualTo(1));
                Assert.That(observed.root.children.Single(node => node.name == ".FailingValue").value,
                    Does.Contain("InvalidOperationException").And.Contain("get_FailingValue"));
                Assert.That(observed.root.children.Single(node => node.name == ".OtherValue").value, Is.EqualTo("17"));
            }
            finally { service.Sessions.Close(session.Id); }
        }































        [Test]
        public void ExecutionLimitsPreserveDefaultsAndExplicitBoundaries()
        {
            var defaults = UPilotExecutionService.ParseLimits("{}");
            Assert.That(JsonUtility.ToJson(defaults), Is.EqualTo(JsonUtility.ToJson(new ExecutionLimitsPayload())));
            var partial = UPilotExecutionService.ParseLimits("{\"timeoutMs\":17}");
            Assert.That(partial.timeoutMs, Is.EqualTo(17));
            partial.timeoutMs = defaults.timeoutMs;
            Assert.That(JsonUtility.ToJson(partial), Is.EqualTo(JsonUtility.ToJson(defaults)));

            var minimum = UPilotExecutionService.ParseLimits("{\"timeoutMs\":1,\"maxStatements\":1,\"maxLoopIterations\":1,\"maxCalls\":1,\"maxAllocations\":1,\"maxRecursion\":1,\"maxResultBytes\":1024,\"maxAwaits\":1,\"maxArrayElements\":1}");
            var maximum = UPilotExecutionService.ParseLimits("{\"timeoutMs\":30000,\"maxStatements\":100000,\"maxLoopIterations\":100000,\"maxCalls\":100000,\"maxAllocations\":100000,\"maxRecursion\":256,\"maxResultBytes\":1048576,\"maxAwaits\":100000,\"maxArrayElements\":1000000}");
            Assert.That(new[] { minimum.timeoutMs, minimum.maxStatements, minimum.maxLoopIterations, minimum.maxCalls,
                minimum.maxAllocations, minimum.maxRecursion, minimum.maxResultBytes, minimum.maxAwaits, minimum.maxArrayElements },
                Is.EqualTo(new[] { 1, 1, 1, 1, 1, 1, 1024, 1, 1 }));
            Assert.That(new[] { maximum.timeoutMs, maximum.maxStatements, maximum.maxLoopIterations, maximum.maxCalls,
                maximum.maxAllocations, maximum.maxRecursion, maximum.maxResultBytes, maximum.maxAwaits, maximum.maxArrayElements },
                Is.EqualTo(new[] { 30000, 100000, 100000, 100000, 100000, 256, 1048576, 100000, 1000000 }));
        }

        [Test]
        public void InvalidExecutionLimitsFailBeforeEvaluationInBothProfiles()
        {
            var bounds = new Dictionary<string, (int min, int max)> {
                ["timeoutMs"] = (1, 30000), ["maxStatements"] = (1, 100000),
                ["maxLoopIterations"] = (1, 100000), ["maxCalls"] = (1, 100000),
                ["maxAllocations"] = (1, 100000), ["maxRecursion"] = (1, 256),
                ["maxResultBytes"] = (1024, 1048576), ["maxAwaits"] = (1, 100000),
                ["maxArrayElements"] = (1, 1000000),
            };
            foreach (string profile in new[] { "", "reflection-expression" })
            {
                foreach (var entry in bounds)
                foreach (string invalid in new[] { "-1", "0", (entry.Value.min - 1).ToString(),
                    (entry.Value.max + 1).ToString(), "2147483648", "1.5", "\"1\"", "true", "null" })
                    Reject("{\"" + entry.Key + "\":" + invalid + "}", profile, "limits." + entry.Key);
                Reject("{\"resultMode\":\"string\"}", profile, "limits.resultMode");
                Reject("{\"unknown\":1}", profile, "limits.unknown");
                Reject("{\"timeoutMs\":1,\"timeoutMs\":2}", profile, "limits");
            }

            void Reject(string json, string profile, string path)
            {
                var error = Assert.Throws<ExecutionContractException>(() =>
                    UPilotExecutionService.ValidateEvaluationPayload(new CSharpEvalPayload {
                        code = "1 + 1", mode = "expression", languageProfileMode = profile, limitsJson = json }));
                Assert.That(error.Code, Is.EqualTo("INVALID_PARAMS"));
                Assert.That(error.Detail["path"], Is.EqualTo(path));
                Assert.That(error.Detail["sideEffectsMayHaveOccurred"], Is.False);
            }
        }

        [Test]
        public void CompiledValidationWarmsExecutionCacheWithoutBusinessInvocation()
        {
            string code = "return " + Guid.NewGuid().ToString("N").Length + "; // " + Guid.NewGuid().ToString("N");
            var result = UPilotExecutionService.ValidateCSharpPayload(new CSharpValidatePayload
            { code = code, mode = "statements", backend = "compiled" });
            string key = CSharpCompiledBackend.CacheKeyForTypes(code, "statements", new[] { "System" },
                new Dictionary<string, Type>());
            Assert.That(result.status, Is.EqualTo("Valid"));
            Assert.That(result.sideEffectsMayHaveOccurred, Is.False);
            Assert.That(CSharpCompiledBackend.IsCached(key), Is.True);
        }








    }
}
