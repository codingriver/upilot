using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Execution;
using NUnit.Framework;
using UnityEngine.TestTools;
using UnityEngine;

namespace CodingRiver.UPilot.Tests
{
    public class UPilotReflectionPreflightTests
    {
        public static int Calls;
        public static int GetterCalls;
        public static UPilotReflectionPreflightTests Target
        {
            get { GetterCalls++; return new UPilotReflectionPreflightTests(); }
        }
        public static int Count() { Calls++; return Calls; }
        public static int Throw() { Calls++; throw new InvalidOperationException("P0_TARGET_FAILURE"); }
        public static void MutateThenThrow() { Calls++; throw new InvalidOperationException("P0_TARGET_THROW"); }
        public static Task<int> Slow() { Calls++; return new TaskCompletionSource<int>().Task; }
        public static object BadSummary() { Calls++; return new ThrowingSummary(); }
        public int InstanceCount() { Calls++; return Calls; }
        private static void AcceptObjects(ThrowingSummary[] values) { Calls++; }
        private sealed class ThrowingSummary
        {
            public override string ToString() => throw new InvalidOperationException("P0_SERIALIZE_FAILURE");
        }

        private static ReflectionCallPayload Payload(string method = "Count") =>
            new ReflectionCallPayload { typeName = typeof(UPilotReflectionPreflightTests).FullName, methodName = method };

        [SetUp] public void Reset() { Calls = GetterCalls = 0; }



        [Test]
        public async Task LegalCallExecutesExactlyOnce()
        {
            var service = new UPilotReflectionService(null, new UPilotExecutionService(null));
            var result = await service.ExecuteCallAsync(Payload(), CancellationToken.None, action => action());
            Assert.That(result.resultValue.valueJson, Is.EqualTo("1"));
            Assert.That(Calls, Is.EqualTo(1));
        }
















    }

    public class UPilotTypedResultTests
    {











    }

    public class UPilotTypedInputTests
    {


















        private static string BuildNestedArray(int depth)
        {
            string value = "{\"kind\":\"literal\",\"typeName\":\"System.Int32\",\"valueJson\":\"1\"}";
            for (int index = 0; index < depth; index++)
                value = "{\"kind\":\"array\",\"typeName\":\"System.Int32[]\",\"items\":[" + value + "]}";
            return "{\"items\":[{\"value\":" + value + "}]}";
        }
    }

    public class UPilotRawExecutionHandlerTests
    {
        private readonly ConcurrentQueue<Action> _queue = new ConcurrentQueue<Action>();
        private ExecutionContractException _error;
        private object _result;
        private int _responses;
        private int _queued;
        private bool _failSend;

        [SetUp]
        public void Reset()
        {
            _error = null;
            _result = null;
            _responses = _queued = 0;
            _failSend = false;
            UPilotReflectionPreflightTests.Calls = UPilotReflectionPreflightTests.GetterCalls = 0;
        }

        private void Enqueue(Action action) { _queued++; _queue.Enqueue(action); }
        private Task Result(object result)
        {
            if (_failSend) throw new InvalidOperationException("P0_SEND_FAILURE");
            _responses++;
            _result = result;
            return Task.CompletedTask;
        }
        private Task Error(ExecutionContractException error)
        {
            _responses++;
            _error = error;
            return Task.CompletedTask;
        }

        private IEnumerator Dispatch(string command, string json, CancellationToken token = default)
        {
            var router = new UPilotCommandRouter();
            var execution = new UPilotExecutionService(null);
            if (command == "reflection.call")
            {
                var reflection = new UPilotReflectionService(null, execution);
                router.Register(command, (id, raw, cancellation) =>
                    reflection.HandleCallAsync(id, raw, cancellation, Enqueue, value => Result(value), Error));
            }
            else
                router.Register(command, (id, raw, cancellation) =>
                    execution.HandleCSharpEvalAsync(id, raw, cancellation, Enqueue, value => Result(value), Error,
                        action => action()));
            var task = router.TryHandleAsync(command, "p0-raw-" + Guid.NewGuid(), json, token);
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!task.IsCompleted && DateTime.UtcNow < deadline)
            {
                while (_queue.TryDequeue(out var action)) action();
                yield return null;
            }
            Assert.That(task.IsCompleted, Is.True, "Raw handler did not complete within the bounded fixture.");
            Assert.That(task.IsFaulted, Is.False, task.Exception?.ToString());
            Assert.That(task.Result, Is.True);
            Assert.That(_responses, Is.EqualTo(1));
        }

        private static ReflectionCallPayload Method(string method = "Count") => new ReflectionCallPayload
        {
            typeName = typeof(UPilotReflectionPreflightTests).FullName,
            methodName = method,
        };
        private static string Wire(ReflectionCallPayload payload) =>
            JsonUtility.ToJson(new ReflectionCallMessage { payload = payload });
        private static string Wire(CSharpEvalPayload payload) =>
            JsonUtility.ToJson(new CSharpEvalMessage { payload = payload });











        [Serializable]
        public sealed class SummaryProbe
        {
            public override string ToString()
            {
                UPilotReflectionPreflightTests.Calls++;
                throw new InvalidOperationException("P0_VARIABLE_SUMMARY_FAILURE");
            }
        }








    }
}
