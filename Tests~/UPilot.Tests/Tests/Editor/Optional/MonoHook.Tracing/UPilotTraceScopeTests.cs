// SPDX-License-Identifier: MIT
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEditor;

namespace CodingRiver.UPilot.Tests
{
    public sealed class UPilotTraceScopeTests
    {
        private string _settings;
        [SetUp]
        public void SetUp()
        {
            var settings = UPilotTracerSettings.instance;
            _settings = EditorJsonUtility.ToJson(settings);
            settings.globalFilterProfileId = UPilotTraceFilterProfileIds.None;
            settings.pointFilterOverridesEnabled = false;
            settings.enableIngressBudget = false;
            settings.enablePerObjectRateLimit = false;
            settings.suppressDuplicateEvents = false;
            settings.maxEventsPerSecond = 100000;
            settings.stackTraceCaptureMode = UPilotStackTraceCaptureMode.Disabled;
            settings.logEventsToConsole = false;
            UPilotTraceRuntime.RefreshSettingsSnapshot();
            UPilotMonoHookTelemetry.Clear();
        }

        [TearDown]
        public void TearDown()
        {
            UPilotTraceRuntime.ClearPending();
            EditorJsonUtility.FromJsonOverwrite(_settings, UPilotTracerSettings.instance);
            UPilotTraceRuntime.RefreshSettingsSnapshot();
            UPilotMonoHookTelemetry.Clear();
        }

        [Test]
        public void OfficialEventDoesNotDestroyAmbientCallbackOrInventParentage()
        {
            var callback = UPilotTraceScope.Begin("tests.callback", "Processor.OnImport", "Processor", "callback");
            var observed = UPilotTraceScope.Begin("tests.event", "SceneManager.sceneLoaded", "SceneManager", "event");
            Assert.That(observed.Parent, Is.Null);
            observed.Event.result = "observed";
            observed.Complete();
            Assert.That(UPilotTraceScope.Current, Is.SameAs(callback));
            var request = UPilotTraceScope.Begin("tests.request", "ImportAsset", "AssetDatabase", "api", "Assets/A", true);
            Assert.That(request.Event.parentSpanId, Is.EqualTo(callback.Event.spanId));
            request.Complete();
            callback.Complete();
            Assert.That(UPilotTraceScope.Current, Is.Null);
        }

        [Test]
        public void CompletionIsIdempotentAndPreservesExplicitResultAndExceptionIdentity()
        {
            var scope = UPilotTraceScope.Begin("tests.result", "Method", "Owner", "api");
            scope.Event.result = "Cancelled";
            scope.Complete();
            scope.Complete();
            var rows = UPilotMonoHookTelemetry.Snapshot().Where(value => value.pointId == "tests.result").ToArray();
            Assert.That(rows.Length, Is.EqualTo(1));
            Assert.That(rows[0].result, Is.EqualTo("Cancelled"));
            Assert.That(rows[0].durationMilliseconds, Is.GreaterThanOrEqualTo(0));
            Assert.That(rows[0].processId, Is.GreaterThan(0));
            Assert.That(rows[0].domainId, Is.Not.Empty);
            var error = new InvalidOperationException("owned business failure");
            var failure = UPilotTraceScope.Begin("tests.error", "Throw", "Owner", "callback");
            failure.Complete(null, error);
            Assert.That(failure.Event.exceptionType, Is.EqualTo(error.GetType().FullName));
            Assert.That(failure.Event.exceptionMessage, Is.EqualTo(error.Message));
        }

        [Test]
        public void CompletedTimingDoesNotIncludeExitMetadataWork()
        {
            var scope = UPilotTraceScope.Begin("tests.timing", "Method", "Owner", "api");
            scope.StopTiming();
            double actualCallTime = scope.Event.durationMilliseconds;
            // Metadata may be populated after the original call; completion must
            // retain the already observed interval rather than restart the timer.
            scope.Event.afterValue = new string('x', 4096);
            scope.Complete();
            Assert.That(scope.Event.durationMilliseconds, Is.EqualTo(actualCallTime));
        }

        [Test]
        public void BatchPathBudgetRetainsOriginalCountAndReportsTruncation()
        {
            var scope = UPilotTraceScope.Begin("tests.batch", "Batch", "Owner", "batch");
            scope.Event.assetPaths = Enumerable.Range(0, 300).Select(index => "Assets/" + index).ToArray();
            scope.Event.deletedAssetPaths = new[] { "Assets/Deleted" };
            scope.Complete();
            Assert.That(scope.Event.assetPaths.Length, Is.EqualTo(256));
            Assert.That(scope.Event.deletedAssetPaths, Is.Empty);
            Assert.That(scope.Event.pathCount, Is.EqualTo(301));
            Assert.That(scope.Event.pathsTruncated, Is.True);
            Assert.That(scope.Event.batchId, Is.EqualTo(scope.Event.spanId));
        }

        [Test]
        public void BackgroundProducerKeepsOriginIdentityUntilMainThreadDrain()
        {
            int producer = 0;
            Task.Run(() =>
            {
                producer = System.Threading.Thread.CurrentThread.ManagedThreadId;
                var scope = UPilotTraceScope.Begin("tests.background", "Method", "Owner", "api");
                scope.Complete();
            }).GetAwaiter().GetResult();
            Assert.That(UPilotMonoHookTelemetry.Snapshot().Any(value => value.pointId == "tests.background"), Is.False);
            UPilotTraceRuntime.DrainQueued();
            var row = UPilotMonoHookTelemetry.Snapshot().Single(value => value.pointId == "tests.background");
            Assert.That(row.threadId, Is.EqualTo(producer));
            Assert.That(row.parentSpanId, Is.Null.Or.Empty);
            Assert.That(row.stackTrace, Is.Null.Or.Empty, "Must not capture the drain thread's stack.");
        }

        [Test]
        public void WorkerReaderRetainsPartialUtf8LineAndDoesNotReplayCompleteRecords()
        {
            using (var stream = new MemoryStream())
            {
                var bytes = Encoding.UTF8.GetBytes("完整一行\n未完成");
                stream.Write(bytes, 0, bytes.Length);
                var cursor = new UPilotTraceWorkerTransport.ReadCursor();
                int budget = 1024 * 1024;
                var first = UPilotTraceWorkerTransport.ReadCompleteLines(stream, cursor, 10, ref budget, out int oversized);
                Assert.That(first, Is.EqualTo(new[] { "完整一行" }));
                Assert.That(oversized, Is.Zero);
                Assert.That(cursor.Offset, Is.EqualTo(stream.Length));
                stream.Position = stream.Length;
                stream.WriteByte((byte)'\n');
                var second = UPilotTraceWorkerTransport.ReadCompleteLines(stream, cursor, 10, ref budget, out oversized);
                Assert.That(second, Is.EqualTo(new[] { "未完成" }));
                Assert.That(UPilotTraceWorkerTransport.ReadCompleteLines(stream, cursor, 10, ref budget, out oversized), Is.Empty);
            }
        }

        [Test]
        public void WorkerReaderSkipsOversizedRecordAtNewlineAndReportsLoss()
        {
            using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(new string('x', 256 * 1024 + 1) + "\n{}\n")))
            {
                var cursor = new UPilotTraceWorkerTransport.ReadCursor();
                int budget = 1024 * 1024;
                var lines = UPilotTraceWorkerTransport.ReadCompleteLines(stream, cursor, 10, ref budget, out int oversized);
                Assert.That(oversized, Is.EqualTo(1));
                Assert.That(lines, Is.EqualTo(new[] { "{}" }));
                Assert.That(cursor.Offset, Is.EqualTo(stream.Length));
            }
        }
        [Test]
        public void WorkerReaderKeepsPartialCursorAcrossBoundedPumps()
        {
            using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(new string('x', 100) + "\n{}\n")))
            {
                var cursor = new UPilotTraceWorkerTransport.ReadCursor();
                int budget = 20;
                Assert.That(UPilotTraceWorkerTransport.ReadCompleteLines(stream, cursor, 10, ref budget, out _), Is.Empty);
                Assert.That(cursor.Offset, Is.EqualTo(20));
                Assert.That(budget, Is.Zero);
                budget = 200;
                var lines = UPilotTraceWorkerTransport.ReadCompleteLines(stream, cursor, 10, ref budget, out _);
                Assert.That(lines, Is.EqualTo(new[] { new string('x', 100), "{}" }));
                long end = cursor.Offset;
                budget = 20;
                Assert.That(UPilotTraceWorkerTransport.ReadCompleteLines(stream, cursor, 10, ref budget, out _), Is.Empty);
                Assert.That(cursor.Offset, Is.EqualTo(end));
            }
        }

        [Test]
        public void BackgroundStacksHonorSamplingAndFrameLimit()
        {
            UPilotTraceRuntime.SetStackPoints(new[] { "tests.sampled" }, 2, 2);
            Task.Run(() =>
            {
                for (int i = 0; i < 3; i++)
                    UPilotTraceScope.Begin("tests.sampled", "Method", "Owner", "api").Complete();
            }).GetAwaiter().GetResult();
            UPilotTraceRuntime.DrainQueued();
            var rows = UPilotMonoHookTelemetry.Snapshot().Where(value => value.pointId == "tests.sampled").ToArray();
            Assert.That(rows.Length, Is.EqualTo(3));
            Assert.That(rows[0].stackTrace.Split('\n').Length, Is.LessThanOrEqualTo(2));
            Assert.That(rows[1].stackTrace, Is.Null.Or.Empty);
            Assert.That(rows[2].stackTrace, Is.Not.Empty);
        }

    }
}
