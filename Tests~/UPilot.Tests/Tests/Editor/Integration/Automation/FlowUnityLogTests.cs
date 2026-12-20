using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Tests.Automation
{
    public sealed class FlowUnityLogTests
    {
        private string _dir;
        [SetUp] public void Setup() { _dir = Path.Combine(Path.GetFullPath(Path.Combine(Application.dataPath,"..")),"Temp","FlowUnityLogTests",Guid.NewGuid().ToString("N")); Directory.CreateDirectory(_dir); }
        [TearDown] public void Cleanup() { foreach (string f in Directory.GetFiles(_dir)) File.Delete(f); Directory.Delete(_dir); }
        private ConsoleCaptureManifest Session(string id) => new() { ownerId="owner", sessionId=id, jsonlPath=Path.Combine(_dir,"unity.log") };
        private static FlowConsoleRecord Row(long n) => new() { sequence=n, logType="Error", timestampUtcMs=123, threadId=10, message="前\r\n@Error 伪头\n🌕", stackTrace="one\rtwo\r" };
        private static async Task Finished(Task task, Task deadline)
        { await Task.WhenAny(task, deadline); Assert.That(task.IsCompleted,Is.True,"Operation exceeded original test deadline"); try { await task; } catch(OperationCanceledException ex) { Assert.Fail(ex.ToString()); } }

        [Test] public async Task PausedWriterDoesNotBlockEditorOrPublishHalfAnEvent()
        {
            int editor=Thread.CurrentThread.ManagedThreadId; var entered=new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release=new ManualResetEventSlim(); var deadline=Task.Delay(10000); var m=Session("capture_A");
            var w=new FlowUnityLogWriter(m,new FlowUnityLogWriter.Position(),beforeFlush:()=>{entered.TrySetResult(Thread.CurrentThread.ManagedThreadId); if(!release.Wait(TimeSpan.FromSeconds(8))) throw new TimeoutException();});
            Assert.That(w.Offer(Row(0),2,true,out var lines),Is.True); using var cancel=new CancellationTokenSource(); var a=w.WaitThroughAsync(1,CancellationToken.None); var b=w.WaitThroughAsync(1,CancellationToken.None); var canceled=w.WaitThroughAsync(1,cancel.Token);
            var tick=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously); void Tick()=>tick.TrySetResult(true);
            try {
                await Finished(entered.Task,deadline); Assert.That(await entered.Task,Is.Not.EqualTo(editor)); EditorApplication.update+=Tick; await Finished(tick.Task,deadline);
                Assert.That(a.IsCompleted || b.IsCompleted || lines.IsCompleted,Is.False); Assert.That(w.Committed.bytes,Is.Zero); Assert.That(canceled.IsCompleted,Is.False);
                cancel.Cancel(); await Task.WhenAny(canceled,deadline); Assert.That(canceled.IsCanceled,Is.True);
                Assert.That(a.IsCompleted || b.IsCompleted,Is.False);
                Assert.That(w.Offer(Row(1),2),Is.True); Assert.That(w.Offer(Row(2),2),Is.False,"The in-flight batch counts toward the bound");
                release.Set(); await Finished(Task.WhenAll(a,b,lines),deadline); Assert.That(w.Committed.next,Is.EqualTo(1));
                Assert.That((await lines).Item1,Is.EqualTo(2)); await Finished(w.Flush(2,true),deadline);
                var p=w.Committed; var seen=0; FlowUnityLogFormat.Verify(new FlowReportArtifact{kind=FlowUnityLogFormat.Kind,referenceVersion=2,path=m.jsonlPath,recordId=m.sessionId,runId=m.ownerId,offset=p.offset,bytes=p.bytes,sha256=p.hash,firstLine=p.firstLine,lastLine=p.lastLine},null,row=>{ Assert.That(row.sequence,Is.EqualTo(seen++)); Assert.That(row.message,Is.EqualTo(Row(0).message)); Assert.That(row.stackTrace,Is.EqualTo(Row(0).stackTrace)); }); Assert.That(seen,Is.EqualTo(2));
            } finally { EditorApplication.update-=Tick; release.Set(); cancel.Cancel(); await Finished(Task.WhenAll(a,b),deadline); }
        }
        [Test] public async Task ReloadReconcilesOnlyTheUnconfirmedTail()
        {
            var m=Session("capture_reload"); var pos=new FlowUnityLogWriter.Position(); var row=Row(0);
            using var bytes=new MemoryStream(); FlowUnityLogFormat.Start(bytes,m.sessionId,m.ownerId); FlowUnityLogFormat.Write(bytes,row);
            File.WriteAllBytes(m.jsonlPath,bytes.ToArray().Take(17).ToArray());
            var restored=new FlowUnityLogWriter(m,pos,new[]{row},true); await Finished(restored.Flush(1,true),Task.Delay(5000));
            CollectionAssert.AreEqual(bytes.ToArray(),File.ReadAllBytes(m.jsonlPath)); Assert.That(restored.Committed.next,Is.EqualTo(1));
        }
        [Test] public async Task FailedAppendNeverPublishesARangeOrADiagnosticPointer()
        {
            var w=new FlowUnityLogWriter(Session("bad"),new FlowUnityLogWriter.Position(),beforeFlush:()=>throw new IOException("fixture write fault"));
            Assert.That(w.Offer(Row(0),2,true,out var location),Is.True);
            var stopped=w.Flush(1,true); var deadline=Task.Delay(5000); await Task.WhenAny(stopped,deadline);
            Assert.That(stopped.IsFaulted,Is.True); try { await stopped; } catch(IOException ex) { Assert.That(ex.Message,Is.EqualTo("fixture write fault")); }
            await Finished(location,deadline); Assert.That(await location,Is.EqualTo((0L,0L))); Assert.That(w.Committed.bytes,Is.Zero); Assert.That(w.Committed.next,Is.Zero);
            var saved=w.Freeze(Session("bad")); var afterReload=new FlowUnityLogWriter(saved.manifest,saved.position,saved.pending,saved.reconcile,restoredError:saved.error);
            Assert.That(afterReload.Offer(Row(1),2),Is.False,"A known write failure must not replay after reload");
        }
        [TestCase(Logger.LogLevel.Debug)]
        [TestCase(Logger.LogLevel.Info)]
        [TestCase(Logger.LogLevel.Warning)]
        [TestCase(Logger.LogLevel.Error)]
        [TestCase(Logger.LogLevel.Exception)]
        public async Task NativeMarkerAndWarningPolicyUseOriginalOccurrenceAtEveryLevel(Logger.LogLevel level)
        {
            if (UPilotConsoleCaptureApi.GetBoundary().ok) Assert.Ignore("Requires a free Capture slot");
            string id = Guid.NewGuid().ToString("N");
            string marker = "business-marker-" + id, warning = "business-warning-" + id;
            var previous = Logger.MinLevel;
            string session = null;
            var deadline = Task.Delay(10000);
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                Logger.MinLevel = level;
                var capture = UPilotConsoleCaptureApi.Start(new ConsoleCaptureStartPayload {
                    path = _dir, ownerId = id, ownerToken = id, requestKey = id, runText = true, excludeUPilot = false
                }, "Flow");
                Assert.That(capture.ok, Is.True, capture.error);
                session = capture.session.sessionId;
                Debug.Log(marker);
                UPilotConsoleCaptureApi.FlowMark(session, id, false);
                Debug.Log(marker);
                Debug.LogWarning(warning);
                UPilotConsoleCaptureApi.FlowMark(session, id, true);
                Debug.Log(marker);

                long from = UPilotConsoleCaptureApi.GetFlowMark(session, id, false);
                long to = UPilotConsoleCaptureApi.GetFlowMark(session, id, true);
                Assert.That(from, Is.GreaterThanOrEqualTo(0));
                Assert.That(to, Is.GreaterThan(from));
                var query = await UPilotConsoleCaptureApi.ReadThroughAsync(new ConsoleCaptureReadPayload {
                    sessionId = session, fromSequence = from, toSequence = to, count = 1,
                    logType = "Log", contains = new[] { marker }, includeStackTrace = false
                }, to, budget.Token);
                Assert.That(query.ok, Is.True, query.error);
                Assert.That(query.scanComplete && query.diskSnapshotNextSequence >= to, Is.True);
                Assert.That(query.totalMatchCount, Is.EqualTo(1));

                var records = await UPilotConsoleCaptureApi.ReadThroughAsync(new ConsoleCaptureReadPayload {
                    sessionId = session, fromSequence = from, toSequence = to
                }, to, budget.Token, all: true);
                Assert.That(records.ok && records.scanComplete, Is.True, records.error);
                var policy = FlowLogPolicyApi.Evaluate(records.logs,
                    new[] { new FlowLogInterval { caseId = id, phaseId = "Normal", fromSequenceInclusive = from, toSequenceExclusive = to } },
                    new[] { new FlowLogRule { id = "business-warning", action = "deny", levels = new[] { "Warning" }, messageContains = warning } });
                Assert.That(policy.policyValid && policy.evidenceComplete, Is.True);
                Assert.That(policy.blockedCount, Is.EqualTo(1));
                Assert.That(policy.passed, Is.False);
            }
            catch (OperationCanceledException error) { Assert.Fail("Capture query did not finish: " + error); }
            finally
            {
                Logger.MinLevel = previous;
                if (session != null)
                {
                    var stop = UPilotConsoleCaptureService.AwaitFlowStop(UPilotConsoleCaptureApi.Stop(session, id));
                    await Finished(stop, deadline);
                    Assert.That(stop.Result.ok, Is.True, stop.Result.error);
                }
            }
        }

        [Test] public async Task FlowSessionsShareOneFileAndEarlierRangesStayReadable()
        {
            if (UPilotConsoleCaptureApi.GetBoundary().ok) Assert.Ignore("Requires a free Capture slot");
            var deadline=Task.Delay(10000); ConsoleCaptureManifest first=null; string current=null;
            try {
                for(int i=0;i<3;i++) {
                    var r=UPilotConsoleCaptureApi.Start(new ConsoleCaptureStartPayload{path=_dir,runText=true,ownerId="test"+i,ownerToken="fixture",requestKey="test"+i,excludeUPilot=false,flushIntervalMs=60000},"Flow");
                    Assert.That(r.ok,Is.True,r.error); current=r.session.sessionId;
                    if (i>0) { Debug.Log("run-log message "+i+"\nsecond line"); long to=UPilotConsoleCaptureApi.GetBoundary(current).nextSequence;
                        var read=UPilotConsoleCaptureApi.ReadThroughAsync(new ConsoleCaptureReadPayload{sessionId=current,fromSequence=0,contains=new[]{"run-log message"}},to,CancellationToken.None);
                        Debug.Log("after-boundary"); await Finished(read,deadline); Assert.That(read.Result.scanComplete && read.Result.logs.Count==1 && read.Result.logs[0].firstLine>0,Is.True); }
                    var stop=UPilotConsoleCaptureService.AwaitFlowStop(UPilotConsoleCaptureApi.Stop(current,"fixture")); await Finished(stop,deadline); Assert.That(stop.Result.ok,Is.True,stop.Result.error); current=null;
                    if(i==0) { Assert.That(stop.Result.session.totalCount,Is.Zero); Assert.That(File.Exists(stop.Result.session.jsonlPath),Is.False); }
                    Assert.That(stop.Result.session.committedNext,Is.EqualTo(stop.Result.session.nextSequence));
                    if(i==1) first=stop.Result.session;
                }
                var old=UPilotConsoleCaptureApi.ReadAsync(new ConsoleCaptureReadPayload{sessionId=first.sessionId,contains=new[]{"run-log message 1"}}); await Finished(old,deadline);
                Assert.That(old.Result.totalMatchCount,Is.EqualTo(1)); var verify=UPilotConsoleCaptureApi.VerifyStoppedAsync(first.sessionId); await Finished(verify,deadline);
                Assert.That(verify.Result.artifactsVerified,Is.True,verify.Result.errorMessage); CollectionAssert.AreEqual(new[]{"unity.log"},Directory.GetFileSystemEntries(_dir).Select(Path.GetFileName));
            } finally { if(current!=null) await Finished(UPilotConsoleCaptureService.AwaitFlowStop(UPilotConsoleCaptureApi.Stop(current,"fixture")),deadline); }
        }
    }
}
