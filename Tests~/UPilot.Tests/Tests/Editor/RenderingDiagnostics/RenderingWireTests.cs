// SPDX-License-Identifier: MIT
using System;
using System.Linq;
using System.Reflection;
using CodingRiver.UPilot.Rendering;
using NUnit.Framework;
using UnityEngine;

namespace CodingRiver.UPilot.Tests
{
    public sealed class RenderingWireTests
    {
        [Test]
        public void FrameEventPagesBindFiltersAndOriginalSnapshot()
        {
            var rows = Enumerable.Range(0, 208).Select(i => new FrameEventRow {
                eventIndex = i, eventType = i < 8 ? "Clear" : "Mesh", eventPath = "UGUI/Overlay" }).ToArray();
            var query = new FrameQuery { eventType = "Mesh", eventPath = "Overlay" };
            var first = Roundtrip(RenderingIntegration.Page(rows, "original", query));
            Assert.That(first.matchedEvents, Is.EqualTo(200));
            Assert.That(first.events[0].eventIndex, Is.EqualTo(8));
            query.offset = first.nextOffset;
            query.expectedSnapshotId = first.snapshotId;
            query.queryKey = first.queryKey;
            var last = RenderingIntegration.Page(rows, "original", query);
            Assert.That(last.events.Last().eventIndex, Is.EqualTo(207));
            Assert.That(last.nextOffset, Is.EqualTo(-1));
            Assert.Throws<ArgumentException>(() => RenderingIntegration.Page(rows, "next", query));
            query.eventPath = "";
            Assert.Throws<ArgumentException>(() => RenderingIntegration.Page(rows, "original", query));
            var unavailable = Roundtrip(new FrameEventDetails { eventIndex = 1 });
            Assert.That(unavailable.detailsAvailable, Is.False);
            Assert.That(unavailable.drawCallCount, Is.EqualTo(-1));
        }

        private static T Roundtrip<T>(T payload)
        {
            string json = JsonUtility.ToJson(new ResultMessage<T> { id = "wire-contract", name = "rendering.test", payload = payload });
            StringAssert.DoesNotContain("\"payload\":{}", json, typeof(T).Name);
            return JsonUtility.FromJson<ResultMessage<T>>(json).payload;
        }
        [Test] public void RouteBoundaryRetainsTheConcreteGenericResultType()
        {
            var route = typeof(RenderingIntegration).GetMethods(BindingFlags.Instance | BindingFlags.NonPublic).Single(x => x.Name == "Register");
            Assert.That(route.IsGenericMethodDefinition, Is.True);
            var handler = route.GetParameters()[2].ParameterType;
            Assert.That(handler.GetGenericTypeDefinition(), Is.EqualTo(typeof(Func<,>)));
            Assert.That(handler.GetGenericArguments()[1].IsGenericParameter, Is.True, "Object-typed route handlers erase JsonUtility response fields.");
        }
        [Test] public void EveryRenderingResponseCategorySurvivesTheRealBridgeEnvelope()
        {
            var catalog = Roundtrip(new RenderingCatalog { enabled = true, reason = "wire-catalog", domainId = "domain" });
            Assert.That(catalog.compiled, Is.True); Assert.That(catalog.enabled, Is.True); Assert.That(catalog.reason, Is.EqualTo("wire-catalog"));
            var status = Roundtrip(new RenderingStatus { requestId = "scan", status = "completed", ownership = new RenderingOwnershipReceipt { target = "source-target", deadlineUtcMs = 123456 } });
            Assert.That(status.requestId, Is.EqualTo("scan")); Assert.That(status.ownership.target, Is.EqualTo("source-target")); Assert.That(status.ownership.deadlineUtcMs, Is.EqualTo(123456));
            var sourcePage = new RenderingPage { requestId = "scan", snapshotId = "snapshot", queryKey = "query" };
            sourcePage.findings.Add(new RenderingFinding { reason = "retained finding", evidenceKind = "fact" });
            var page = Roundtrip(sourcePage); Assert.That(page.snapshotId, Is.EqualTo("snapshot")); Assert.That(page.findings.Single().reason, Is.EqualTo("retained finding"));
            var overlay = Roundtrip(new RenderingOverlayStatus { requestId = "overlay", scanId = "scan", windowWireId = "42", cleanup = "verified" });
            Assert.That(overlay.windowWireId, Is.EqualTo("42")); Assert.That(overlay.cleanup, Is.EqualTo("verified"));
            var sourceSample = new RenderingSampleStatus { requestId = "sample", ownedObjectsReleased = true, remainingOwnedObjects = 0 };
            sourceSample.measurements.Add(new RenderingMeasurement { captureId = "capture", markers = new[] { new RenderingMarkerSummary { name = "Draw Calls Count", unit = "Count", sampleCount = 8, average = 1.25 } } });
            var sample = Roundtrip(sourceSample); Assert.That(sample.ownedObjectsReleased, Is.True); Assert.That(sample.measurements.Single().markers.Single().average, Is.EqualTo(1.25));
            var export = Roundtrip(new RenderingExportStatus { requestId = "export", path = "managed/report.json", sha256 = "hash", workerPending = true });
            Assert.That(export.path, Is.EqualTo("managed/report.json")); Assert.That(export.workerPending, Is.True);
            var sourceComparison = new RenderingComparison { comparable = true }; sourceComparison.metrics.Add(new RenderingMetricDelta { name = "Batches", unit = "Count", delta = -2 });
            var comparison = Roundtrip(sourceComparison); Assert.That(comparison.comparable, Is.True); Assert.That(comparison.metrics.Single().delta, Is.EqualTo(-2));
            var association = Roundtrip(new RenderingEvidenceLink { requestId = "association", snapshotId = "snapshot", captureIds = new[] { "original-capture" } });
            Assert.That(association.captureIds.Single(), Is.EqualTo("original-capture")); Assert.That(association.snapshotId, Is.EqualTo("snapshot"));
        }
    }
}
