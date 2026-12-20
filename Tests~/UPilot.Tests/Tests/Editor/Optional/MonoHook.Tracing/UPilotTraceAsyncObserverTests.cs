// SPDX-License-Identifier: MIT
using System;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests
{
    /// <summary>Exercises the production completion/cancellation path without starting native Unity operations.</summary>
    public sealed class UPilotTraceAsyncObserverTests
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
            settings.maxEventsPerSecond = int.MaxValue;
            settings.stackTraceCaptureMode = UPilotStackTraceCaptureMode.Disabled;
            settings.logEventsToConsole = false;
            UPilotTraceRuntime.RefreshSettingsSnapshot();
            UPilotTraceRuntime.ClearPending();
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
        public void CompletionRetainsRequestIdentityAndDoesNotRewriteTheReturnedObservation()
        {
            var source = new CompletionSource();
            var scope = BeginRequest("tests.async.identity", out long started, "owned-request");
            Observe(scope, started, source);

            Assert.That(UPilotTraceAsyncObserver.Count, Is.EqualTo(1));
            Assert.That(Rows(scope.Event.pointId).Single().result, Is.EqualTo("pending"));
            source.Complete();

            var rows = Rows(scope.Event.pointId);
            Assert.That(rows.Length, Is.EqualTo(2));
            Assert.That(rows[0].phase, Is.EqualTo("returned"));
            Assert.That(rows[0].result, Is.EqualTo("pending"));
            Assert.That(rows[1].spanId, Is.EqualTo(scope.Event.spanId));
            Assert.That(rows[1].requestId, Is.EqualTo("owned-request"));
            Assert.That(rows[1].phase, Is.EqualTo("completed"));
            Assert.That(rows[1].result, Is.EqualTo("completed_observed"));
            Assert.That(rows[1].observationSource, Is.EqualTo("asyncCompletion"));
            Assert.That(rows[1].asyncDurationMilliseconds, Is.GreaterThanOrEqualTo(0));
            Assert.That(scope.Event.result, Is.EqualTo("pending"));
            Assert.That(UPilotTraceAsyncObserver.Count, Is.Zero);
            Assert.That(source.HandlerCount, Is.Zero);
        }

        [Test]
        public void ConcurrentSamePathRequestsCompleteInObservedOrderWithTheirOwnSpans()
        {
            const string pointId = "tests.async.same-path";
            var first = BeginRequest(pointId, out long firstStarted);
            var second = BeginRequest(pointId, out long secondStarted);
            var firstSource = new CompletionSource();
            var secondSource = new CompletionSource();
            Observe(first, firstStarted, firstSource);
            Observe(second, secondStarted, secondSource);

            secondSource.Complete();
            firstSource.Complete();

            var completed = CompletedRows(pointId);
            Assert.That(completed.Select(value => value.spanId),
                Is.EqualTo(new[] { second.Event.spanId, first.Event.spanId }));
            Assert.That(completed.Select(value => value.assetPath),
                Is.EqualTo(new[] { "virtual/shared-key", "virtual/shared-key" }));
            Assert.That(UPilotTraceAsyncObserver.Count, Is.Zero);
            Assert.That(firstSource.HandlerCount + secondSource.HandlerCount, Is.Zero);
        }

        [Test]
        public void SynchronousCompletionDuringSubscriptionIsPublishedOnceAndLeavesNoHandler()
        {
            const string pointId = "tests.async.inline";
            var scope = BeginRequest(pointId, out long started);
            var source = new CompletionSource();
            UPilotTraceAsyncObserver.ObserveCompletion(scope, started,
                handler => { source.Subscribe(handler); handler(null); }, source.Unsubscribe);

            Assert.That(CompletedRows(pointId).Length, Is.EqualTo(1));
            Assert.That(UPilotTraceAsyncObserver.Count, Is.Zero);
            Assert.That(source.HandlerCount, Is.Zero);
            source.LastHandler(null);
            Assert.That(CompletedRows(pointId).Length, Is.EqualTo(1));
        }

        [Test]
        public void CancellationInsideSubscriptionCannotLeaveTheSubsequentlyAddedHandlerAttached()
        {
            const string pointId = "tests.async.cancel-during-subscribe";
            var scope = BeginRequest(pointId, out long started);
            var source = new CompletionSource();
            UPilotTraceAsyncObserver.ObserveCompletion(scope, started,
                handler =>
                {
                    UPilotTraceAsyncObserver.Cancel(pointId);
                    source.Subscribe(handler);
                }, source.Unsubscribe);

            Assert.That(UPilotTraceAsyncObserver.Count, Is.Zero);
            Assert.That(source.HandlerCount, Is.Zero);
            source.LastHandler(null);
            Assert.That(CompletedRows(pointId), Is.Empty);
        }

        [Test]
        public void ARepeatedCompletionCallbackCannotPublishTwice()
        {
            const string pointId = "tests.async.duplicate";
            var scope = BeginRequest(pointId, out long started);
            var source = new CompletionSource();
            Observe(scope, started, source);
            var callback = source.LastHandler;

            callback(null);
            callback(null);

            Assert.That(CompletedRows(pointId).Length, Is.EqualTo(1));
            Assert.That(UPilotTraceAsyncObserver.Count, Is.Zero);
            Assert.That(source.HandlerCount, Is.Zero);
        }

        [Test]
        public void CancellingOnePointReleasesOnlyItsHandlersAndIgnoresLateCallbacks()
        {
            var first = BeginRequest("tests.async.cancel-first", out long firstStarted);
            var second = BeginRequest("tests.async.keep-second", out long secondStarted);
            var firstSource = new CompletionSource();
            var secondSource = new CompletionSource();
            Observe(first, firstStarted, firstSource);
            Observe(second, secondStarted, secondSource);

            UPilotTraceAsyncObserver.Cancel(first.Event.pointId);

            Assert.That(UPilotTraceAsyncObserver.Count, Is.EqualTo(1));
            Assert.That(firstSource.HandlerCount, Is.Zero);
            Assert.That(secondSource.HandlerCount, Is.EqualTo(1));
            firstSource.LastHandler(null);
            secondSource.Complete();
            Assert.That(CompletedRows(first.Event.pointId), Is.Empty);
            Assert.That(CompletedRows(second.Event.pointId).Single().spanId, Is.EqualTo(second.Event.spanId));
            Assert.That(UPilotTraceAsyncObserver.Count, Is.Zero);
        }

        [Test]
        public void CancelAllReleasesEverySubscriptionWithoutClaimingCompletion()
        {
            var first = BeginRequest("tests.async.cancel-all-first", out long firstStarted);
            var second = BeginRequest("tests.async.cancel-all-second", out long secondStarted);
            var firstSource = new CompletionSource();
            var secondSource = new CompletionSource();
            Observe(first, firstStarted, firstSource);
            Observe(second, secondStarted, secondSource);

            UPilotTraceAsyncObserver.CancelAll();

            Assert.That(UPilotTraceAsyncObserver.Count, Is.Zero);
            Assert.That(firstSource.HandlerCount + secondSource.HandlerCount, Is.Zero);
            firstSource.LastHandler(null);
            secondSource.LastHandler(null);
            Assert.That(CompletedRows(first.Event.pointId), Is.Empty);
            Assert.That(CompletedRows(second.Event.pointId), Is.Empty);
        }

        [Test]
        public void SubscriptionFailureAfterAttachingReleasesTheHandlerAndDoesNotEscape()
        {
            const string pointId = "tests.async.subscription-failure";
            var scope = BeginRequest(pointId, out long started);
            var source = new CompletionSource();
            LogAssert.Expect(LogType.Exception, new Regex("InvalidOperationException: test-owned subscription failure"));

            Assert.DoesNotThrow(() => UPilotTraceAsyncObserver.ObserveCompletion(scope, started,
                handler =>
                {
                    source.Subscribe(handler);
                    throw new InvalidOperationException("test-owned subscription failure");
                }, source.Unsubscribe));

            Assert.That(UPilotTraceAsyncObserver.Count, Is.Zero);
            Assert.That(source.HandlerCount, Is.Zero);
            source.LastHandler(null);
            Assert.That(CompletedRows(pointId), Is.Empty);
        }

        [Test]
        public void PendingLimitRejectsTheExtraSubscriptionAndReportsDroppedObservation()
        {
            const string pointId = "tests.async.capacity";
            const int capacity = 2048;
            int droppedBefore = UPilotTraceRuntime.PendingDropped;
            var sources = new CompletionSource[capacity + 1];
            for (int index = 0; index < sources.Length; index++)
            {
                var scope = BeginRequest(pointId, out long started);
                sources[index] = new CompletionSource();
                Observe(scope, started, sources[index]);
            }

            Assert.That(UPilotTraceAsyncObserver.Count, Is.EqualTo(capacity));
            Assert.That(sources.Last().SubscribeCalls, Is.Zero);
            Assert.That(UPilotTraceRuntime.PendingDropped, Is.EqualTo(droppedBefore + 1));
            UPilotTraceAsyncObserver.CancelAll();
            Assert.That(sources.All(source => source.HandlerCount == 0), Is.True);
            Assert.That(CompletedRows(pointId), Is.Empty);
        }

        [Test]
        public void CompletionReevaluatesTheFilterInsteadOfReusingTheAcceptedReturnedDecision()
        {
            const string pointId = "tests.async.returned-filter";
            var profile = new UPilotTraceFilterProfile
            {
                Id = "tests.async.returned-only." + Guid.NewGuid().ToString("N"), Name = "Returned only",
            };
            profile.Rules.Add(new UPilotTraceFilterRule
            {
                Effect = UPilotTraceFilterRuleEffect.Include,
                PhasePatterns = "returned",
            });
            var settings = UPilotTracerSettings.instance;
            settings.filterProfiles.Add(profile);
            settings.globalFilterProfileId = profile.Id;
            var scope = BeginRequest(pointId, out long started);
            var source = new CompletionSource();
            Assert.That(scope.Event.filterEvaluated, Is.True, "The returned observation already has an accepted decision.");
            Observe(scope, started, source);

            source.Complete();

            Assert.That(Rows(pointId).Single().phase, Is.EqualTo("returned"));
            Assert.That(CompletedRows(pointId), Is.Empty);
            var statistics = UPilotTraceFilterEngine.GetStatistics(pointId, profile.Id);
            Assert.That(statistics.evaluated, Is.EqualTo(2));
            Assert.That(statistics.accepted, Is.EqualTo(1));
            Assert.That(statistics.rejected, Is.EqualTo(1));
            Assert.That(source.HandlerCount, Is.Zero);
            Assert.That(UPilotTraceAsyncObserver.Count, Is.Zero);
        }

        [Test]
        public void InactiveObservationRejectsSubscriptionAndRechecksActivityBeforePublishingCompletion()
        {
            const string pointId = "tests.async.activity";
            bool active = false;
            var rejected = BeginRequest(pointId, out long rejectedStarted);
            var rejectedSource = new CompletionSource();
            UPilotTraceAsyncObserver.ObserveCompletion(rejected, rejectedStarted,
                rejectedSource.Subscribe, rejectedSource.Unsubscribe, () => active);
            Assert.That(rejectedSource.SubscribeCalls, Is.Zero);
            Assert.That(rejectedSource.HandlerCount, Is.Zero);
            Assert.That(UPilotTraceAsyncObserver.Count, Is.Zero);

            active = true;
            var pending = BeginRequest(pointId, out long pendingStarted);
            var source = new CompletionSource();
            UPilotTraceAsyncObserver.ObserveCompletion(pending, pendingStarted,
                source.Subscribe, source.Unsubscribe, () => active);
            Assert.That(source.SubscribeCalls, Is.EqualTo(1));
            Assert.That(UPilotTraceAsyncObserver.Count, Is.EqualTo(1));

            active = false;
            source.Complete();

            Assert.That(source.HandlerCount, Is.Zero);
            Assert.That(UPilotTraceAsyncObserver.Count, Is.Zero);
            Assert.That(CompletedRows(pointId), Is.Empty);
            source.LastHandler(null);
            Assert.That(CompletedRows(pointId), Is.Empty);
        }

        [Test]
        public void BackgroundCompletionRecordsItsActualThreadAndKeepsTheRequestIdentityAfterDrain()
        {
            const string pointId = "tests.async.background-completion";
            int requestThread = Thread.CurrentThread.ManagedThreadId;
            int completionThread = 0;
            var scope = BeginRequest(pointId, out long started, "background-request");
            var source = new CompletionSource();
            Observe(scope, started, source);

            Task.Run(() =>
            {
                completionThread = Thread.CurrentThread.ManagedThreadId;
                source.Complete();
            }).GetAwaiter().GetResult();

            Assert.That(completionThread, Is.Not.EqualTo(requestThread));
            Assert.That(CompletedRows(pointId), Is.Empty, "A background completion waits for main-thread delivery.");
            UPilotTraceRuntime.DrainQueued();
            var returned = Rows(pointId).Single(value => value.phase == "returned");
            var completed = CompletedRows(pointId).Single();
            Assert.That(returned.threadId, Is.EqualTo(requestThread));
            Assert.That(completed.threadId, Is.EqualTo(completionThread));
            Assert.That(completed.spanId, Is.EqualTo(returned.spanId));
            Assert.That(completed.requestId, Is.EqualTo("background-request"));
            Assert.That(completed.parentSpanId, Is.EqualTo(returned.parentSpanId));
            Assert.That(completed.domainId, Is.EqualTo(returned.domainId));
            Assert.That(completed.result, Is.EqualTo("completed_observed"));
            Assert.That(source.HandlerCount, Is.Zero);
            Assert.That(UPilotTraceAsyncObserver.Count, Is.Zero);
        }

        private static UPilotTraceScope BeginRequest(string pointId, out long started, string requestId = null)
        {
            started = Stopwatch.GetTimestamp();
            var scope = UPilotTraceScope.Begin(pointId, "LoadAsync", "Owner", "api", "virtual/shared-key");
            scope.Event.requestId = requestId;
            scope.Event.result = "pending";
            scope.Complete();
            return scope;
        }

        private static void Observe(UPilotTraceScope scope, long started, CompletionSource source) =>
            UPilotTraceAsyncObserver.ObserveCompletion(scope, started, source.Subscribe, source.Unsubscribe);

        private static UPilotMonoHookEvent[] Rows(string pointId) =>
            UPilotMonoHookTelemetry.Snapshot().Where(value => value.pointId == pointId).ToArray();

        private static UPilotMonoHookEvent[] CompletedRows(string pointId) =>
            Rows(pointId).Where(value => value.phase == "completed").ToArray();

        private sealed class CompletionSource
        {
            private Action<AsyncOperation> _handlers;
            internal Action<AsyncOperation> LastHandler { get; private set; }
            internal int SubscribeCalls { get; private set; }
            internal int HandlerCount => _handlers?.GetInvocationList().Length ?? 0;
            internal void Subscribe(Action<AsyncOperation> handler)
            {
                SubscribeCalls++;
                LastHandler = handler;
                _handlers += handler;
            }
            internal void Unsubscribe(Action<AsyncOperation> handler) => _handlers -= handler;
            internal void Complete() => _handlers?.Invoke(null);
        }
    }
}
