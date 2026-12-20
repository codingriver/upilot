// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using UnityEngine;

namespace CodingRiver.UPilot.Tests
{
    public sealed class UPilotTraceSummaryTests
    {
        [Test]
        public void EmptySummaryHasNoCallsAndStatesItsBoundedCoverage()
        {
            var summary = UPilotTraceSummaryBuilder.Build(Array.Empty<UPilotMonoHookEvent>());
            Assert.That(summary.sampleEventCount, Is.Zero);
            Assert.That(summary.rows, Is.Empty);
            Assert.That(summary.maximumEvents, Is.EqualTo(2048));
            Assert.That(summary.maximumRows, Is.EqualTo(20));
            Assert.That(summary.coverageNote, Does.Contain("已消费"));
        }

        [Test]
        public void ReturnAndAsyncCompletionOfOneSpanCountOneCall()
        {
            var returned = Event("s", "LoadAsync", "Assets/a", "r");
            returned.durationMilliseconds = 3;
            var completed = Event("s", "LoadAsync", "Assets/a", "r");
            completed.phase = "completed";
            completed.asyncDurationMilliseconds = 12;
            var summary = UPilotTraceSummaryBuilder.Build(new[] { returned, completed });
            Assert.That(summary.sampleEventCount, Is.EqualTo(2));
            Assert.That(summary.terminalSpanCount, Is.EqualTo(1));
            Assert.That(summary.uniqueRequestCount, Is.EqualTo(1));
            Assert.That(summary.rows.Single().callCount, Is.EqualTo(1));
            Assert.That(summary.rows.Single().totalDurationMilliseconds, Is.EqualTo(3));
            Assert.That(summary.rows.Single().averageDurationMilliseconds, Is.EqualTo(3));
            Assert.That(summary.rows.Single().totalAsyncDurationMilliseconds, Is.EqualTo(12));
        }

        [Test]
        public void ForwardedRequestsShareIdentityWhileRepeatedSamePathRequestsRemainDistinct()
        {
            var callback = Event("callback", "Processor.OnPreprocessAsset", "Assets/a");
            callback.observationSource = "callback";
            var outer = Event("outer", "SaveAndReimport", "Assets/a", "request1");
            outer.parentSpanId = callback.spanId;
            var forwarded = Event("forwarded", "ImportAsset", "Assets/a", "request1");
            forwarded.parentSpanId = outer.spanId;
            forwarded.causality = "forwarded";
            var repeated = Event("repeat", "ImportAsset", "Assets/a", "request2");
            repeated.parentSpanId = callback.spanId;
            var summary = UPilotTraceSummaryBuilder.Build(new[] { forwarded, outer, repeated, callback });
            Assert.That(summary.uniqueRequestCount, Is.EqualTo(2));
            Assert.That(summary.rows.Single(row => row.methodSignature == "ImportAsset").uniqueRequestCount, Is.EqualTo(2));
            Assert.That(summary.rows.Single(row => row.methodSignature == callback.methodSignature).nestedImportRequestCount, Is.EqualTo(2));
        }

        [Test]
        public void SummaryGroupsEachProcessorMethodAcrossPathsWithoutDuplicatingTiming()
        {
            var first = Event("a", "OnImportAsset", "Assets/a");
            first.assetPaths = new[] { "Assets/a", "Assets/b" };
            first.pathsTruncated = true;
            var second = Event("b", "OnImportAsset", "Assets/a");
            second.targetType = "OtherProcessor";
            second.exceptionType = typeof(InvalidOperationException).FullName;
            var third = Event("c", "OnImportAsset", "Assets/b");
            var summary = UPilotTraceSummaryBuilder.Build(new[] { first, second, third });
            Assert.That(summary.totalGroupCount, Is.EqualTo(2));
            var grouped = summary.rows.Single(row => row.targetType == "Processor");
            Assert.That(grouped.callCount, Is.EqualTo(2));
            Assert.That(grouped.assetPath, Is.Empty);
            Assert.That(grouped.assetPaths, Is.EqualTo(new[] { "Assets/a", "Assets/b" }));
            Assert.That(summary.pathsTruncatedEventCount, Is.EqualTo(1));
            Assert.That(summary.rows.Single(row => row.targetType == "OtherProcessor").exceptionCount, Is.EqualTo(1));
        }

        [TestCase("batch")]
        [TestCase("callback")]
        public void BatchArraysDoNotMultiplyCallsOrAssignWholeBatchTimingToEachAsset(string source)
        {
            var value = Event("batch", "PostprocessAllAssets", null);
            value.observationSource = source;
            value.assetPaths = new[] { "Assets/a", "Assets/b", "Assets/c" };
            value.pathCount = 30;
            value.pathsTruncated = true;
            value.durationMilliseconds = 12;
            var summary = UPilotTraceSummaryBuilder.Build(new[] { value });
            var row = summary.rows.Single();
            Assert.That(row.assetPath, Is.Empty);
            Assert.That(row.maxPathCount, Is.EqualTo(30));
            Assert.That(row.callCount, Is.EqualTo(1));
            Assert.That(row.totalDurationMilliseconds, Is.EqualTo(12));
            Assert.That(summary.rows.Sum(item => item.totalDurationMilliseconds), Is.EqualTo(12));
        }

        [Test]
        public void SummaryOnlyReadsLast2048EventsAndReturnsTop20()
        {
            var values = Enumerable.Range(0, 2100).Select(index =>
            {
                var value = Event(index.ToString(), "ImportAsset" + index, "Assets/" + index);
                value.durationMilliseconds = index;
                return value;
            }).ToArray();
            var summary = UPilotTraceSummaryBuilder.Build(values, 7);
            Assert.That(summary.sampleEventCount, Is.EqualTo(2048));
            Assert.That(summary.terminalSpanCount, Is.EqualTo(2048));
            Assert.That(summary.windowTruncated, Is.True);
            Assert.That(summary.droppedCount, Is.EqualTo(7));
            Assert.That(summary.rows.Count, Is.EqualTo(20));
            Assert.That(summary.rows[0].assetPath, Is.EqualTo("Assets/2099"));
            Assert.That(summary.rows.Last().assetPath, Is.EqualTo("Assets/2080"));
        }

        [Test]
        public void IncompleteSpanDoesNotBecomeSuccessfulCallOrRequest()
        {
            var value = Event("pending", "ImportAsset", "Assets/a", "r");
            value.phase = "entered";
            var summary = UPilotTraceSummaryBuilder.Build(new[] { value });
            Assert.That(summary.sampleEventCount, Is.EqualTo(1));
            Assert.That(summary.terminalSpanCount, Is.Zero);
            Assert.That(summary.uniqueRequestCount, Is.Zero);
        }

        [Test]
        public void OfficialFactsAreNotReportedAsCompilerOrCallbackTiming()
        {
            var value = Event("compiler", "assemblyCompilationFinished", null);
            value.observationSource = "event";
            value.phase = "observed";
            value.durationMilliseconds = 800;
            var row = UPilotTraceSummaryBuilder.Build(new[] { value }).rows.Single();
            Assert.That(row.callCount, Is.EqualTo(1));
            Assert.That(row.timedCallCount, Is.Zero);
            Assert.That(row.totalDurationMilliseconds, Is.Zero);
        }

        private static UPilotMonoHookEvent Event(string span, string method, string path, string request = null) =>
            new UPilotMonoHookEvent
            {
                pointId = "tests.summary", spanId = span, methodSignature = method, targetType = "Processor",
                assetPath = path, requestId = request, phase = "returned", observationSource = "api"
            };
    }

    public sealed class UPilotTraceAssetFilterTests
    {
        private UPilotTracerSettings _settings;
        private string _savedSettings;
        private UPilotTraceFilterRule _rule;

        [SetUp]
        public void SetUp()
        {
            _settings = UPilotTracerSettings.instance;
            _savedSettings = JsonUtility.ToJson(_settings);
            _rule = new UPilotTraceFilterRule { Effect = UPilotTraceFilterRuleEffect.Include };
            var profile = new UPilotTraceFilterProfile { Name = "Asset observation tests" };
            profile.Rules.Add(_rule);
            _settings.filterProfiles = new List<UPilotTraceFilterProfile> { profile };
            _settings.globalFilterProfileId = profile.Id;
            _settings.pointFilterOverridesEnabled = false;
        }

        [TearDown]
        public void TearDown()
        {
            // Restore memory only. Tests never write the user's settings file.
            JsonUtility.FromJsonOverwrite(_savedSettings, _settings);
        }

        [Test]
        public void ExplicitPathWithoutUnityObjectIsAnAssetAndNotEditorTemporary()
        {
            var value = new UPilotMonoHookEvent { pointId = "tests.path", assetPath = "Assets/data.csv" };
            _rule.ObjectScope = UPilotTraceObjectScope.Asset;
            Assert.That(UPilotTraceFilterEngine.Evaluate(value, false, out _), Is.True);
            _rule.ObjectScope = UPilotTraceObjectScope.EditorTemporary;
            Assert.That(UPilotTraceFilterEngine.Evaluate(value, false, out _), Is.False);
        }

        [TestCase(0)]
        [TestCase(3)]
        public void EveryPathArrayCanMatchBeyondItsFirstItem(int array)
        {
            var value = new UPilotMonoHookEvent { pointId = "tests.path", assetPath = "Assets/other" };
            var paths = new[] { "Assets/unmatched", "Assets/matching" };
            if (array == 0) value.assetPaths = paths;
            if (array == 1) value.deletedAssetPaths = paths;
            if (array == 2) value.movedAssetPaths = paths;
            if (array == 3) value.oldAssetPaths = paths;
            _rule.ObjectScope = UPilotTraceObjectScope.Asset;
            _rule.AssetPathMatchMode = UPilotTraceStringMatchMode.Equals;
            _rule.AssetPathPattern = "Assets/matching";
            Assert.That(UPilotTraceFilterEngine.Evaluate(value, false, out _), Is.True);
            _rule.AssetPathPattern = "Assets/missing";
            Assert.That(UPilotTraceFilterEngine.Evaluate(value, false, out _), Is.False);
        }

        [Test]
        public void RecordedTargetTypeWinsOverUnityObjectAndComponentTypes()
        {
            var target = new TextAsset("type filtering");
            try
            {
                var value = new UPilotMonoHookEvent
                {
                    pointId = "tests.type", target = target, targetType = typeof(string).FullName,
                    componentType = typeof(TextAsset).FullName
                };
                _rule.TypePatterns = typeof(string).FullName;
                _rule.AssemblyPatterns = typeof(string).Assembly.GetName().Name;
                _rule.NamespacePatterns = typeof(string).Namespace;
                _rule.TargetTypeName = typeof(string).AssemblyQualifiedName;
                _rule.TargetTypeMatchMode = UPilotTraceTypeMatchMode.Exact;
                Assert.That(UPilotTraceFilterEngine.Evaluate(value, false, out _), Is.True);
            }
            finally { UnityEngine.Object.DestroyImmediate(target); }
        }

        [TestCase("PlayMode", UPilotTracePlayMode.PlayMode, true)]
        [TestCase("EditMode", UPilotTracePlayMode.EditMode, true)]
        public void RecordedModeSurvivesWorkerAndDeferredDelivery(string source, UPilotTracePlayMode expected, bool accepted)
        {
            _rule.PlayMode = expected;
            _rule.EventSourcePatterns = source;
            var value = new UPilotMonoHookEvent { pointId = "tests.mode", eventSource = source, processId = 1234, threadId = 42 };
            Assert.That(UPilotTraceFilterEngine.Evaluate(value, false, out _), Is.EqualTo(accepted));
        }

        [Test]
        public void ExtendedContextCopiesPathsAndPreservesLegacyConstructor()
        {
            var paths = new[] { "Assets/a" };
            var context = new UPilotTraceFilterContext("tests.context", null, null, null, null, null, null,
                null, null, null, null, null, false, null, null, "EditMode", 0, "Assets/a", paths);
            paths[0] = "Assets/changed";
            Assert.That(context.AssetPath, Is.EqualTo("Assets/a"));
            Assert.That(context.AssetPaths.Single(), Is.EqualTo("Assets/a"));
            var legacy = new UPilotTraceFilterContext("legacy", null, null, null, null, null, null, null, null, null, null);
            Assert.That(legacy.AssetPaths, Is.Empty);
        }
    }
}
