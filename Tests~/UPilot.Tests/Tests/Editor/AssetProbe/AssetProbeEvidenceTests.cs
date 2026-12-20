using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Codingriver.AssetProbe.Editor;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests.AssetProbe
{
    public sealed class AssetProbeEvidenceTests
    {
        [TestCase(true)]
        [TestCase(false)]
        public void FailedGuiReleaseKeepsIsolationAfterOperationEnds(bool writing)
        {
            var resources = new AuditGuiResourceState();
            if (writing) resources.Begin();
            var original = new InvalidOperationException("injected owned cleanup failure");
            int calls = 0;
            LogAssert.Expect(LogType.Exception, new Regex("InvalidOperationException: injected owned cleanup failure"));
            string loggedEvidence = null;
            Application.LogCallback logObserver = (message, stack, type) =>
            {
                if (type == LogType.Exception && message.Contains("injected owned cleanup failure"))
                    loggedEvidence = message + "\n" + stack;
            };
            Application.logMessageReceived += logObserver;
            Exception observed = null;
            try
            {
                resources.Release(() => { calls++; throw original; }, "test-owned-prefab");
            }
            catch (Exception exception) { observed = exception; }
            finally
            {
                resources.End();
                Application.logMessageReceived -= logObserver;
            }
            Assert.That(loggedEvidence, Does.Contain("[AssetProbe] GUI Prefab 释放未验证：test-owned-prefab"),
                "Unity's message retains the root failure; its stack must also retain the operation wrapper context.");
            Assert.That(observed, Is.SameAs(original), "Release must preserve and rethrow the actual failure.");
            Assert.That(resources.Editing, Is.False);
            Assert.That(resources.CleanupUnverified, Is.True);
            Assert.That(resources.HasActiveWork, Is.True, "Ending GUI work must not discard failed resource ownership.");
            Assert.Throws<InvalidOperationException>(() => resources.Begin());
            Assert.That(calls, Is.EqualTo(1), "Observation and refused admission must not replay release.");
        }

        [Test]
        public void ConcurrentIndexInvalidationsRemainDistinctFromOtherWorkerFailures()
        {
            var invalidations = new AggregateException(new DependencyGuidIndexInvalidatedException(),
                new AggregateException(new DependencyGuidIndexInvalidatedException()));
            Assert.That(DependencyGuidIndexInvalidatedException.Contains(invalidations), Is.True);
            Assert.That(DependencyGuidIndexInvalidatedException.IsExpectedInterruption(invalidations), Is.True);
            var mixed = new AggregateException(invalidations, new System.IO.IOException("actual read failure"));
            Assert.That(DependencyGuidIndexInvalidatedException.Contains(mixed), Is.True);
            Assert.That(DependencyGuidIndexInvalidatedException.IsExpectedInterruption(mixed), Is.False,
                "Other failures in the same worker batch must retain their error log.");
        }

        [Test]
        public void VerifiedLoadDoesNotClaimCompletedAudit()
        {
            var report = new AuditScanReport();
            report.RegisterVerifiedLoad("Assets/a.prefab");
            Assert.That(report.LoadVerifiedCount, Is.EqualTo(1));
            Assert.That(report.SuccessCount, Is.Zero);
            Assert.That(report.PendingCount, Is.EqualTo(1));
            Assert.That(report.IsComplete, Is.False);
            report.CompletePendingCandidates();
            Assert.That(report.SuccessCount, Is.EqualTo(1));
            Assert.That(report.PendingCount, Is.Zero);
            Assert.That(report.IsComplete, Is.True);
        }

        [Test]
        public void FailureEvidenceCannotBecomeCompleteWhenRemainingCandidatesFinish()
        {
            var report = new AuditScanReport();
            report.RegisterCandidate("Assets/a.prefab");
            report.RegisterCandidate("Assets/b.prefab");
            Assert.That(report.PendingCount, Is.EqualTo(2));
            report.RegisterLoadFailure("Assets/a.prefab", "load failed");
            report.CompletePendingCandidates();
            Assert.That(report.PendingCount, Is.Zero);
            Assert.That(report.SuccessCount, Is.EqualTo(1));
            Assert.That(report.FailedCount, Is.EqualTo(1));
            Assert.That(report.IsComplete, Is.False);
            Assert.That(report.Clone().IsComplete, Is.False);
        }

        [Test]
        public void CooperativeGraphHandlesDeepChainAndSeparatesCycles()
        {
            var graph = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < 4096; i++) graph[i.ToString()] = new HashSet<string> { (i + 1).ToString() };
            graph["4096"] = new HashSet<string> { "4095" };
            graph["self"] = new HashSet<string> { "self" };
            PrefabDependencyGraphAnalysis result = null;
            int heartbeats = PrefabDependencyGraphAnalyzer.AnalyzeIncrementally(graph, value => result = value).Count();
            Assert.That(heartbeats, Is.GreaterThan(1));
            Assert.That(result.Cycles.Count, Is.EqualTo(2));
            Assert.That(result.Cycles.Any(cycle => cycle.Count == 2 && cycle.Contains("4095") && cycle.Contains("4096")), Is.True);
            Assert.That(result.Cycles.Any(cycle => cycle.Count == 1 && cycle[0] == "self"), Is.True);
            Assert.That(result.Incoming["4095"], Is.EqualTo(2));
        }
    }
}
