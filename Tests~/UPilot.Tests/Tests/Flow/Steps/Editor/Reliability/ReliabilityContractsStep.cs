#if UNITY_EDITOR && UPILOT
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Execution;
using CodingRiver.UPilot.Flow;
using UnityEngine;

namespace CodingRiver.UPilot.Acceptance
{
    [FlowStep("acceptance.reliability_contracts", Subtitle = "最小可靠性修复契约")]
    public sealed partial class ReliabilityContractsStep : FlowObjectStepBase
    {
        private const BindingFlags HiddenStatic = BindingFlags.Static | BindingFlags.NonPublic;
        private const BindingFlags HiddenInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        private Task _pending;
        private CancellationTokenSource _ownedCancellation;
        private FlowFixtureScope _fixture;
        protected override bool OwnsTransientResource => true;
        protected override FlowArgumentSchema Arguments => new FlowArgumentSchema().String("scenario", required: true);
        private static void Check(bool value, string message)
        { if (!value) throw new InvalidOperationException("RELIABILITY_CONTRACT: " + message); }
        private static object Invoke(MethodInfo method, object target, params object[] args)
        {
            try { return method.Invoke(target, args); }
            catch (TargetInvocationException error) { throw error.InnerException ?? error; }
        }
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            switch (context.Arguments.String("scenario"))
            {
                case "metadata":
                    foreach (var metadata in new[] { DescribeMetadata(), new BooleanOutputAssertionStep().DescribeMetadata(), new ConsoleQueryFlowStep().DescribeMetadata() })
                        Check(metadata.allowedModes.Contains("pause") && !metadata.allowedModes.Contains("paused"), "authoritative pause metadata");
                    Succeed(); break;
                case "ids": CheckIds(); Succeed(); break;
                case "reflection":
                    _fixture = FlowFixtureScope.ForStep(phase);
                    var scene = FlowPreviewScene.Open(_fixture);
                    Subject = scene.CreateRoot("reliability-reflection");
                    _ownedCancellation = new CancellationTokenSource();
                    _pending = CheckReflectionAsync(_ownedCancellation.Token);
                    break;
                case "workspace": CheckWorkspace(); Succeed(); break;
                case "scenes": CheckScenes(); Succeed(); break;
                default: throw new InvalidOperationException("Unknown reliability scenario");
            }
        }
        protected override void Observe(FlowCommittedPhase phase, FlowStepContext context)
        {
            if (_pending == null || !_pending.IsCompleted) return;
            _pending.GetAwaiter().GetResult(); // Completed task only; never blocks the Editor.
            Succeed();
        }
        public override void Cancel(FlowStepContext context)
        { _ownedCancellation?.Cancel(); Gate?.TrySetCanceled(); base.Cancel(context); }
        protected override void Release(FlowCommittedPhase phase)
        {
            _ownedCancellation?.Cancel(); Gate?.TrySetCanceled();
            Check(_pending == null || _pending.IsCompleted, "test work termination must be observed before fixture release");
            _fixture?.ReleaseAndVerify(phase);
            Subject = null; Gate = null; Started = null;
            _ownedCancellation?.Dispose();
        }

        private static TypedValueSpec ParseId(string raw)
        {
            var envelope = Invoke(typeof(UPilotExecutionService).GetMethod("ParseArguments", HiddenStatic), null,
                "{\"items\":[{\"value\":{\"kind\":\"unityObject\",\"instanceId\":" + raw + "}}]}");
            var items = (Array)envelope.GetType().GetField("items").GetValue(envelope);
            return (TypedValueSpec)items.GetValue(0).GetType().GetField("value").GetValue(items.GetValue(0));
        }
        private static void CheckIds()
        {
            Check(typeof(TypedValueSpec).GetField("instanceId").FieldType == typeof(ulong), "UInt64 DTO");
            foreach (ulong value in new[] { 0UL, 2147483648UL, (ulong)uint.MaxValue })
                foreach (string raw in new[] { value.ToString(CultureInfo.InvariantCulture), "\"" + value + "\"" })
                    Check(ParseId(raw).instanceId == value, "unsigned parse " + raw);
            Check(ParseId("-1").instanceId == uint.MaxValue, "legacy negative Int32");
            Check(ParseId("-2147483648").instanceId == 2147483648UL, "legacy minimum Int32");
            var rejected = new List<string> { "-2147483649", "18446744073709551616", "1.5", "true", "null", "\"-1\"", "\" 1\"", "\"1e3\"" };
#if UNITY_6000_0_OR_NEWER
            foreach (ulong value in new[] { 4294967296UL, 9007199254740993UL, ulong.MaxValue })
                foreach (string raw in new[] { value.ToString(CultureInfo.InvariantCulture), "\"" + value + "\"" })
                    Check(ParseId(raw).instanceId == value, "full UInt64 parse " + raw);
#else
            rejected.AddRange(new[] { "4294967296", "\"18446744073709551615\"" });
            try { Invoke(typeof(UPilotExecutionService).GetMethod("ResolveUnityObject", HiddenStatic), null, new TypedValueSpec { instanceId = 4294967296UL }); throw new Exception("Expected direct DTO rejection"); }
            catch (ExecutionContractException error) { Check(error.Code == "INVALID_PARAMS", "2022 direct DTO bound"); }
#endif
            foreach (string raw in rejected)
            {
                try { ParseId(raw); throw new Exception("Invalid ID accepted: " + raw); }
                catch (ExecutionContractException error) { Check(error.Code == "INVALID_PARAMS", "typed validation error"); }
            }
            FlowFixtureScope.UseLocal(scope => {
                var scene = FlowPreviewScene.Open(scope); var target = scene.CreateRoot("typed-id-target");
                var ids = typeof(UPilotExecutionService).Assembly.GetType("CodingRiver.UPilot.UPilotEntityIds", true);
                ulong wire = (ulong)ids.GetMethod("ToWireId", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, new object[] { target });
                var resolve = typeof(UPilotExecutionService).GetMethod("ResolveUnityObject", HiddenStatic);
                Check(ReferenceEquals(Invoke(resolve, null, ParseId("\"" + wire + "\"")), target), "live object string ID resolves without truncation");
                Check(ReferenceEquals(Invoke(resolve, null, ParseId(wire.ToString(CultureInfo.InvariantCulture))), target), "live numeric ID resolves");
                return 0;
            });
        }

        public sealed class EncodingProbe
        {
            public bool Throw;
            public override string ToString()
            {
                EncodingThreads.Add(Thread.CurrentThread.ManagedThreadId);
                Check(Thread.CurrentThread.ManagedThreadId == MainThread, "encoding must remain on Unity main thread");
                if (Throw) throw new InvalidOperationException("intentional encoding failure");
                return Subject.name;
            }
        }
        private static int MainThread, Calls;
        private static readonly List<int> EncodingThreads = new();
        private static GameObject Subject;
        private static TaskCompletionSource<EncodingProbe> Gate;
        private static TaskCompletionSource<bool> Started;
        private static bool ThrowEncoding;
        public static Task<EncodingProbe> AsyncWithOut(out EncodingProbe auxiliary)
        {
            Check(Thread.CurrentThread.ManagedThreadId == MainThread, "invocation must be on Unity main thread");
            Calls++; auxiliary = new EncodingProbe(); Started.TrySetResult(true); return Gate.Task;
        }
        private static Task<ReflectionCallResultPayload> Call(UPilotReflectionService service, CancellationToken token, Action<Action> enqueue)
        {
            var payload = new ReflectionCallPayload { typeName = typeof(ReliabilityContractsStep).FullName,
                methodName = nameof(AsyncWithOut), argumentsJson = "{\"items\":[{\"name\":\"auxiliary\",\"direction\":\"out\",\"value\":{\"kind\":\"null\"}}]}",
                resultMode = "auto", awaitMode = "auto", awaitTimeoutMs = 5000 };
            return (Task<ReflectionCallResultPayload>)Invoke(typeof(UPilotReflectionService).GetMethod("ExecuteCallAsync", HiddenInstance), service,
                payload, token, enqueue, null);
        }
        private static async Task CheckReflectionAsync(CancellationToken owner)
        {
            MainThread = Thread.CurrentThread.ManagedThreadId;
            var unity = SynchronizationContext.Current;
            Check(unity != null, "Unity synchronization context");
            var service = new UPilotReflectionService(null, new UPilotExecutionService(null));
            Action<Action> enqueue = action => unity.Post(_ => action(), null);
            foreach (string scenario in new[] { "success", "encoding-error", "cancel-after-invoke", "cancel-before-invoke" })
            {
                using var cancel = CancellationTokenSource.CreateLinkedTokenSource(owner);
                Gate = new TaskCompletionSource<EncodingProbe>(TaskCreationOptions.RunContinuationsAsynchronously);
                Started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Calls = 0; EncodingThreads.Clear(); ThrowEncoding = scenario == "encoding-error";
                var deadline = Task.Delay(6000, owner);
                Task<ReflectionCallResultPayload> task;
                if (scenario == "cancel-before-invoke")
                {
                    Action queued = null;
                    task = Call(service, cancel.Token, action => queued = action);
                    cancel.Cancel(); queued();
                }
                else
                {
                    task = Task.Run(() => Call(service, cancel.Token, enqueue), owner);
                    await Task.WhenAny(Started.Task, deadline);
                    Check(Started.Task.IsCompleted && !task.IsCompleted && !Gate.Task.IsCompleted, "real incomplete invocation");
                    if (scenario == "cancel-after-invoke") cancel.Cancel();
                    Gate.TrySetResult(new EncodingProbe { Throw = ThrowEncoding });
                }
                await Task.WhenAny(task, deadline);
                Check(task.IsCompleted, "original reflection deadline");
                if (scenario == "success")
                {
                    var result = await task;
                    Check(result.wasAwaitable && result.refOutArguments.Count == 1, "async and out result retained");
                    Check(result.resultValue.summary == Subject.name && result.refOutArguments[0].value.summary == Subject.name, "both results encoded");
                    Check(EncodingThreads.Count == 2 && Calls == 1, "one invocation; two main-thread encodings");
                }
                else
                {
                    try { await task; throw new Exception("Expected reflection failure: " + scenario); }
                    catch (ExecutionContractException error)
                    {
                        bool invoked = scenario != "cancel-before-invoke";
                        Check(Calls == (invoked ? 1 : 0), "no duplicate or canceled invocation");
                        Check(error.Detail.TryGetValue("sideEffectsMayHaveOccurred", out var effects) && Equals(effects, invoked), "side-effect evidence");
                        Check(error.Code == (scenario == "encoding-error" ? "REFLECTION_CALL_FAILED" : "EXECUTION_CANCELLED"), "retained failure code");
                    }
                    Check(EncodingThreads.Count == (scenario == "encoding-error" ? 1 : 0), "cancel does not encode a late value");
                }
            }
        }
    }
}
#endif
