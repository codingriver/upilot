// SPDX-License-Identifier: MIT
using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Linq;
using NUnit.Framework;
using CodingRiver.UPilot.MemoryExplorer;

namespace CodingRiver.UPilot.Tests.MemoryExplorer
{
    public sealed class MemoryExplorerTests
    {
        [Test]
        public async Task ImportWorkerDeliversOriginalFailureOnceWithoutStepPolling()
        {
            Assert.That(MemoryPluginRuntime.Busy, Is.False);
            bool enabled = MemoryPluginRuntime.Enabled;
            string id = Guid.NewGuid().ToString("D");
            var delivered = new System.Collections.Generic.List<Exception>();
            var failures = new PackageOperationFailures((error, context) => delivered.Add(error));
            bool started = false;
            try
            {
                MemoryPluginRuntime.SetEnabled(true);
                MemoryPluginRuntime.Start(new MemoryRequest { kind = "import", requestId = id,
                    path = Path.Combine(Path.GetTempPath(), "missing-" + id + ".snap") }, id, () => { }, failures);
                started = true;
                var clock = System.Diagnostics.Stopwatch.StartNew();
                while (MemoryPluginRuntime.Status(id).workerPending && clock.Elapsed < TimeSpan.FromSeconds(10))
                    await Task.Delay(20);
                var status = MemoryPluginRuntime.Status(id);
                Assert.That(status.terminal && !status.workerPending, Is.True);
                Assert.That(status.status, Is.EqualTo("failed"));
                Assert.That(status.cleanup, Is.EqualTo("verified"));
                Assert.That(failures.Original, Is.InstanceOf<InvalidDataException>());
                Assert.That(failures.Original.StackTrace, Does.Contain("Execute"));
                Assert.That(delivered, Is.EqualTo(new[] { failures.Original }));
            }
            finally
            {
                if (started && MemoryPluginRuntime.Status(id).workerPending) MemoryPluginRuntime.Cancel(id, id);
                MemoryPluginRuntime.SetEnabled(enabled);
            }
        }

        private sealed class CaptureCallbackProbe : IMemoryCaptureBackend
        {
            internal string TaskId;
            internal Action<Exception, bool> Reporter;
            internal readonly TaskCompletionSource<string> Completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            private CancellationTokenRegistration _cancellation;
            public string Name => "callback-probe";
            public bool CanImport => false;
            public bool CapturePending { get; private set; }
            public Task<string> Capture(string taskId, string path, string target, MemoryWorkBudget budget, CancellationToken token)
            {
                TaskId = taskId;
                Reporter = MemoryPluginRuntime.CaptureFailureReporter(taskId);
                CapturePending = true;
                _cancellation = token.Register(() => Completion.TrySetCanceled());
                return Completion.Task;
            }
            public void CompleteWith(Exception error)
            {
                CapturePending = false;
                _cancellation.Dispose();
                MemoryPluginRuntime.CaptureFinished(TaskId, false);
                Reporter(error, Completion.TrySetException(error));
            }
            public PackedMemorySnapshot Import(string path, MemoryWorkBudget budget, long limit) => throw new NotSupportedException();
        }

        [TestCase(false), TestCase(true)]
        public async Task NativeFailureKeepsOneFrozenReportEvenAfterWorkerCancellation(bool cancelFirst)
        {
            Assert.That(MemoryPluginRuntime.Busy, Is.False);
            var previous = MemoryPluginRuntime.Backend;
            bool enabled = MemoryPluginRuntime.Enabled;
            var probe = new CaptureCallbackProbe();
            var reports = new System.Collections.Generic.List<Exception>();
            var failures = new PackageOperationFailures((error, operation) => reports.Add(error));
            string id = Guid.NewGuid().ToString("D");
            var marker = new IOException("native callback " + id);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            async Task WaitFor(Func<bool> condition)
            {
                while (!condition() && clock.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(20);
                Assert.That(condition(), Is.True);
            }
            try
            {
                MemoryPluginRuntime.SetEnabled(true); MemoryPluginRuntime.Backend = probe;
                MemoryPluginRuntime.Start(new MemoryRequest { kind = "capture", requestId = id }, id, () => { }, failures);
                await WaitFor(() => probe.CapturePending);
                if (cancelFirst)
                {
                    MemoryPluginRuntime.Cancel(id, id);
                    await WaitFor(() => !MemoryPluginRuntime.Status(id).workerPending);
                }
                probe.CompleteWith(marker);
                await WaitFor(() => !MemoryPluginRuntime.Status(id).workerPending);
                Assert.That(reports, Is.EqualTo(new[] { marker }));
                Assert.That(failures.Original, Is.SameAs(marker));
                var status = MemoryPluginRuntime.Status(id);
                Assert.That(status.status, Is.EqualTo(cancelFirst ? "cancelled" : "failed"));
                Assert.That(status.cleanup, Is.EqualTo("verified"));
            }
            finally
            {
                if (probe.CapturePending) probe.CompleteWith(marker);
                MemoryPluginRuntime.Backend = previous; MemoryPluginRuntime.SetEnabled(enabled);
                string directory = Path.Combine(Path.GetTempPath(), "UPilot-Memory", id);
                if (Directory.Exists(directory)) Directory.Delete(directory);
            }
        }

        [Test]
        public void ObjectKeysDoNotAliasKindsAtFormerShiftBoundary()
        {
            var a = new MemoryObjectKey(1, 262144);
            var b = new MemoryObjectKey(2, 0);
            Assert.That(a, Is.Not.EqualTo(b));
            var map = new System.Collections.Generic.Dictionary<MemoryObjectKey, string> { [a] = "a", [b] = "b" };
            Assert.That(map.Count, Is.EqualTo(2));
            Assert.That(new MemoryObjectKey(3, int.MaxValue), Is.Not.EqualTo(new MemoryObjectKey(4, int.MaxValue)));
        }

        [TestCase(-1)] [TestCase(4000001)]
        public void InvalidLegacyCountsAreRejectedBeforeAllocation(int count)
        {
            using (var stream = new MemoryStream())
            {
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, true)) writer.Write(count);
                stream.Position = 0;
                using (var reader = new BoundedSnapshotReader(stream, new MemoryWorkBudget(60, CancellationToken.None)))
                    Assert.Throws<InvalidDataException>(() => reader.Count(192));
            }
        }

        [Test]
        public void TruncatedStringFailsInsteadOfReturningPartialContent()
        {
            using (var stream = new MemoryStream(new byte[] { 5, (byte)'a' }))
            using (var reader = new BoundedSnapshotReader(stream, new MemoryWorkBudget(60, CancellationToken.None)))
                Assert.Throws<InvalidDataException>(() => reader.ReadString());
        }

        [Test]
        public void FutureTableVersionAndMemoryLimitAreExplicitFailures()
        {
            using (var stream = new MemoryStream(BitConverter.GetBytes(99)))
            using (var reader = new BoundedSnapshotReader(stream, new MemoryWorkBudget(60, CancellationToken.None), 32))
            {
                Assert.Throws<InvalidDataException>(() => reader.Version(2));
                Assert.Throws<InvalidDataException>(() => reader.Reserve(33));
            }
        }

        [TestCase(100, 140, 2, 2)] [TestCase(100, 100, 2, 3)] [TestCase(140, 100, 2, 2)]
        public void ComparisonRetainsSingleMetricChangesAndSignedDecrease(long aSize, long bSize, int aCount, int bCount)
        {
            var a = Snapshot(aSize, aCount, "A"); var b = Snapshot(bSize, bCount, "A");
            var rows = MemoryQueries.Compare(a, b, new MemoryWorkBudget(60, CancellationToken.None));
            Assert.That(rows.Count, Is.EqualTo(1));
            Assert.That(rows[0].size, Is.EqualTo((bSize - aSize).ToString()));
            Assert.That(rows[0].count, Is.EqualTo((bCount - aCount).ToString()));
        }

        [Test]
        public void SameTypeNameInDifferentAssembliesIsNotMerged()
        {
            var rows = MemoryQueries.Compare(Snapshot(100, 1, "A"), Snapshot(100, 1, "B"), new MemoryWorkBudget(60, CancellationToken.None));
            Assert.That(rows.Count, Is.EqualTo(2));
        }

        [Test]
        public void AtomicExportTruncatesOldContentAndCancellationPreservesTarget()
        {
            string directory = Path.Combine(Path.GetTempPath(), "upilot-memory-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory); string path = Path.Combine(directory, "result.csv");
            try
            {
                File.WriteAllText(path, "old content that is much longer");
                MemoryFileIO.Publish(path, s => s.WriteByte(65), new MemoryWorkBudget(60, CancellationToken.None));
                Assert.That(File.ReadAllBytes(path), Is.EqualTo(new byte[] { 65 }));
                using (var cancellation = new CancellationTokenSource())
                {
                    var budget = new MemoryWorkBudget(60, cancellation.Token);
                    Assert.Throws<OperationCanceledException>(() => MemoryFileIO.Publish(path, s => { s.WriteByte(66); cancellation.Cancel(); }, budget));
                }
                Assert.That(File.ReadAllBytes(path), Is.EqualTo(new byte[] { 65 }));
                Assert.That(Directory.GetFiles(directory).Length, Is.EqualTo(1));
            }
            finally { Directory.Delete(directory, true); }
        }

        [Test]
        public void HexRangesCannotOverflowOrCrossSavedSection()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new ArraySegment64<byte>(new byte[8], ulong.MaxValue, 2));
            Assert.Throws<ArgumentOutOfRangeException>(() => new ArraySegment64<byte>(new byte[8], 7, 2));
        }

        [Test]
        public void ChunkedFormatRoundTrips64BitSizesAndRejectsCorruption()
        {
            string directory = Path.Combine(Path.GetTempPath(), "upilot-memory-format-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory); string path = Path.Combine(directory, "snapshot.upmem");
            try
            {
                var snapshot = new PackedMemorySnapshot {
                    nativeTypes = new[] { new PackedNativeType { name = "Texture" } },
                    nativeObjects = new[] { new PackedNativeUnityEngineObject { name = "large", size = (long)int.MaxValue + 99, nativeTypesArrayIndex = 0, nativeObjectAddress = long.MinValue } },
                    managedHeapSections = new[] { new PackedMemorySection { startAddress = 0x1000, bytes = new byte[] { 1, 2, 3, 4 } } },
                    virtualMachineInformation = new PackedVirtualMachineInformation { pointerSize = 8, objectHeaderSize = 16, arrayHeaderSize = 32 }
                };
                var budget = new MemoryWorkBudget(60, CancellationToken.None);
                CanonicalSnapshotFile.Write(path, snapshot, "fixture-source", 1234, budget);
                var restored = CanonicalSnapshotFile.Read(path, budget, 1024 * 1024);
                Assert.That(restored.nativeObjects[0].size, Is.EqualTo((long)int.MaxValue + 99));
                Assert.That(restored.nativeObjects[0].nativeObjectAddress, Is.EqualTo(long.MinValue));
                Assert.That(restored.managedHeapSections[0].bytes, Is.EqualTo(new byte[] { 1, 2, 3, 4 }));
                Assert.That(restored.SourceHash, Is.EqualTo("fixture-source"));
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite)) { stream.Position = 21; int value = stream.ReadByte(); stream.Position = 21; stream.WriteByte((byte)(value ^ 1)); }
                Assert.Throws<InvalidDataException>(() => CanonicalSnapshotFile.Read(path, budget, 1024 * 1024));
            }
            finally { Directory.Delete(directory, true); }
        }

        private static PackedMemorySnapshot Snapshot(long size, int count, string assembly)
        {
            return new PackedMemorySnapshot { managedTypes = new[] { new PackedManagedType { name = "Example.Type", assembly = assembly, totalObjectSize = size, totalObjectCount = count } } };
        }

        [Test]
        public void ComparisonIncludesWholeHeapAndHandleMetrics()
        {
            var a = new PackedMemorySnapshot();
            var b = new PackedMemorySnapshot { gcHandles = new PackedGCHandle[3], managedHeapSections = new[] { new PackedMemorySection { bytes = new byte[8] } } };
            var rows = MemoryQueries.Compare(a, b, new MemoryWorkBudget(60, CancellationToken.None));
            Assert.That(rows.Select(r => r.key), Does.Contain("summary:heapBytes").And.Contain("summary:heapSections").And.Contain("summary:gcHandles"));
        }

        [Test]
        public void PureValueDuplicatesRecheckBytesAndExcludeReferenceObjects()
        {
            var data = new byte[96]; data[16] = data[48] = 42;
            var snapshot = new PackedMemorySnapshot {
                virtualMachineInformation = new PackedVirtualMachineInformation { pointerSize = 8, objectHeaderSize = 16, arrayHeaderSize = 32 },
                managedHeapSections = new[] { new PackedMemorySection { startAddress = 4096, bytes = data } },
                managedTypes = new[] { new PackedManagedType { name = "System.Int32", assembly = "Core", isValueType = true, size = 4 }, new PackedManagedType { name = "Reference", assembly = "Core" } },
                managedObjects = new[] { new PackedManagedObject { address = 4096, managedTypesArrayIndex = 0, size = 20 }, new PackedManagedObject { address = 4128, managedTypesArrayIndex = 0, size = 20 }, new PackedManagedObject { address = 4160, managedTypesArrayIndex = 1, size = 20 } }
            };
            var rows = MemoryQueries.Duplicates(snapshot, "managed", new MemoryWorkBudget(60, CancellationToken.None));
            Assert.That(rows.Single(r => r.key != "coverage").count, Is.EqualTo("2"));
            Assert.That(rows.Single(r => r.key == "coverage").evidence, Does.Contain("reference-containing/unknown layout=1"));
            data[48] = 43;
            Assert.That(MemoryQueries.Duplicates(snapshot, "managed", new MemoryWorkBudget(60, CancellationToken.None)).Count(r => r.key != "coverage"), Is.Zero);
        }

        [Test]
        public async Task CanonicalSectionsRemainLazyAndCheckTheOriginalChunkOnCacheMiss()
        {
            string directory = Path.Combine(Path.GetTempPath(), "upilot-memory-lazy-" + Guid.NewGuid().ToString("N"));
            string path = Path.Combine(directory, "snapshot.upmem"); Directory.CreateDirectory(directory);
            var budget = new MemoryWorkBudget(60, CancellationToken.None);
            try
            {
                var snapshot = new PackedMemorySnapshot { virtualMachineInformation = new PackedVirtualMachineInformation { pointerSize = 8, objectHeaderSize = 16, arrayHeaderSize = 32 },
                    managedHeapSections = new[] { new PackedMemorySection { startAddress = 4096, bytes = new byte[] { 10, 20, 30 } } } };
                await Task.Run(() => CanonicalSnapshotFile.Write(path, snapshot, "source", 3, budget));
                var loaded = await Task.Run(() => CanonicalSnapshotFile.Read(path, budget, 1024 * 1024, true));
                Assert.That(loaded.managedHeapSections[0].source, Is.Not.Null);
                Assert.That(loaded.managedHeapSections[0].size, Is.EqualTo(3));
                var bytes = await Task.Run(() => loaded.managedHeapSections[0].bytes);
                Assert.That(bytes, Is.EqualTo(new byte[] { 10, 20, 30 }));
                var source = loaded.managedHeapSections[0].source; source.Cache.Clear();
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Write)) { stream.Position = source.PayloadOffset; stream.WriteByte(99); }
                InvalidDataException failure = null;
                try { await Task.Run(() => loaded.managedHeapSections[0].bytes); }
                catch (InvalidDataException error) { failure = error; }
                Assert.That(failure, Is.Not.Null, "A cache miss must verify the saved original chunk hash.");
            }
            catch (OperationCanceledException) { Assert.Fail("Unexpected cancellation in lazy-section regression."); }
            finally { Directory.Delete(directory, true); }
        }
    }
}
