using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using CodingRiver.UPilot.Flow.Core;

namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed partial class FlowV2OwnerBoundaryTests
    {
        // The real Core/parent slot runs these controlled native tasks. They deliberately
        // never invoke a nested official UTF runner inside the outer NUnit runner.
        private sealed class UnityTestStep : IFlowPhasedStep
        {
            private readonly Fixture _fixture;
            private string _resource;
            internal UnityTestStep(Fixture fixture) { _fixture = fixture; }
            private UnityTestResources Native => (UnityTestResources)_fixture.Host.NativeResourcesOverride;
            public string Validate(string run, string instance, string context, string arguments) => "{\"ok\":true}";
            public void Execute(string run, string instance, string context, string arguments)
            {
                _fixture.ExecuteCalls++;
                _resource = _fixture.V2.RequestResource(run, instance, FlowNativeResourceKind.UnityTestRun, "original", "{}").ResourceId;
                _fixture.LastResourceId = _resource;
                _fixture.V2.RequestPhase(run, instance, new FlowPhaseRequest("await", "fixture.utf.await"));
                _fixture.AfterExecuteProposal?.Invoke();
            }
            public void ExecuteCommittedPhase(FlowCommittedPhase phase)
            {
                Assert.That(phase.Operation, Is.EqualTo("fixture.utf.await"));
                _fixture.Effects++;
            }
            public string Poll(string run, string instance, string context, string arguments)
            {
                _fixture.PollCalls++;
                if (Native.FailBusinessPoll) return "{\"status\":\"Failed\",\"errorCode\":\"CONTROLLED_UTF_FINALLY_FAILURE\"}";
                var resource = _fixture.V2.ObserveResource(run, instance, _resource);
                return resource.Terminal && resource.Verified ? "{\"status\":\"Succeeded\"}" : "{\"status\":\"Running\"}";
            }
            public string GetError(string run, string instance, string context, string error, string arguments) =>
                "{\"code\":\"CONTROLLED_UTF_FAILURE\",\"message\":\"controlled\",\"diagnostic\":\"\"}";
            public void Cancel(string run, string instance, string context, string arguments)
            {
                _fixture.CancelCalls++;
                _fixture.V2.RequestResourceOperation(run, instance, _resource, FlowNativeResourceOperation.TestCancel);
            }
            public string Cleanup(string run, string instance, string context, string arguments)
            {
                _fixture.CleanupCalls++;
                var resource = _fixture.V2.ObserveResource(run, instance, _resource);
                return resource.Terminal && resource.Verified ? "{\"status\":\"Succeeded\"}" : "{\"status\":\"Running\"}";
            }
            public string Restore(string run, string instance, string context, string arguments) => "{\"status\":\"Unsupported\"}";
        }

        private sealed class UnityTestResources : IFlowV2NativeResources, IFlowV2NativeResourceAsync
        {
            internal const string OfficialGuid = "d6a19c9c-5fc8-48dc-b228-49be4aa94ebc";
            private readonly Host _host;
            internal readonly TaskCompletionSource<bool> StartReached = NewSignal(), StartRelease = NewSignal();
            internal readonly TaskCompletionSource<bool> FlushReached = NewSignal(), FlushRelease = NewSignal();
            internal readonly TaskCompletionSource<bool> CancelReached = NewSignal(), CancelRelease = NewSignal();
            internal readonly List<FlowNativeResourceOperation> Operations = new();
            internal Task<FlowNativeResourceObservation> ActualNativeTask;
            internal Task ActualEvidenceWorker;
            internal bool PendingEvidence, Active, Authoritative, Released, CancelAccepted, FailBusinessPoll, SuspendCancel;
            internal bool EditorCleanupReady = true;
            internal Action AfterExecuteEffect;
            internal int ExecuteCalls, FlushCalls, CancelCalls, CancelEffects, UnregisterCalls, DestroyCalls, PureObservations;
            internal string ExecuteTicket, CancelTicket;
            internal long ExecuteDeadline, CancelDeadline;
            internal Action OriginalMainGuard, ImplicitReleaseGuard, OriginalWorkerGuard;
            internal UnityTestResources(Host host) { _host = host; }
            internal void ReleaseAll() { StartRelease.TrySetResult(true); FlushRelease.TrySetResult(true); CancelRelease.TrySetResult(true); }
            internal void CompleteNormally() { _host.RequireMainThread(); Active = false; Authoritative = true; }
            private FlowNativeResourceObservation Facts(string id)
            {
                string facts = "{\"testOfficialGuid\":\"" + (ExecuteCalls == 0 ? "" : OfficialGuid)
                    + "\",\"testExecuteTicket\":\"" + (ExecuteTicket ?? "") + "\",\"testRunnerState\":\"" + (Active ? "active" : "inactive")
                    + "\",\"testEvidencePending\":" + (PendingEvidence ? "true" : "false")
                    + ",\"testEditorCleanupReady\":" + (EditorCleanupReady ? "true" : "false")
                    + ",\"testOwnershipUnknown\":false,\"testResultAuthoritative\":" + (Authoritative ? "true" : "false")
                    + ",\"testCancelRequested\":" + (CancelCalls > 0 ? "true" : "false")
                    + ",\"testCancelAccepted\":" + (CancelAccepted ? "true" : "false")
                    + ",\"testOutcome\":\"" + (CancelAccepted ? "aborted" : Authoritative ? "completed" : "pending") + "\"}";
                return new FlowNativeResourceObservation(id, facts, Released, Released && Authoritative && !PendingEvidence);
            }
            public FlowNativeResourceObservation Prepare(FlowNativeResourceRequest request)
            { _host.RequireMainThread(); Assert.That(request.Kind, Is.EqualTo(FlowNativeResourceKind.UnityTestRun)); return Facts(request.ResourceId); }
            public FlowNativeResourceObservation Observe(FlowNativeResourceRequest request, string facts)
            { _host.RequireMainThread(); PureObservations++; return Facts(request.ResourceId); }
            public FlowNativeResourceObservation ExecuteCommitted(FlowCommittedResourcePhase phase, Action guard) =>
                throw new InvalidOperationException("UTF must retain its actual Task in the original Core slot.");
            public Task<FlowNativeResourceObservation> ExecuteCommittedAsync(FlowCommittedResourcePhase phase,
                Action mainGuard, Action ownedReleaseGuard, Action workerGuard = null, Action actionGuard = null)
            {
                _host.RequireMainThread(); mainGuard();
                Assert.That(workerGuard, Is.Not.Null); Assert.That(actionGuard, Is.Not.Null); Assert.That(phase.TicketId, Is.Not.Null.And.Not.Empty);
                Assert.That(ActualNativeTask == null || ActualNativeTask.IsCompleted, Is.True, "No overlapping native slot.");
                OriginalMainGuard = mainGuard; ImplicitReleaseGuard = ownedReleaseGuard; OriginalWorkerGuard = workerGuard;
                Operations.Add(phase.Operation);
                ActualNativeTask = Run(); return ActualNativeTask;
                async Task<FlowNativeResourceObservation> Run()
                {
                    if (phase.Operation == FlowNativeResourceOperation.TestExecute)
                    {
                        actionGuard(); Assert.That(ExecuteCalls++, Is.Zero); AfterExecuteEffect?.Invoke(); ExecuteTicket = phase.TicketId; ExecuteDeadline = phase.Resource.DeadlineUtcMs;
                        StartReached.TrySetResult(true); await StartRelease.Task;
                        _host.RequireMainThread(); mainGuard(); Active = true;
                    }
                    else if (phase.Operation == FlowNativeResourceOperation.Observe)
                    {
                        FlushCalls++;
                        ActualEvidenceWorker = Task.Run(async () => {
                            workerGuard(); FlushReached.TrySetResult(true); await FlushRelease.Task.ConfigureAwait(false); workerGuard();
                        });
                        await ActualEvidenceWorker; _host.RequireMainThread(); mainGuard(); PendingEvidence = false;
                    }
                    else if (phase.Operation == FlowNativeResourceOperation.TestCancel)
                    {
                        Assert.That(CancelCalls++, Is.Zero, "The original official GUID may be canceled at most once.");
                        Assert.That(FlowJsonSchema.Property(FlowJsonCodec.ParseObject(phase.OwnedFactsJson), "testOfficialGuid").Value,
                            Is.EqualTo(OfficialGuid));
                        CancelTicket = phase.TicketId; CancelDeadline = phase.Resource.DeadlineUtcMs;
                        CancelReached.TrySetResult(true); if (SuspendCancel) await CancelRelease.Task;
                        _host.RequireMainThread(); mainGuard(); actionGuard(); CancelEffects++; Active = false; CancelAccepted = true;
                    }
                    else if (phase.Operation == FlowNativeResourceOperation.Release)
                    {
                        mainGuard(); actionGuard(); Assert.That(EditorCleanupReady, Is.True); Assert.That(Active, Is.False); Assert.That(Authoritative || CancelAccepted, Is.True);
                        UnregisterCalls++; mainGuard(); actionGuard(); DestroyCalls++; Released = true; Authoritative = true;
                    }
                    else throw new InvalidOperationException("Unexpected UTF native operation: " + phase.Operation);
                    return Facts(phase.Resource.ResourceId);
                }
            }
        }

        private static string UnityTestPlan(bool inFinally = false) => PlanRequest(Case("case",
            inFinally ? Sequence("normal-empty") : ActionNode("utf", stepId: "fixture.utf"),
            inFinally ? Sequence("finally", ActionNode("utf-finally", stepId: "fixture.utf"), ActionNode("forbidden-after-hard-failure")) : null));


















    }
}
