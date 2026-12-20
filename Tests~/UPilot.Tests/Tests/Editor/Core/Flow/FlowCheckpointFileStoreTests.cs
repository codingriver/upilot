using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    // Offline authored, never compiled/run. These are physical schema/byte fixtures, not accepted plans,
    // owner receipts, semantic checkpoint validity or Restore/admission evidence. No Unity API is used.
    public sealed class FlowCheckpointFileStoreTests
    {
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private static readonly Action Guard = () => { };

        private sealed class Budget
        {
            private readonly Stopwatch _elapsed = Stopwatch.StartNew();
            internal TimeSpan Remaining => TimeSpan.FromMilliseconds(Math.Max(0, 30000 - _elapsed.ElapsedMilliseconds));
            internal async Task Await(Task task)
            {
                if (await Task.WhenAny(task, Task.Delay(Remaining)).ConfigureAwait(false) != task)
                    throw new TimeoutException("Original fixed test budget expired; this does not terminate physical work.");
                await task.ConfigureAwait(false);
            }
        }

        private sealed class WorkerGate
        {
            private readonly Budget _budget;
            private readonly ManualResetEventSlim _release = new ManualResetEventSlim(false);
            internal readonly TaskCompletionSource<bool> Started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            internal WorkerGate(Budget budget) { _budget = budget; }
            // Only the separately scheduled production worker calls Hold. Its release has no Unity/main-thread dependency.
            internal void Hold()
            {
                Started.TrySetResult(true);
                if (!_release.Wait(_budget.Remaining)) throw new TimeoutException("Controlled worker gate exhausted the original test budget.");
            }
            internal void Release() => _release.Set();
            internal void Dispose() => _release.Dispose();
        }

        private sealed class Context
        {
            internal readonly string Root = Path.Combine(Path.GetTempPath(), "upilot-flow-file-port-tests-" + Guid.NewGuid().ToString("N"));
            internal readonly Budget Budget = new Budget();
            internal readonly List<WorkerGate> Gates = new List<WorkerGate>();
            internal readonly List<Task> Workers = new List<Task>();
            internal string Target => Path.Combine(Root, "parent.json");
            internal Context() { VerifyRoot(); Directory.CreateDirectory(Root); }
            private void VerifyRoot()
            {
                string parent = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;
                string resolved = Path.GetFullPath(Root);
                if (!resolved.StartsWith(parent + "upilot-flow-file-port-tests-", StringComparison.Ordinal)
                    || !string.Equals(Path.GetDirectoryName(resolved) + Path.DirectorySeparatorChar, parent, StringComparison.Ordinal))
                    throw new InvalidOperationException("Test cleanup path escaped the isolated OS Temp directory.");
            }
            internal WorkerGate Gate() { var gate = new WorkerGate(Budget); Gates.Add(gate); return gate; }
            internal Task<T> Track<T>(Func<T> call) { var task = Task.Run(call); Workers.Add(task); return task; }
            internal async Task Finish(Exception primary)
            {
                foreach (var gate in Gates) gate.Release();
                Exception cleanup = null;
                foreach (var worker in Workers)
                {
                    try { await Budget.Await(worker).ConfigureAwait(false); }
                    catch (Exception error) { if (!ReferenceEquals(error, primary) && cleanup == null) cleanup = error; }
                }
                // Never remove files or dispose gates while an original physical worker remains alive.
                if (Workers.All(worker => worker.IsCompleted))
                {
                    try { VerifyRoot(); Directory.Delete(Root, true); foreach (var gate in Gates) gate.Dispose(); }
                    catch (Exception error) { if (cleanup == null) cleanup = error; }
                }
                else cleanup = cleanup ?? new TimeoutException("Physical worker unfinished; isolated test directory retained: " + Root);
                if (cleanup != null)
                {
                    if (primary != null) primary.Data["PhysicalStoreTestCleanupFailure"] = cleanup;
                    else throw cleanup;
                }
            }
        }

        private static async Task InDirectory(Func<Context, Task> test)
        {
            var context = new Context(); Exception primary = null;
            try { await test(context).ConfigureAwait(false); }
            catch (Exception error) { primary = error; throw; }
            finally { await context.Finish(primary).ConfigureAwait(false); }
        }
        private static Task InDirectory(Action<Context> test) => InDirectory(context => { test(context); return Task.CompletedTask; });

        private sealed class SpyIO : IFlowCheckpointFileIO
        {
            internal readonly FlowCheckpointPhysicalFileIO Physical = new FlowCheckpointPhysicalFileIO();
            internal int Reads, Creates, Directories, Flushes, Replaces, Moves;
            internal Action<string> BeforeRead, BeforeCreate;
            internal Func<string, Stream, Stream> WrapRead, WrapWrite;
            internal Func<string, FileAttributes?> Attributes;
            internal Action BeforeFlush, AfterFlush, BeforeReplace, AfterReplace, BeforeMove, AfterMove;
            public FileAttributes GetAttributes(string path) => Attributes?.Invoke(path) ?? Physical.GetAttributes(path);
            public Stream OpenRead(string path)
            {
                Reads++; BeforeRead?.Invoke(path); var stream = Physical.OpenRead(path);
                return WrapRead == null ? stream : WrapRead(path, stream);
            }
            public Stream CreateNew(string path)
            {
                Creates++; BeforeCreate?.Invoke(path); var stream = Physical.CreateNew(path);
                return WrapWrite == null ? stream : WrapWrite(path, stream);
            }
            public void CreateDirectory(string path) { Directories++; Physical.CreateDirectory(path); }
            public void FlushToDisk(Stream stream)
            {
                Flushes++; BeforeFlush?.Invoke();
                Physical.FlushToDisk(stream is FaultStream wrapped ? wrapped.Inner : stream); AfterFlush?.Invoke();
            }
            public void Replace(string temporary, string target)
            { Replaces++; BeforeReplace?.Invoke(); Physical.Replace(temporary, target); AfterReplace?.Invoke(); }
            public void Move(string temporary, string target)
            { Moves++; BeforeMove?.Invoke(); Physical.Move(temporary, target); AfterMove?.Invoke(); }
        }

        private sealed class FaultStream : Stream
        {
            internal readonly Stream Inner;
            internal Exception ReadError, WriteError, CloseError;
            internal Action BeforeReadCall;
            internal long? ReportedLength;
            internal int? ReportedReadCount;
            internal int MaximumReadRequest;
            internal FaultStream(Stream inner) { Inner = inner; }
            public override bool CanRead => Inner.CanRead;
            public override bool CanSeek => Inner.CanSeek;
            public override bool CanWrite => Inner.CanWrite;
            public override long Length => ReportedLength ?? Inner.Length;
            public override long Position { get => Inner.Position; set => Inner.Position = value; }
            public override int Read(byte[] buffer, int offset, int count)
            {
                MaximumReadRequest = Math.Max(MaximumReadRequest, count);
                BeforeReadCall?.Invoke();
                if (ReadError != null) throw ReadError;
                if (ReportedReadCount.HasValue) return ReportedReadCount.Value;
                return Inner.Read(buffer, offset, count);
            }
            public override void Write(byte[] buffer, int offset, int count)
            { if (WriteError != null) throw WriteError; Inner.Write(buffer, offset, count); }
            public override void Flush() => Inner.Flush();
            public override long Seek(long offset, SeekOrigin origin) => Inner.Seek(offset, origin);
            public override void SetLength(long value) => Inner.SetLength(value);
            protected override void Dispose(bool disposing)
            {
                if (disposing) { Inner.Dispose(); if (CloseError != null) throw CloseError; }
                base.Dispose(disposing);
            }
        }

        private static FlowSuiteCheckpointV2 Shape(string commit = "original-commit", long revision = 400) => new FlowSuiteCheckpointV2 {
            storageFormatVersion = 2, revision = revision, commitId = commit,
            suite = new FlowStepSuiteRun { version = 2, plan = null, acceptanceSnapshot = null, storageCommitId = commit },
            acceptedPlan = new FlowAcceptedPlanCheckpoint {
                canonicalJson = "{\"schema-fixture\":true}", hashFormat = FlowCanonicalJson.Format,
                sha256 = FlowCanonicalJson.Hash("{\"schema-fixture\":true}"),
                sourceJson = "{\r\n \"label\": \"中😀é\"\r\n}", sourceMapJson = "{ \"line\": 1 }",
            }, activeChild = null,
        };
        private static byte[] Bytes(string value) => Utf8.GetBytes(value);
        private static Exception Failure(Action call)
        {
            try { call(); }
            catch (AssertionException) { throw; }
            catch (Exception error) { return error; }
            Assert.Fail("Expected an explicit physical-port failure."); return null;
        }
        private static FlowCheckpointFileWriteException WriteFailure(Action call)
        {
            var error = Failure(call); Assert.That(error, Is.TypeOf<FlowCheckpointFileWriteException>());
            return (FlowCheckpointFileWriteException)error;
        }
        private static void Flags(FlowCheckpointFileWriteException error, bool attempted, bool returned)
        { Assert.That(error.ReplacementAttempted, Is.EqualTo(attempted)); Assert.That(error.ReplacementReturned, Is.EqualTo(returned)); }
        private static void Exact(byte[] actual, byte[] expected) => Assert.That(actual, Is.EqualTo(expected));
        private static string Digest(byte[] bytes)
        {
            using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }
        private static string Pending(string target, string commit) => Path.Combine(Path.GetDirectoryName(target),
            ".upilot-" + Digest(Bytes(Path.GetFullPath(target) + "\n" + commit)) + ".tmp");
        private static void Seed(Context context, bool exists) { if (exists) File.WriteAllBytes(context.Target, Bytes("original physical predecessor")); }

        [Test]
        public async Task InitialCreateUsesOneMoveAndExactReadbackWithoutInventingAnActiveChild()
        {
            await Task.Run(() => InDirectory(context => {
                var io = new SpyIO(); var store = new FlowCheckpointFileStore(context.Target, io);
                var missing = store.Read(Guard); Assert.That(missing.Exists, Is.False); Assert.That(missing.GetBytes(), Is.Null);
                var prepared = store.Prepare(Shape(), Guard); var saved = store.WritePrepared(prepared, missing, Guard);
                Assert.That(io.Moves, Is.EqualTo(1)); Assert.That(io.Replaces, Is.Zero); Assert.That(io.Creates, Is.EqualTo(1));
                Assert.That(saved.Exists, Is.True); Exact(saved.GetBytes(), prepared.GetBytes()); Exact(File.ReadAllBytes(context.Target), prepared.GetBytes());
                Assert.That(saved.Decode().activeChild, Is.Null); Assert.That(saved.Sha256, Is.EqualTo(prepared.Sha256));
                Assert.That(saved.Sha256, Is.EqualTo(Digest(File.ReadAllBytes(context.Target))));
                Assert.That(Directory.GetFiles(context.Root), Is.EqualTo(new[] { context.Target }));
            }));
        }





































































    }
}
