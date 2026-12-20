using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    // Offline-authored integration tests. They deliberately suspend the private production worker;
    // the injected gate is never treated as its completion/termination authority. No Unity APIs.
    public sealed partial class FlowV2OwnerBoundaryTests
    {
        private const string Revision = "11111111-2222-3333-4444-555555555555";
        private const string Request = "{\"format\":\"upilot.flow\",\"schemaVersion\":2,\"name\":\"owner boundary\","
            + "\"budget\":{\"totalMs\":1000000},\"caseDefinitions\":[{\"caseId\":\"case\","
            + "\"normal\":{\"kind\":\"Action\",\"nodeId\":\"action\",\"stepId\":\"fixture.phased\",\"arguments\":{}},"
            + "\"finally\":{\"kind\":\"Sequence\",\"nodeId\":\"finally\",\"children\":[]}}],"
            + "\"selection\":[{\"selectionId\":\"row\",\"caseId\":\"case\",\"inputs\":{}}]}";

        private sealed class Gate
        {
            private readonly FlowStorageStage _stage;
            private int _armed, _entered;
            internal readonly TaskCompletionSource<bool> Reached = NewSignal();
            internal readonly TaskCompletionSource<bool> Released = NewSignal();
            internal Gate(FlowStorageStage stage, bool armed = true) { _stage = stage; _armed = armed ? 1 : 0; }
            internal void Arm() => Volatile.Write(ref _armed, 1);
            internal Task Observe(FlowStorageStage stage)
            {
                if (stage != _stage || Volatile.Read(ref _armed) == 0
                    || Interlocked.CompareExchange(ref _entered, 1, 0) != 0) return Task.CompletedTask;
                Reached.TrySetResult(true);
                return Released.Task;
            }
            internal void Release() => Released.TrySetResult(true);
        }

        private sealed class LegacyStep : IFlowStep
        {
            private readonly Fixture _fixture;
            internal LegacyStep(Fixture fixture) { _fixture = fixture; }
            public string Validate(string run, string instance, string context, string arguments) => "{\"ok\":true}";
            public void Execute(string run, string instance, string context, string arguments) { _fixture.LegacyExecuteCalls++; }
            public string Poll(string run, string instance, string context, string arguments) => "{\"status\":\"Succeeded\"}";
            public string GetError(string run, string instance, string context, string error, string arguments) => "{}";
            public void Cancel(string run, string instance, string context, string arguments) { }
            public string Cleanup(string run, string instance, string context, string arguments) => "{\"status\":\"Succeeded\"}";
            public string Restore(string run, string instance, string context, string arguments) => "{\"status\":\"Unsupported\"}";
        }

        private sealed class Invocation
        {
            internal string Run, Instance, Tag, InputsJson;
            internal int EffectCount;
        }

        private static string Tag(string arguments) => FlowJsonSchema.Property(FlowJsonCodec.ParseObject(arguments), "tag")?.Value ?? "action";
        private static string Inputs(string context) => FlowCanonicalJson.Canonicalize(
            FlowStepContextJson.ValueJson(FlowJsonSchema.Property(FlowJsonCodec.ParseObject(context), "inputs")));

        private sealed class PhasedStep : IFlowPhasedStep, IFlowStepFailureDetails
        {
            private readonly Fixture _fixture;
            private readonly bool _observationOnly;
            internal PhasedStep(Fixture fixture, bool observationOnly = false) { _fixture = fixture; _observationOnly = observationOnly; }
            public string Validate(string run, string instance, string context, string arguments) => "{\"ok\":true}";
            public void Execute(string run, string instance, string context, string arguments)
            {
                _fixture.Host.RequireMainThread();
                _fixture.ExecuteCalls++;
                var invocation = new Invocation { Run = run, Instance = instance, Tag = Tag(arguments), InputsJson = Inputs(context) };
                Assert.That(_fixture.Invocations.Any(item => item.Instance == instance), Is.False, "Execute cannot replay an occurrence.");
                _fixture.Invocations.Add(invocation);
                if (_fixture.RequestedNativeKind.HasValue)
                {
                    Assert.That(_observationOnly, Is.False, "The read-only probe cannot propose native effects.");
                    var resource = _fixture.V2.RequestResource(run, instance, _fixture.RequestedNativeKind.Value, "fixture-native", "{}");
                    _fixture.LastResourceId = resource.ResourceId;
                    Assert.That(resource.PendingCommit, Is.True);
                }
                var receipt = _fixture.V2.RequestPhase(run, instance, new FlowPhaseRequest("observe-or-mutate-once", _observationOnly ? "fixture.observe" : "fixture.mutate"));
                Assert.That(receipt, Is.Not.Null);
                Assert.That(receipt.PendingCommit, Is.True);
                Assert.That(invocation.EffectCount, Is.Zero, "A proposal receipt cannot dispatch this occurrence's effect.");
                _fixture.AfterExecuteProposal?.Invoke();
            }
            public void ExecuteCommittedPhase(FlowCommittedPhase phase)
            {
                _fixture.Host.RequireMainThread();
                Assert.That(phase.Operation, Is.EqualTo(_observationOnly ? "fixture.observe" : "fixture.mutate"));
                Assert.That(phase.Purpose, Is.EqualTo(FlowPhasePurpose.Business));
                Assert.That(phase.TicketId, Is.Not.Null.And.Not.Empty);
                var invocation = _fixture.Invocations.Single(item => item.Instance == phase.InstanceId);
                Assert.That(invocation.EffectCount, Is.Zero, "The original committed effect cannot replay.");
                // For the read-only probe these counters instrument the committed observation
                // callback only; it performs no external native/resource/Unity mutation.
                invocation.EffectCount++;
                _fixture.Effects++;
                _fixture.LastTicket = phase.TicketId;
                _fixture.AfterEffect?.Invoke();
                _fixture.Executor.SaveCheckpoint(phase.RunId, phase.InstanceId, "{\"done\":true}");
                _fixture.Executor.SaveSharedValue(phase.RunId, phase.InstanceId, "accepted", "true");
                int value = _fixture.OutputValue?.Invoke(invocation) ?? 7;
                _fixture.Executor.PublishOutput(phase.RunId, phase.InstanceId, "value", value.ToString(System.Globalization.CultureInfo.InvariantCulture));
                _fixture.AfterCommittedPhase?.Invoke(phase);
            }
            public string Poll(string run, string instance, string context, string arguments)
            {
                _fixture.PollCalls++;
                bool done = FlowCanonicalJson.Canonicalize(FlowStepContextJson.Checkpoint(context)) == "{\"done\":true}";
                if (done && _fixture.FailureTags.Contains(Tag(arguments))) return "{\"status\":\"Failed\",\"errorCode\":\"FIXTURE_BUSINESS_FAILURE\"}";
                return done && _fixture.AllowSuccess ? "{\"status\":\"Succeeded\"}" : "{\"status\":\"Running\"}";
            }
            public string GetError(string run, string instance, string context, string error, string arguments) =>
                _fixture.UseDefaultErrorDetails
                    ? Json<FlowStepError>.Write(new FlowStepError { code = error, message = error, diagnostic = "" })
                    : "{\"code\":\"FIXTURE_FAILURE\",\"message\":\"fixture\",\"diagnostic\":\"\"}";
            FlowStepError IFlowStepFailureDetails.ReadFailure(string code) => _fixture.ReturnedFailure?.code == code ? _fixture.ReturnedFailure : null;
            Exception IFlowStepFailureDetails.OriginalException(string code) => null;
            bool IFlowStepFailureDetails.WasFailureReported(string code) => false;
            public void Cancel(string run, string instance, string context, string arguments) { _fixture.CancelCalls++; }
            public string Cleanup(string run, string instance, string context, string arguments)
            {
                _fixture.CleanupCalls++;
                return _fixture.CleanupRunningTags.Contains(Tag(arguments)) ? "{\"status\":\"Running\"}" : "{\"status\":\"Succeeded\"}";
            }
            public string Restore(string run, string instance, string context, string arguments)
            { _fixture.RestoreCalls++; return "{\"status\":\"Restored\"}"; }
        }

        private sealed class DeadlineContinuationStep : IFlowPhasedStep, IFlowPhaseContinuationStep
        {
            private readonly PhasedStep _inner;
            internal int Continuations;
            internal DeadlineContinuationStep(Fixture fixture, bool readOnly) { _inner = new PhasedStep(fixture, readOnly); }
            public void PlanNextPhase(FlowPhaseContinuation phase) { Continuations++; }
            public string Validate(string r, string i, string c, string a) => _inner.Validate(r, i, c, a);
            public void Execute(string r, string i, string c, string a) => _inner.Execute(r, i, c, a);
            public void ExecuteCommittedPhase(FlowCommittedPhase p) => _inner.ExecuteCommittedPhase(p);
            // Keep the original action running until the owner reaches its continuation
            // boundary; an immediately successful Poll would enter Cleanup instead.
            public string Poll(string r, string i, string c, string a) => Continuations == 0
                ? "{\"status\":\"Running\"}" : _inner.Poll(r, i, c, a);
            public string GetError(string r, string i, string c, string e, string a) => _inner.GetError(r, i, c, e, a);
            public void Cancel(string r, string i, string c, string a) => _inner.Cancel(r, i, c, a);
            public string Cleanup(string r, string i, string c, string a) => _inner.Cleanup(r, i, c, a);
            public string Restore(string r, string i, string c, string a) => _inner.Restore(r, i, c, a);
        }

        private sealed class Fixture
        {
            internal readonly string DirectoryPath = Path.Combine(Path.GetTempPath(), "upilot-flow-owner-boundary-" + Guid.NewGuid().ToString("N"));
            internal string StorePath => Path.Combine(DirectoryPath, "active.json");
            internal readonly Stopwatch ObservationBudget = Stopwatch.StartNew();
            // Unity's background synchronization context resumes roughly once per Editor
            // update. Six durable actions need more than the old 15s wall-clock harness
            // cap: measured 145 ticks included ~13s of delay/resume and ~2s of Tick work.
            // One fixed total includes cleanup; every production/fake-clock deadline stays
            // unchanged, and the last five seconds are reserved for original-worker cleanup.
            private bool _closing;
            private TimeSpan ObservationLimit => TimeSpan.FromSeconds(_closing ? 60 : 55);
            private readonly object _traceLock = new();
            private readonly List<string> _trace = new();
            private int _tickCount;
            private long _ownerTickTime, _awaitDelayTime;
            private string _lastOwnerStage;
            internal static readonly System.Reflection.FieldInfo AcceptedField = typeof(FlowStepExecutor).GetField("_acceptedV2",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            private static readonly System.Reflection.FieldInfo StorageField = typeof(FlowStepExecutor).GetField("_suiteStorageWork",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

            private void Trace(string detail)
            {
                string line = ObservationBudget.ElapsedMilliseconds + "ms tick=" + Volatile.Read(ref _tickCount) + " " + detail;
                lock (_traceLock) { if (_trace.Count < 512) _trace.Add(line); }
            }
            private void TickOwner()
            {
                Interlocked.Increment(ref _now);
                Interlocked.Increment(ref _tickCount);
                long before = Stopwatch.GetTimestamp();
                try { Owner.Tick(); }
                finally
                {
                    _ownerTickTime += Stopwatch.GetTimestamp() - before;
                    // Read the owner's immutable accepted reference only for diagnostics. Do not
                    // use State/SuiteState here: cloning the whole DTO each tick would perturb timing.
                    var parent = (FlowSuiteCheckpointV2)AcceptedField.GetValue(Executor);
                    var header = parent?.activeChild?.header;
                    var record = header != null && header.cursor < header.steps.Count ? header.steps[header.cursor] : null;
                    var work = StorageField.GetValue(Executor);
                    string phase = work == null ? "idle" : (string)work.GetType().GetField("phase").GetValue(work);
                    string key = "revision=" + parent?.revision + " suite=" + parent?.suite.stage
                        + "/" + parent?.suite.cursor + " child=" + header?.stage + "/" + header?.cursor
                        + " action=" + record?.stage + " storage=" + phase;
                    if (key != _lastOwnerStage) { _lastOwnerStage = key; Trace(key); }
                }
            }
            internal string Diagnostics()
            {
                double scale = 1000.0 / Stopwatch.Frequency;
                lock (_traceLock) return "Owner harness elapsedMs=" + ObservationBudget.ElapsedMilliseconds
                    + " ticks=" + _tickCount + " tickWorkMs=" + (_ownerTickTime * scale).ToString("F1", System.Globalization.CultureInfo.InvariantCulture)
                    + " delayAndResumeMs=" + (_awaitDelayTime * scale).ToString("F1", System.Globalization.CultureInfo.InvariantCulture)
                    + " context=" + SynchronizationContext.Current?.GetType().FullName + "\n" + string.Join("\n", _trace);
            }

            internal readonly Host Host;
            internal readonly IFlowStepRegistry Registry;
            internal readonly IFlowExecutor Executor;
            internal readonly IFlowExecutorOwner Owner;
            internal readonly IFlowV2ExecutorOwner StorageOwner;
            internal readonly List<Task> IsolatedTestTasks = new();
            internal readonly List<IFlowExecutorOwner> AdditionalOwners = new();
            internal readonly IFlowV2Executor V2;
            internal readonly FlowAcceptedPlanCheckpoint Artifact;
            internal readonly string PlanHash;
            internal int FactoryCalls, ExecuteCalls, Effects, PollCalls, CancelCalls, CleanupCalls, RestoreCalls, LegacyExecuteCalls;
            internal bool AllowSuccess;
            internal string LastTicket, LastResourceId;
            internal FlowNativeResourceKind? RequestedNativeKind;
            internal Action AfterEffect, AfterExecuteProposal;
            internal bool UseDefaultErrorDetails;
            internal Action<FlowCommittedPhase> AfterCommittedPhase;
            internal Func<Invocation, int> OutputValue;
            internal Func<bool, IFlowPhasedStep> PhasedStepFactoryOverride;
            internal readonly List<Invocation> Invocations = new();
            internal readonly HashSet<string> FailureTags = new(StringComparer.Ordinal);
            internal FlowStepError ReturnedFailure;
            internal readonly HashSet<string> CleanupRunningTags = new(StringComparer.Ordinal);
            internal Gate Gate;
            private long _now = 10000000;
            internal long Now => Interlocked.Read(ref _now);
            internal void AdvanceClock(long milliseconds) => Interlocked.Add(ref _now, milliseconds);

            internal Fixture(string request = Request,
                Func<Fixture, IEnumerable<FlowStepRegistrationCandidate>> extraRegistrations = null,
                Func<IFlowStepRegistry, IFlowPlanValidationHost, FlowCompileResult> compile = null)
            {
                Host = new Host(DirectoryPath);
                FlowStepRegistrationCandidate Registration(string id, bool observationOnly) =>
                    new(id, new FlowStepDescriptor {
                        stepId = id, typeIdentity = "Fixture.PhasedStep, Fixture.Assembly",
                        implementationRevision = Revision, timeoutSeconds = 120, pollIntervalSeconds = 0.001,
                    }, true, () => { FactoryCalls++; return PhasedStepFactoryOverride?.Invoke(observationOnly) ?? new PhasedStep(this, observationOnly); }, () => new FlowStepMetadata {
                        argumentEncoding = "json", argumentSchema = "{}", recoverySupport = "checkpoint",
                        supportsBoundInputs = true, readOnly = observationOnly,
                        inputSchema = "{\"type\":\"object\",\"properties\":{\"seed\":{\"type\":\"integer\"},\"value\":{\"type\":\"number\"}},\"additionalProperties\":false}",
                        outputSchema = "{\"type\":\"object\",\"properties\":{\"value\":{\"type\":\"number\"}},\"required\":[\"value\"],\"additionalProperties\":false}",
                    }, 1);
                var registry = new FlowStepRegistry(new[] {
                    Registration("fixture.phased", false), Registration("fixture.readonly-probe", true),
                    new FlowStepRegistrationCandidate("fixture.utf", new FlowStepDescriptor {
                        stepId = "fixture.utf", typeIdentity = "Fixture.UnityTestFlowStep, Fixture.Assembly",
                        implementationRevision = Revision, timeoutSeconds = 120, pollIntervalSeconds = 0.001,
                    }, true, () => new UnityTestStep(this), () => new FlowStepMetadata {
                        argumentEncoding = "json", argumentSchema = "{}", recoverySupport = "unsupported",
                    }, 1),
                    new FlowStepRegistrationCandidate("fixture.v1", new FlowStepDescriptor {
                        stepId = "fixture.v1", typeIdentity = "Fixture.LegacyStep, Fixture.Assembly",
                        implementationRevision = Revision, timeoutSeconds = 120, pollIntervalSeconds = 0.001,
                    }, true, () => new LegacyStep(this), () => new FlowStepMetadata()),
                }.Concat(extraRegistrations?.Invoke(this) ?? Array.Empty<FlowStepRegistrationCandidate>()), error => Assert.Fail(error.ToString()));
                Registry = registry; Host.LegacyRegistry = registry;
                var compiled = compile == null ? new FlowPlanCompiler(registry, Host).Compile(new FlowPlanRequest(request)) : compile(registry, Host);
                Assert.That(compiled.Ok, Is.True, string.Join(";", compiled.Diagnostics.Select(d => d.Code + ":" + d.Message)));
                PlanHash = compiled.Plan.PlanHash;
                Artifact = new FlowAcceptedPlanCheckpoint {
                    canonicalJson = compiled.Plan.CanonicalJson, hashFormat = compiled.Plan.HashFormat, sha256 = PlanHash,
                    sourceJson = compiled.Plan.SourceJson, sourceMapJson = compiled.Plan.SourceMapJson,
                };
                Assert.That(FactoryCalls, Is.Zero, "This structural compile fixture must not construct a business Step.");
                Executor = FlowStepExecutor.Create(registry, StorePath, Host, out var owner, () => Now);
                Owner = owner;
                StorageOwner = (IFlowV2ExecutorOwner)owner;
                V2 = (IFlowV2Executor)Executor;
                StorageOwner.StorageStageGate = stage => { Trace("storage-stage=" + stage); return Gate?.Observe(stage) ?? Task.CompletedTask; };
                Trace("fixture-ready");
            }

            internal async Task Until(Func<bool> complete, string label)
            {
                while (!complete())
                {
                    if (ObservationBudget.Elapsed >= ObservationLimit)
                    {
                        var state = Executor.State;
                        var suite = Executor.SuiteState;
                        Assert.Fail(label + "; original worker/resource termination remains unverified."
                            + " Child=" + state?.stage + "/" + state?.status + "/" + state?.cursor
                            + "; Suite=" + suite?.stage + "/" + suite?.status + "/" + suite?.cursor
                            + "; StoragePending=" + StorageOwner.StorageWorkPending
                            + "; Errors=" + string.Join("\n", Host.Failures.Take(4).Select(error => error.ToString()))
                            + "\n" + Diagnostics());
                    }
                    TickOwner();
                    long delayStarted = Stopwatch.GetTimestamp();
                    await Task.Delay(1);
                    _awaitDelayTime += Stopwatch.GetTimestamp() - delayStarted;
                }
            }
            internal FlowStepSuitePlan LegacySuitePlan()
            {
                Host.LegacyEnabled = true;
                var plan = new FlowStepPlan { steps = new[] { new FlowStepItem {
                    instanceId = "legacy-action", stepId = "fixture.v1", arguments = "", timeoutSeconds = 1,
                    cleanupTimeoutSeconds = 1, pollIntervalSeconds = 0,
                } } };
                var validation = Executor.Validate(plan);
                Assert.That(validation.ok, Is.True);
                var item = new FlowStepSuiteCasePlan { caseId = "legacy-case", rowId = "legacy-row",
                    caseInstanceId = Guid.NewGuid().ToString("N"), plan = plan,
                    planHash = FlowStepRunStore.Hash(plan, 1, Host),
                    budgetSeconds = validation.budgetSeconds + FlowStepSuiteLimits.CaseDispatchAllowanceSeconds,
                    stepTypeIdentities = new[] { "Fixture.LegacyStep, Fixture.Assembly" } };
                return new FlowStepSuitePlan { suiteId = "legacy-suite", cases = new[] { item },
                    timeoutSeconds = item.budgetSeconds + FlowStepSuiteLimits.SuiteReportBudgetSeconds + 10 };
            }
            internal void AssertLegacyCompletedSuccessfully()
            {
                var suite = Executor.SuiteState;
                var child = Executor.State;
                string evidence = "Legacy Suite: " + Host.SerializeSuiteRun(suite, false)
                    + "\nChild: " + Host.SerializeStepRun(child, false) + "\nErrors: "
                    + string.Join("\n", Host.Failures.Select(error => error.ToString()));
                Assert.That(suite, Is.Not.Null, evidence);
                Assert.That(suite.terminal, Is.True, evidence);
                Assert.That(suite.status, Is.EqualTo("Succeeded"), evidence);
                Assert.That(suite.errorCode, Is.Null.Or.Empty, evidence);
                Assert.That(child, Is.Not.Null, evidence);
                Assert.That(child.terminal, Is.True, evidence);
                Assert.That(child.status, Is.EqualTo("Succeeded"), evidence);
                Assert.That(child.error, Is.Null, evidence);
                Assert.That(child.secondaryErrors, Is.Empty, evidence);
                Assert.That(child.steps.Single().outcome, Is.EqualTo(FlowStepStatus.Succeeded), evidence);
                Assert.That(child.steps.Single().error, Is.Null, evidence);
                Assert.That(child.steps.Single().cleanupState, Is.EqualTo("Verified"), evidence);
                Assert.That(LegacyExecuteCalls, Is.EqualTo(1), evidence);
                Assert.That(Host.Failures, Is.Empty, evidence);
            }
            internal void Start()
            {
                var receipt = V2.StartAccepted(Artifact, "operation-owner-boundary");
                Assert.That(receipt.Status, Is.EqualTo(FlowStartStatus.PendingAcceptance));
            }
            internal Task OriginalNativeTask()
            {
                // Observe the actual private production Task, never an injected gate or wrapper.
                // Reflection keeps this test-only inspection out of the public owner API.
                const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance
                    | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
                object work = Executor.GetType().GetField("_suiteStorageWork", flags)?.GetValue(Executor);
                Assert.That(work, Is.Not.Null);
                object transaction = work.GetType().GetField("v2", flags)?.GetValue(work);
                Assert.That(transaction, Is.Not.Null);
                var task = transaction.GetType().GetField("NativeTask", flags)?.GetValue(transaction) as Task;
                Assert.That(task, Is.Not.Null);
                return task;
            }
            internal async Task ObserveWithoutOwnerTick(Task original)
            {
                while (!original.IsCompleted)
                {
                    Assert.That(ObservationBudget.Elapsed, Is.LessThan(ObservationLimit),
                        "The private native Task did not terminate; no replacement writer is permitted.");
                    long delayStarted = Stopwatch.GetTimestamp();
                    await Task.Delay(1);
                    _awaitDelayTime += Stopwatch.GetTimestamp() - delayStarted;
                }
            }
            internal async Task Pump(int ticks)
            {
                for (int index = 0; index < ticks; index++)
                {
                    Assert.That(ObservationBudget.Elapsed, Is.LessThan(ObservationLimit));
                    TickOwner();
                    long delayStarted = Stopwatch.GetTimestamp();
                    await Task.Delay(1);
                    _awaitDelayTime += Stopwatch.GetTimestamp() - delayStarted;
                }
            }
            internal async Task UntilOwner(IFlowExecutorOwner owner, Func<bool> complete, string label)
            {
                while (!complete())
                {
                    Assert.That(ObservationBudget.Elapsed, Is.LessThan(ObservationLimit), label + "\n" + Diagnostics());
                    Interlocked.Increment(ref _now);
                    owner.Tick();
                    await Task.Delay(1);
                }
            }
            internal Task<FlowSuiteRunEnvelope> ReadLegacyParent() => Task.Run(() => {
                var bytes = new FlowCheckpointFileStore(StorePath + ".suite").Read(() => { });
                return Host.DeserializeSuiteEnvelope(new UTF8Encoding(false, true).GetString(bytes.GetBytes()));
            });
            internal Task<FlowSuiteCheckpointV2> ReadParent() => Task.Run(() =>
                new FlowCheckpointFileStore(StorePath + ".suite").Read(CheckReadBudget).Decode(DirectoryPath, CheckReadBudget));
            internal void CheckReadBudget()
            {
                if (ObservationBudget.Elapsed >= ObservationLimit)
                    throw new TimeoutException("Original fixture observation budget expired while reading evidence.");
            }
            internal async Task Close()
            {
                _closing = true;
                Gate?.Release();
                Host.Resources.ReleaseNative();
                Owner.Dispose();
                foreach (var owner in AdditionalOwners)
                {
                    owner.Dispose();
                    await UntilOwner(owner, () => !((IFlowV2ExecutorOwner)owner).StorageWorkPending, "Cleanup of restored test owner");
                }
                await Until(() => !StorageOwner.StorageWorkPending, "Cleanup of the original storage slot");
                foreach (var task in IsolatedTestTasks) await ObserveWithoutOwnerTick(task);
                await Task.Run(() => { if (Directory.Exists(DirectoryPath)) Directory.Delete(DirectoryPath, true); });
            }
        }













        [Test]
        public async Task CallbackDeadlineCrossingUsesOriginalTimeoutCleanupAndFinallyRules()
        {
            foreach (string boundary in new[] { "claim", "continuation", "cleanup", "finally", "business-exception" })
            {
                bool hardFinally = boundary == "finally";
                string normal = hardFinally ? Sequence("normal") : Sequence("normal", ActionNode("first"), ActionNode("must-skip"));
                string restore = ActionNode("restore");
                // Keep the Step deadline strictly before the total Finally deadline.
                if (hardFinally) restore = restore.Insert(restore.Length - 1, ",\"timeoutMs\":1000");
                string final = Sequence("finally", restore, ActionNode("after-restore"));
                await WithFixture(async fixture => {
                    fixture.AllowSuccess = true;
                    int crossed = 0;
                    long originalDeadline = 0;
                    DeadlineContinuationStep continuation = null;
                    if (boundary == "continuation") fixture.PhasedStepFactoryOverride = readOnly => {
                        var probe = new DeadlineContinuationStep(fixture, readOnly);
                        continuation ??= probe;
                        return probe;
                    };
                    void Expire()
                    {
                        Assert.That(crossed++, Is.Zero, boundary);
                        originalDeadline = (long)typeof(FlowStepExecutor).GetProperty("V2CurrentDeadline",
                            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).GetValue(fixture.Executor);
                        Assert.That(originalDeadline, Is.GreaterThan(fixture.Now), boundary);
                        fixture.AdvanceClock(originalDeadline - fixture.Now);
                    }
                    if (boundary == "claim" || hardFinally)
                    {
                        fixture.Host.SessionWriteObserver = () => {
                            var fence = fixture.Host.DecodeV2SessionFence(fixture.Host.OnlySessionValue);
                            if (!fence.callbackDispatched || fence.callbackPurpose != "CommittedPhase") return;
                            fixture.Host.SessionWriteObserver = null;
                            Expire();
                        };
                    }
                    else if (boundary == "business-exception")
                        fixture.AfterEffect = () => {
                            fixture.AfterEffect = null;
                            crossed++;
                            throw new TimeoutException("FLOW_V2_CALLBACK_DEADLINE_EXPIRED");
                        };
                    else fixture.Host.CallbackEntering = executor => {
                        object draft = typeof(FlowStepExecutor).GetField("_v2Callback",
                            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).GetValue(executor);
                        string purpose = (string)draft.GetType().GetField("Purpose",
                            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).GetValue(draft);
                        if (purpose != (boundary == "cleanup" ? "Cleanup" : "PlanNextPhase")) return;
                        fixture.Host.CallbackEntering = null;
                        Expire();
                    };
                    fixture.Start();
                    await fixture.Until(() => fixture.Executor.SuiteState?.terminal == true && !fixture.Executor.Busy,
                        "Complete original timeout path at " + boundary);
                    var suite = fixture.Executor.SuiteState;
                    string archivePath = Path.Combine(fixture.StorePath + ".suite.history", suite.suiteRunId,
                        suite.caseRuns.Single().runId + ".json");
                    var archived = await Task.Run(() => new FlowCheckpointFileStore(archivePath)
                        .Read(fixture.CheckReadBudget).Decode(fixture.DirectoryPath, fixture.CheckReadBudget));
                    var child = archived.activeChild.header;
                    Assert.That(crossed, Is.EqualTo(1), boundary);
                    Assert.That(child.error.code, Is.EqualTo(boundary == "business-exception" ? "STEP_COMMITTED_PHASE_EXCEPTION"
                        : boundary == "cleanup" ? "STEP_CLEANUP_TIMEOUT" : "STEP_TIMEOUT"), boundary);
                    Assert.That(child.steps[0].outcome, Is.EqualTo(boundary == "business-exception" ? FlowStepStatus.Failed : FlowStepStatus.TimedOut), boundary);
                    Assert.That(child.error.code, Is.Not.EqualTo("FLOW_V2_EXECUTOR_EXCEPTION"), boundary);
                    Assert.That(suite.status, Is.Not.EqualTo("Aborted"), boundary);
                    Assert.That(child.cleanupPending, Is.False, boundary);
                    Assert.That(suite.storageWorkPending || suite.reportWorkPending || suite.caseVerificationWorkPending,
                        Is.False, boundary);
                    Assert.That(fixture.Host.Failures.Any(e => e.Message.Contains("could not advance")), Is.False, boundary);
                    if (hardFinally)
                    {
                        Assert.That(child.finallyFailureAtUtcMs, Is.GreaterThanOrEqualTo(originalDeadline));
                        Assert.That(fixture.ExecuteCalls, Is.EqualTo(1));
                        Assert.That(fixture.Effects, Is.Zero);
                        Assert.That(fixture.CancelCalls + fixture.CleanupCalls, Is.Zero, "Hard Finally timeout cannot run more business callbacks.");
                    }
                    else
                    {
                        Assert.That(fixture.Invocations.Select(item => item.Tag), Is.EqualTo(new[] { "first", "restore", "after-restore" }), boundary);
                        Assert.That(fixture.Invocations[0].EffectCount, Is.EqualTo(boundary == "claim" ? 0 : 1), boundary);
                        Assert.That(fixture.Invocations.Skip(1).All(item => item.EffectCount == 1), Is.True, boundary);
                        if (boundary != "cleanup") Assert.That(child.steps[0].cleanupState, Is.EqualTo("Verified"), boundary);
                        else Assert.That(child.steps[0].cleanupState, Is.EqualTo("Unresolved"));
                        if (boundary == "continuation") Assert.That(continuation.Continuations, Is.Zero, "Expired continuation cannot execute.");
                    }
                }, PlanRequest(Case("case", normal, final)));
            }
        }

        [Test]
        public async Task SameHandleV2SuccessorKeepsOldAcceptedStateUntilExactWriteTerminates()
        {
            await WithFixture(async fixture => {
                fixture.AllowSuccess = true; fixture.Start();
                await fixture.Until(() => fixture.Executor.SuiteState?.terminal == true && !fixture.Executor.Busy, "Complete original v2 predecessor");
                var original = fixture.Executor.SuiteState;
                string raw = fixture.Host.OnlySessionValue;
                fixture.Gate = new Gate(FlowStorageStage.AfterWriteBeforeComplete);
                var pending = fixture.V2.StartAccepted(fixture.Artifact, "v2-successor");
                await fixture.Until(() => fixture.Gate.Reached.Task.IsCompleted, "Suspend real successor writer after physical replacement");
                Task worker = fixture.OriginalNativeTask();
                Assert.That(worker.IsCompleted, Is.False);
                Assert.That(fixture.Gate.Released.Task.IsCompleted, Is.False);
                Assert.That(pending.Status, Is.EqualTo(FlowStartStatus.PendingAcceptance));
                Assert.That(fixture.V2.StartReceipt.SuiteRunId, Is.EqualTo(pending.SuiteRunId));
                Assert.That(fixture.Executor.SuiteState.suiteRunId, Is.EqualTo(original.suiteRunId));
                Assert.That(fixture.Executor.Busy, Is.True);
                Assert.Throws<InvalidOperationException>(() => fixture.V2.StartAccepted(fixture.Artifact, "third-start"));
                Assert.That(fixture.Effects, Is.EqualTo(1));
                fixture.Gate.Release();
                await fixture.Until(() => fixture.V2.StartReceipt.Status == FlowStartStatus.Accepted, "Adopt only after original worker termination");
                Assert.That(worker.IsCompleted, Is.True);
                Assert.That(fixture.Executor.SuiteState.suiteRunId, Is.EqualTo(pending.SuiteRunId));
                Assert.That(fixture.Executor.SuiteState.operationId, Is.EqualTo("v2-successor"));
                string evidenceDirectory = Path.Combine(fixture.StorePath + ".suite.handoffs", original.suiteRunId);
                string[] evidence = await Task.Run(() => Directory.GetFiles(evidenceDirectory, "*.session.json"));
                Assert.That(evidence.Length, Is.EqualTo(1));
                Assert.That(await Task.Run(() => File.ReadAllText(evidence[0])), Is.EqualTo(raw));
            });
        }





        private sealed class FinalizationEvidenceBoundary : IFlowEvidenceSession
        {
            internal bool Stopped;
            internal int Calls;
            public long Boundary()
            {
                Calls++;
                if (Stopped) throw new InvalidOperationException("CONSOLE_CAPTURE_NOT_ACTIVE");
                return 9;
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task ClosingLogIntervalAfterCaptureStopUsesItsAcceptedEndWithoutQueryingStoppedCapture(bool stopped)
        {
            await WithFixture(fixture => {
                var evidence = new FinalizationEvidenceBoundary { Stopped = stopped };
                const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                typeof(FlowStepExecutor).GetField("_evidence", flags).SetValue(fixture.Executor, evidence);
                var parent = new FlowSuiteCheckpointV2 { activeChild = new FlowRunCheckpointV2 {
                    header = new FlowStepRun { captureSessionId = "original-capture", captureStopVerified = stopped,
                        captureEndSequence = 9, intervalStartSequence = 3,
                        steps = new List<FlowStepRecord> { new FlowStepRecord { instanceId = "original-occurrence" } } },
                    occurrences = new[] { new FlowOccurrenceCheckpoint { recordIndex = 0, phase = "Normal" } }
                } };
                var close = typeof(FlowStepExecutor).GetMethod("V2CloseLogInterval", flags);
                close.Invoke(fixture.Executor, new object[] { parent, 0 });
                close.Invoke(fixture.Executor, new object[] { parent, 0 });
                Assert.That(evidence.Calls, Is.EqualTo(stopped ? 0 : 2));
                Assert.That(parent.activeChild.header.intervalStartSequence, Is.EqualTo(9));
                var interval = parent.activeChild.header.intervals.Single();
                Assert.That(interval.fromSequenceInclusive, Is.EqualTo(3));
                Assert.That(interval.toSequenceExclusive, Is.EqualTo(9));
                Assert.That(interval.caseId, Is.EqualTo("original-occurrence"));
                return Task.CompletedTask;
            });
        }

        private static TaskCompletionSource<bool> NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        private static async Task WithFixture(Func<Fixture, Task> body, string request = Request,
            Func<Fixture, IEnumerable<FlowStepRegistrationCandidate>> extraRegistrations = null,
            Func<IFlowStepRegistry, IFlowPlanValidationHost, FlowCompileResult> compile = null)
        {
            var fixture = new Fixture(request, extraRegistrations, compile);
            Exception primary = null;
            try { await body(fixture); }
            catch (OperationCanceledException error)
            {
                primary = error;
                Assert.Fail("Unexpected test cancellation: " + error);
            }
            catch (Exception error) { primary = error; throw; }
            finally
            {
                try { await fixture.Close(); }
                catch (Exception cleanup)
                {
                    if (primary != null) TestContext.WriteLine("Original failure preserved; cleanup unverified: " + cleanup);
                    else Assert.Fail("Test resource cleanup did not finish: " + cleanup);
                }
                finally { TestContext.WriteLine(fixture.Diagnostics()); }
            }
        }

























        private static string ActionNode(string id, string bindings = "{}", string stepId = "fixture.phased") =>
            "{\"kind\":\"Action\",\"nodeId\":\"" + id + "\",\"stepId\":\"" + stepId + "\",\"arguments\":{\"tag\":\"" + id + "\"},\"bindings\":" + bindings + "}";
        private static string Sequence(string id, params string[] nodes) =>
            "{\"kind\":\"Sequence\",\"nodeId\":\"" + id + "\",\"children\":[" + string.Join(",", nodes) + "]}";
        private static string Output(string node, string scope = "currentCase") =>
            "{\"output\":{\"nodeId\":\"" + node + "\",\"scope\":\"" + scope + "\",\"path\":\"/value\"}}";
        private static string Compare(string left, string right, string op = "eq") =>
            "{\"op\":\"" + op + "\",\"left\":" + left + ",\"right\":" + right + "}";
        private static string Case(string id, string normal, string final = null, string parameterSchema = null) =>
            "{\"caseId\":\"" + id + "\",\"normal\":" + normal + ",\"finally\":" + (final ?? Sequence(id + "-finally"))
            + (parameterSchema == null ? "" : ",\"parametersSchema\":" + parameterSchema) + "}";
        private static string PlanRequest(string cases, string rows = null) =>
            "{\"format\":\"upilot.flow\",\"schemaVersion\":2,\"budget\":{\"totalMs\":10000000},\"caseDefinitions\":[" + cases
            + "],\"selection\":[" + (rows ?? "{\"selectionId\":\"row\",\"caseId\":\"case\",\"inputs\":{}}") + "]}";

















        // This fake boundary is deliberately BCL-only. It does not claim legacy JsonUtility wire parity.
        // All actual v2 parent files use the production FlowV2PersistenceCodec and FileStore.
        private sealed partial class Host : IFlowV2ExecutorHost, IFlowPlanValidationHost, IFlowInvocationHost
        {
            private readonly int _thread = Thread.CurrentThread.ManagedThreadId;
            private readonly Dictionary<string, string> _session = new(StringComparer.Ordinal);
            internal readonly List<Exception> Failures = new();
            internal readonly List<string> FailureMessages = new();
            internal volatile string Lifecycle = "original-service-lifetime", PlanAdmissionError = "", ActionAdmissionError = "";
            internal int ActionAdmissionChecks;
            internal bool LegacyEnabled;
            internal IFlowStepRegistry LegacyRegistry;
            private readonly string _root;
            internal readonly NativeResources Resources;
            internal int MainThreadId => _thread;
            internal Host(string root) { _root = root; Resources = new NativeResources(this); }
            internal bool Compiling;
            public bool IsCompiling => Compiling;
            public string ServiceLifecycleId => Lifecycle;
            public string EditorIdentity => "original-editor-process";
            public string ProjectRoot => _root;
            public string FlowReportsDirectory => Path.Combine(_root, "reports");
            public string DiagnosticObservationSource => "controlled-core-fixture";
            public IFlowReportCodec ReportCodec { get; } = new ReportCodec();
            public IFlowGizmosAccess GizmosAccess => null;
            internal IFlowV2NativeResources NativeResourcesOverride;
            public IFlowV2NativeResources NativeResources => NativeResourcesOverride ?? Resources;
            public void RequireMainThread() => Assert.That(Thread.CurrentThread.ManagedThreadId, Is.EqualTo(_thread), "Host/Session/Editor boundary called off owner thread.");
            public Func<bool> CaptureWorkerEligibility(string serviceLifecycleId, string editorIdentity)
            {
                RequireMainThread();
                bool editorMatches = EditorIdentity == editorIdentity;
                var workerProbe = RestoreWorkerProbe;
                return () => { workerProbe?.Invoke(); return editorMatches && Lifecycle == serviceLifecycleId; };
            }
            public string CheckAcceptedPlanAdmission(IFlowExecutor executor, FlowPlan plan) { RequireMainThread(); return PlanAdmissionError; }
            public string CheckAcceptedObservationAdmission(IFlowExecutor executor, FlowPlan plan) { RequireMainThread(); return PlanAdmissionError; }
            public string CheckAcceptedActionAdmission(IFlowExecutor executor, FlowAction action, FlowStepMetadata metadata, bool restoring)
            { RequireMainThread(); ActionAdmissionChecks++; return string.IsNullOrEmpty(PlanAdmissionError) ? ActionAdmissionError : PlanAdmissionError; }
            public string CheckPlanAdmission(IFlowExecutor executor, FlowStepPlan plan)
            { RequireMainThread(); if (!LegacyEnabled) throw new InvalidOperationException("Unexpected v1 admission."); return PlanAdmissionError; }
            public string CheckCurrentStepAdmission(FlowStepMetadata metadata)
            { RequireMainThread(); return string.IsNullOrEmpty(PlanAdmissionError) ? null : PlanAdmissionError; }
            public string CheckRestoreAdmission(FlowStepMetadata metadata, out bool compiling)
            { RequireMainThread(); compiling = false; return string.IsNullOrEmpty(PlanAdmissionError) ? null : PlanAdmissionError; }
            public FlowStepValidation ValidatePlan(FlowStepPlan plan)
            {
                RequireMainThread();
                if (!LegacyEnabled) throw new InvalidOperationException("Unexpected v1 validation.");
                return FlowStepPlanValidator.Validate(new FlowStepValidationRequest { plan = plan }, LegacyRegistry, this);
            }
            public IEnumerable<FlowDiagnostic> ValidateArguments(FlowStepPlan plan, int index, FlowStepDescriptor descriptor, Func<IFlowStep> factory) => Array.Empty<FlowDiagnostic>();
            public IEnumerable<FlowDiagnostic> ValidateLogPolicy(FlowLogRule[] rules) => Array.Empty<FlowDiagnostic>();
            public void ReportValidationException(Exception error, string instance, int index) => Assert.Fail(error.ToString());
            internal Action<IFlowExecutor> CallbackEntering;
            public IDisposable EnterCallback(IFlowExecutor executor, bool writable, Action compiling)
            { RequireMainThread(); CallbackEntering?.Invoke(executor); return new Scope(); }
            public Exception CreateStepFailure(string code, string message, Exception error) => new FlowStepException(code, message, error);
            public FlowStepPlan ClonePlan(FlowStepPlan value) => value?.Copy();
            public FlowStepRun CloneRun(FlowStepRun value) => Json<FlowStepRun>.Read(Json<FlowStepRun>.Write(value));
            internal Action SessionReadObserver;
            public string GetSessionString(string key, string fallback)
            {
                RequireMainThread(); SessionReadObserver?.Invoke();
                return _session.TryGetValue(key, out string value) ? value : fallback;
            }
            internal bool FailSessionWrites;
            internal Action SessionWriteObserver;
            public void SetSessionString(string key, string value)
            {
                RequireMainThread(); SessionSetCalls++;
                if (FailSessionWrites) throw new IOException("Controlled original Session write failure.");
                _session[key] = value;
                SessionWriteObserver?.Invoke();
            }
            public void EraseSessionString(string key) { RequireMainThread(); SessionEraseCalls++; _session.Remove(key); }
            internal int SessionSetCalls, SessionEraseCalls;
            internal int SessionValueCount { get { RequireMainThread(); return _session.Count; } }
            internal string OnlySessionValue { get { RequireMainThread(); return _session.Values.Single(); } }
            internal void ReplaceOnlySessionValue(string json)
            {
                RequireMainThread();
                Assert.That(_session.Count, Is.EqualTo(1));
                _session[_session.Keys.Single()] = json;
            }
            public string EncodeV2SessionFence(FlowV2SessionFence value)
            { RequireMainThread(); return FlowAcceptanceSessionCodec.Encode(Json<FlowV2SessionFence>.Write(value), value); }
            public FlowV2SessionFence DecodeV2SessionFence(string json)
            { RequireMainThread(); return FlowAcceptanceSessionCodec.Decode(json, Json<FlowV2SessionFence>.Read(json)); }
            public string EncodeValidation(FlowStepValidation value) => Json<FlowStepValidation>.Write(value);
            public string EncodeGizmos(FlowGizmosObservation value) => Json<FlowGizmosObservation>.Write(value);
            public string EncodeBoundInputSource(FlowBoundInputSource value) => Json<FlowBoundInputSource>.Write(value);
            public string EncodeCompilationDiagnostic(FlowCompilationDiagnostic value) => Json<FlowCompilationDiagnostic>.Write(value);
            public string EncodeFinallyFailureDiagnostic(FlowFinallyFailureDiagnostic value) => Json<FlowFinallyFailureDiagnostic>.Write(value);
            public string EncodeErrors(FlowStepError[] value) => Json<FlowStepError[]>.Write(value);
            public string SerializePlanHashProjection(FlowStepPlan value, int policy)
            { if (!LegacyEnabled) throw new InvalidOperationException("Unexpected v1 hash projection."); return Json<FlowStepPlan>.Write(value); }
            public string SerializeStepRun(FlowStepRun value, bool pretty) => Json<FlowStepRun>.Write(value);
            public FlowStepRun DeserializeStepRun(string json) => Json<FlowStepRun>.Read(json);
            public string SerializeSuiteRun(FlowStepSuiteRun value, bool pretty) => Json<FlowStepSuiteRun>.Write(value);
            public FlowStepSuiteRun DeserializeSuiteRun(string json) => Json<FlowStepSuiteRun>.Read(json);
            public string SerializeSuiteEnvelope(FlowSuiteRunEnvelope value, bool pretty) => Json<FlowSuiteRunEnvelope>.Write(value);
            public FlowSuiteRunEnvelope DeserializeSuiteEnvelope(string json) => Json<FlowSuiteRunEnvelope>.Read(json);
            public string SerializeSuitePlan(FlowStepSuitePlan value, bool pretty) => Json<FlowStepSuitePlan>.Write(value);
            public string SerializeSuiteRequest(FlowStepSuiteRequest value) => Json<FlowStepSuiteRequest>.Write(value);
            public string SerializeAcceptance(FlowStepSuiteAcceptanceSnapshot value) => Json<FlowStepSuiteAcceptanceSnapshot>.Write(value);
            public string SerializeMetadata(FlowStepMetadata value) => Json<FlowStepMetadata>.Write(value);
            public FlowStepMetadata DeserializeMetadata(string json) => Json<FlowStepMetadata>.Read(json);
            public IFlowOwnedCapture CreateOwnedCapture(string path, string run, bool restore) => throw new InvalidOperationException("Unexpected v1 Capture effect.");
            public IFlowEvidenceSession BorrowCapture(string session) => throw new InvalidOperationException("Unexpected Capture borrow.");
            public void VerifyStoppedCapture(IFlowCaptureObservation manifest) => throw new InvalidOperationException("Unexpected Capture verification.");
            public string CaptureManifestPath(string session) => throw new InvalidOperationException("Unexpected Capture sidecar path.");
            public IFlowConsoleCollector CreateConsoleCollector(string session, long from, long to) => throw new InvalidOperationException("Unexpected Console collector.");
            public IFlowSnapshotAccess CreateSnapshotAccess(FlowSnapshotResourceState state, Action<FlowSnapshotResourceState, bool> commit, Func<long> clock)
            {
                RequireMainThread();
                if (!LegacyEnabled) throw new InvalidOperationException("Unexpected v1 Snapshot access.");
                return new EmptyLegacySnapshots(this, state);
            }
            public void CloseDiagnostics(string run) { RequireMainThread(); }
            public void ReportFailure(string category, string message, Exception error, string scope, bool terminal)
            { RequireMainThread(); FailureMessages.Add(message); Failures.Add(error ?? new InvalidOperationException(message)); }
            public void ReportWarning(string category, string message, string scope) { RequireMainThread(); }
            public void ReportDiagnosticFailure(Exception error) { RequireMainThread(); Failures.Add(error); }
        }
        // Legacy CompleteCurrent observes snapshots even for a resource-free Step. This fake
        // proves only the frozen empty set; it cannot create, poll, cancel or release a resource.
        private sealed class EmptyLegacySnapshots : IFlowSnapshotAccess
        {
            private readonly Host _host;
            private readonly FlowSnapshotResourceState _state;
            internal EmptyLegacySnapshots(Host host, FlowSnapshotResourceState state)
            { _host = host; _state = state; RequireEmpty(); }
            private void RequireEmpty()
            {
                _host.RequireMainThread();
                Assert.That(_state, Is.Not.Null);
                Assert.That(_state.runId, Is.Not.Null.And.Not.Empty);
                Assert.That(_state.operationId, Is.Not.Null.And.Not.Empty);
                Assert.That(_state.reportDirectory, Is.Not.Null.And.Not.Empty);
                Assert.That(_state.snapshots, Is.Not.Null.And.Empty, "The legacy fixture cannot verify actual Snapshot resources.");
                Assert.That(_state.artifacts, Is.Not.Null.And.Empty, "The legacy fixture cannot adopt registered native artifacts.");
            }
            public bool CompleteItem(string instanceId, bool stopOnFailure = false, Func<bool> withinDeadline = null)
            {
                RequireEmpty();
                Assert.That(instanceId, Is.EqualTo("legacy-action"));
                return withinDeadline == null || withinDeadline();
            }
            public string Begin(string instanceId, string evidenceKey, string arguments) =>
                throw new InvalidOperationException("Unexpected legacy Snapshot Begin.");
            public string Poll(string instanceId, string evidenceKey, bool cancel = false) =>
                throw new InvalidOperationException("Unexpected legacy Snapshot Poll/cancel.");
            public string Error(string instanceId, string evidenceKey) =>
                throw new InvalidOperationException("Unexpected legacy Snapshot Error.");
            public bool StopAndObserveRelease(FlowSnapshotRecord record, Func<bool> withinDeadline = null) =>
                throw new InvalidOperationException("Unexpected legacy Snapshot release.");
        }
        private sealed class Scope : IDisposable { public void Dispose() { } }
        // Native calls here are controlled plain-data fixtures, not Unity/actual provider acceptance.
        // The real Core owns their execution, original worker, persistence, failure and report lanes.
        private sealed class NativeResources : IFlowV2NativeResources, IFlowV2NativeResourceWorker, IFlowV2NativeResourceAsync
        {
            private readonly Host _host;
            private readonly object _sync = new();
            private readonly List<FlowNativeResourceOperation> _operations = new();
            private readonly List<int> _workerThreadIds = new();
            internal bool Enabled, EnableAsyncSnapshot, EnableGizmos, ReturnPartialNativeFailure, EnableAsyncFixture;
            internal bool EnableFixtureSequence, FixtureLeaseMissing;
            internal bool EnableSnapshotLifecycle;
            internal int SnapshotVerifyCalls, SnapshotReleaseCalls;
            internal long SnapshotReleaseDeadline;
            internal string SnapshotReleaseResourceId;
            internal const string SnapshotFacts = "{\"acquired\":true,\"released\":false,\"nativeCleanupVerified\":true,"
                + "\"snapshotId\":\"fixture-exact-native-snapshot\",\"ownerToken\":\"test-only-private\","
                + "\"jobJson\":\"{\\\"phase\\\":\\\"captured\\\",\\\"startedAtUtcMs\\\":100,\\\"endedAtUtcMs\\\":200,\\\"persistenceStatus\\\":\\\"pending\\\"}\"}";
            internal FlowNativeResourceOperation? FixtureFailureOperation;
            internal int NativeEffects, NativeOwnedHandles, NativeReleaseEffects;
            internal Exception NativeReleaseFailure;
            internal Exception OriginalNativeFailure;
            internal Action CheckOriginalOwner, CheckOwnedRelease;
            internal readonly TaskCompletionSource<bool> NativeStarted = NewSignal();
            private readonly TaskCompletionSource<bool> _nativeReleased = NewSignal();
            internal Task<FlowNativeResourceObservation> OriginalAsyncTask;
            internal void ReleaseNative() => _nativeReleased.TrySetResult(true);
            internal Exception PrepareFailure;
            internal Action AfterReadOnlyPrepare;
            internal FlowNativeResourceOperation[] ExecutedOperations { get { lock (_sync) return _operations.ToArray(); } }
            internal int[] WorkerThreadIds { get { lock (_sync) return _workerThreadIds.ToArray(); } }
            internal NativeResources(Host host) { _host = host; }
            public FlowNativeResourceObservation Prepare(FlowNativeResourceRequest request)
            {
                _host.RequireMainThread();
                if (!Enabled) throw new InvalidOperationException("Unexpected native resource preparation in a resource-free Action.");
                AfterReadOnlyPrepare?.Invoke();
                return new FlowNativeResourceObservation(request.ResourceId, "{\"acquired\":false}", false, false);
            }
            public FlowNativeResourceObservation Observe(FlowNativeResourceRequest request, string facts)
            {
                _host.RequireMainThread();
                if (EnableFixtureSequence && (request.Kind == FlowNativeResourceKind.Host || request.Kind == FlowNativeResourceKind.UiSession))
                {
                    if (FixtureLeaseMissing) throw new InvalidOperationException("CONTROLLED_ORIGINAL_FIXTURE_LEASE_MISSING");
                    return new FlowNativeResourceObservation(request.ResourceId, facts, true, true);
                }
                if (Enabled && EnableSnapshotLifecycle && request.Kind == FlowNativeResourceKind.Snapshot)
                    return new FlowNativeResourceObservation(request.ResourceId, facts, true, false);
                throw new InvalidOperationException("Unexpected native observation in this controlled owner fixture.");
            }
            public FlowNativeResourceObservation ExecuteCommitted(FlowCommittedResourcePhase phase, Action checkOriginalOwner)
            {
                _host.RequireMainThread();
                if (Enabled && EnableSnapshotLifecycle && phase.Resource.Kind == FlowNativeResourceKind.Snapshot
                    && phase.Operation == FlowNativeResourceOperation.Release)
                {
                    checkOriginalOwner();
                    Assert.That(OriginalAsyncTask.IsCompleted, Is.True, "No release before actual native termination.");
                    Assert.That(NativeOwnedHandles, Is.Zero);
                    SnapshotReleaseCalls++; SnapshotReleaseDeadline = phase.Resource.DeadlineUtcMs;
                    SnapshotReleaseResourceId = phase.Resource.ResourceId;
                    lock (_sync) _operations.Add(phase.Operation);
                    return new FlowNativeResourceObservation(phase.Resource.ResourceId,
                        phase.OwnedFactsJson.Replace("\"released\":false", "\"released\":true"), true, true);
                }
                if (!Enabled || !EnableGizmos || phase.Resource.Kind != FlowNativeResourceKind.Gizmos
                    || phase.Operation != FlowNativeResourceOperation.Acquire && phase.Operation != FlowNativeResourceOperation.Release)
                    throw new InvalidOperationException("Unexpected native main-thread effect in this controlled owner fixture.");
                checkOriginalOwner();
                lock (_sync) _operations.Add(phase.Operation);
                bool release = phase.Operation == FlowNativeResourceOperation.Release;
                return new FlowNativeResourceObservation(phase.Resource.ResourceId,
                    release ? "{\"acquired\":false}" : "{\"acquired\":true}", release, release);
            }
            public Task<FlowNativeResourceObservation> ExecuteCommittedAsync(FlowCommittedResourcePhase phase,
                Action checkOriginalOwner, Action checkOwnedRelease, Action checkOriginalWorkerOwner = null, Action checkOriginalActionAdmission = null)
            {
                _host.RequireMainThread();
                if (EnableFixtureSequence && (phase.Resource.Kind == FlowNativeResourceKind.Host || phase.Resource.Kind == FlowNativeResourceKind.UiSession))
                {
                    checkOriginalOwner();
                    lock (_sync) _operations.Add(phase.Operation);
                    NativeEffects++;
                    bool failed = FixtureFailureOperation == phase.Operation;
                    return Task.FromResult(new FlowNativeResourceObservation(phase.Resource.ResourceId,
                        "{\"exactLeaseId\":\"controlled-boundary-lease\"}", true, !failed,
                        failed ? "CONTROLLED_FIXTURE_NATIVE_FAILURE" : ""));
                }
                if (EnableAsyncFixture)
                {
                    if (phase.Resource.Kind != FlowNativeResourceKind.Host && phase.Resource.Kind != FlowNativeResourceKind.UiSession
                        || OriginalAsyncTask != null) throw new InvalidOperationException("Unexpected or repeated fixture dispatch.");
                    CheckOriginalOwner = checkOriginalOwner; CheckOwnedRelease = checkOwnedRelease;
                    OriginalAsyncTask = RunFixture(); return OriginalAsyncTask;
                    async Task<FlowNativeResourceObservation> RunFixture()
                    {
                        checkOriginalOwner();
                        Assert.That(_host.SessionValueCount, Is.EqualTo(1));
                        var fence = _host.DecodeV2SessionFence(_host.OnlySessionValue);
                        Assert.That(fence.storagePending && fence.callbackDispatched, Is.True);
                        Assert.That(fence.callbackPurpose, Does.StartWith("ParentFixture:"));
                        Assert.That(fence.phaseTicketId, Is.EqualTo(phase.TicketId));
                        NativeStarted.TrySetResult(true);
                        await _nativeReleased.Task;
                        _host.RequireMainThread(); checkOriginalOwner(); NativeEffects++;
                        return new FlowNativeResourceObservation(phase.Resource.ResourceId,
                            "{\"exactLeaseId\":\"controlled-parent-lease\"}", true, true);
                    }
                }
                if (!Enabled || !EnableAsyncSnapshot || phase.Resource.Kind != FlowNativeResourceKind.Snapshot
                    || phase.Operation != FlowNativeResourceOperation.Acquire || OriginalAsyncTask != null)
                    throw new InvalidOperationException("Unexpected or repeated asynchronous native dispatch.");
                CheckOriginalOwner = checkOriginalOwner;
                CheckOwnedRelease = checkOwnedRelease;
                OriginalAsyncTask = Run();
                return OriginalAsyncTask;

                async Task<FlowNativeResourceObservation> Run()
                {
                    checkOriginalOwner();
                    NativeOwnedHandles++;
                    if (EnableSnapshotLifecycle) lock (_sync) _operations.Add(phase.Operation);
                    NativeStarted.TrySetResult(true);
                    try
                    {
                        await _nativeReleased.Task;
                        _host.RequireMainThread();
                        checkOriginalOwner();
                        NativeEffects++;
                        return new FlowNativeResourceObservation(phase.Resource.ResourceId,
                            EnableSnapshotLifecycle ? SnapshotFacts
                                : "{\"acquired\":true,\"snapshotId\":\"fixture-exact-native-snapshot\"}", true, false);
                    }
                    catch (Exception error) when (ReturnPartialNativeFailure) { OriginalNativeFailure = error; }
                    finally
                    {
                        try
                        {
                            _host.RequireMainThread();
                            checkOwnedRelease();
                            NativeReleaseEffects++;
                            NativeOwnedHandles--;
                        }
                        catch (Exception error) { NativeReleaseFailure = error; }
                    }
                    return new FlowNativeResourceObservation(phase.Resource.ResourceId,
                        "{\"acquireDispatched\":true,\"nativeCleanupVerified\":" + (NativeOwnedHandles == 0 ? "true" : "false")
                        + ",\"ownedHandles\":" + NativeOwnedHandles.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}",
                        true, false, "FIXTURE_NATIVE_UNVERIFIED", OriginalNativeFailure);
                }
            }
            public FlowNativeResourceObservation ExecuteFrozen(FlowCommittedResourcePhase phase, Action checkOriginalOwner)
            {
                checkOriginalOwner();
                lock (_sync)
                {
                    _operations.Add(phase.Operation);
                    _workerThreadIds.Add(Thread.CurrentThread.ManagedThreadId);
                }
                if (Enabled && EnableSnapshotLifecycle && phase.Resource.Kind == FlowNativeResourceKind.Snapshot
                    && phase.Operation == FlowNativeResourceOperation.Verify)
                {
                    Interlocked.Increment(ref SnapshotVerifyCalls);
                    return new FlowNativeResourceObservation(phase.Resource.ResourceId, phase.OwnedFactsJson, true, true);
                }
                if (!Enabled || phase.Resource.Kind != FlowNativeResourceKind.AssetTransfer
                    || phase.Operation != FlowNativeResourceOperation.Prepare || PrepareFailure == null)
                    throw new InvalidOperationException("The owner dispatched an unexpected dependent native phase.");
                return new FlowNativeResourceObservation(phase.Resource.ResourceId, phase.OwnedFactsJson,
                    true, false, "FIXTURE_NATIVE_PREPARE_FAILED", PrepareFailure);
            }
        }
        private sealed class ReportCodec : IFlowReportCodec
        {
            public string EncodeEvent(FlowReportEvent value) => Json<FlowReportEvent>.Write(value);
            public FlowReportEvent DecodeEvent(string json) => Json<FlowReportEvent>.Read(json);
            public string EncodeSummary(FlowReportSummary value, bool pretty) => Json<FlowReportSummary>.Write(value);
            public FlowReportSummary DecodeSummary(string json) => Json<FlowReportSummary>.Read(json);
            public string EncodeConsolePolicy(FlowConsolePolicyDocument value) => Json<FlowConsolePolicyDocument>.Write(value);
        }
        private static class Json<T>
        {
            internal static string Write(T value)
            {
                using var stream = new MemoryStream();
                new DataContractJsonSerializer(typeof(T)).WriteObject(stream, value);
                return Encoding.UTF8.GetString(stream.ToArray());
            }
            internal static T Read(string json)
            {
                using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
                return (T)new DataContractJsonSerializer(typeof(T)).ReadObject(stream);
            }
        }
    }
}
