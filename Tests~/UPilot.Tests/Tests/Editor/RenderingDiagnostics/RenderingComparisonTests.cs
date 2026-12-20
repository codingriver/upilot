// SPDX-License-Identifier: MIT
using CodingRiver.UPilot.Rendering;
using NUnit.Framework;

namespace CodingRiver.UPilot.Tests
{
    public sealed class RenderingComparisonTests
    {
        [Test] public void UnitsAndEnvironmentMismatchesSuppressAllNumericDeltas()
        {
            var a = Sample("a", "ns", 5); var b = Sample("b", "Count", 10);
            Assert.That(RenderingSampleComparison.Compare(a, b).comparable, Is.False);
            Assert.That(RenderingSampleComparison.Compare(a, b).metrics, Is.Empty);
            b.measurements[0].markers[0].unit = "ns"; b.pipeline = "another-pipeline";
            Assert.That(RenderingSampleComparison.Compare(a, b).mismatches, Does.Contain("pipeline"));
            Assert.That(RenderingSampleComparison.Compare(a, b).metrics, Is.Empty);
        }
        [Test] public void CompatibleComparisonWeightsActualSampleCountsAndKeepsUnits()
        {
            var a = Sample("a", "Count", 5); var b = Sample("b", "Count", 10);
            var result = RenderingSampleComparison.Compare(a, b);
            Assert.That(result.comparable, Is.True); Assert.That(result.metrics.Count, Is.EqualTo(1));
            Assert.That(result.metrics[0].delta, Is.EqualTo(5)); Assert.That(result.metrics[0].unit, Is.EqualTo("Count"));
            Assert.That(result.metrics[0].firstSamples, Is.EqualTo(8));
        }
        [Test] public void CompletedFrameSamplesWithoutMarkerSummariesCannotProduceDeltas()
        {
            var a = Sample("a", "Count", 5); var b = Sample("b", "Count", 10);
            a.measurements[0].markers = System.Array.Empty<RenderingMarkerSummary>();
            b.measurements[0].markers = System.Array.Empty<RenderingMarkerSummary>();
            Assert.That(a.measurements[0].sampleCount, Is.GreaterThan(0));
            var result = RenderingSampleComparison.Compare(a, b);
            Assert.That(result.comparable, Is.False); Assert.That(result.mismatches, Does.Contain("no verified selected-marker summaries"));
            Assert.That(result.metrics, Is.Empty);
        }
        private static RenderingSampleStatus Sample(string id, string unit, double average)
        {
            var sample = new RenderingSampleStatus { requestId = id, terminal = true, status = "completed", cleanup = "verified", pipeline = "Built-in", unityVersion = "6000.3.0f1", platform = "StandaloneWindows64", quality = "test", sourceProject = "isolated", geometry = "triangle", graphicsDevice = "fixture", instanceCount = 10 };
            sample.measurements.Add(new RenderingMeasurement { captureId = id, sampleCount = 8, markers = new[] { new RenderingMarkerSummary { name = "Draw Calls Count", unit = unit, sampleCount = 8, average = average } } });
            return sample;
        }
    }
}
