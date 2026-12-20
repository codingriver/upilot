// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Linq;

namespace CodingRiver.UPilot.Rendering
{
    [Serializable] public sealed class RenderingCompareRequest { public int schemaVersion = 1; public string firstRequestId, secondRequestId; }
    [Serializable] public sealed class RenderingMetricDelta { public string name, unit; public double firstAverage, secondAverage, delta; public long firstSamples, secondSamples; }
    [Serializable] public sealed class RenderingComparison
    {
        public string firstRequestId, secondRequestId, evidenceKind = "measurement";
        public bool comparable;
        public List<string> mismatches = new();
        public List<RenderingMetricDelta> metrics = new();
        public string limitation = "Conditional comparison of aggregate Editor measurements. External project workloads and native recorder observer overhead were not controlled; this is not a per-object GPU or causal speedup claim.";
    }
    public static class RenderingSampleComparison
    {
        public static RenderingComparison Compare(RenderingCompareRequest request)
        {
            if (request == null || request.schemaVersion != 1) throw new ArgumentException("Unsupported comparison schema.");
            return Compare(RenderingSampleService.Status(request.firstRequestId), RenderingSampleService.Status(request.secondRequestId));
        }
        public static RenderingComparison Compare(RenderingSampleStatus first, RenderingSampleStatus second)
        {
            var result = new RenderingComparison { firstRequestId = first.requestId, secondRequestId = second.requestId };
            void Same(string field, object a, object b) { if (!Equals(a, b)) result.mismatches.Add(field); }
            if (!first.terminal || !second.terminal || first.status != "completed" || second.status != "completed" || first.cleanup != "verified" || second.cleanup != "verified") result.mismatches.Add("completed measurements with verified cleanup required");
            Same("Unity", first.unityVersion, second.unityVersion); Same("pipeline", first.pipeline, second.pipeline); Same("platform", first.platform, second.platform);
            Same("quality", first.quality, second.quality); Same("graphicsDevice", first.graphicsDevice, second.graphicsDevice); Same("buildGuid", first.buildGuid, second.buildGuid);
            Same("sourceProject", first.sourceProject, second.sourceProject); Same("geometry", first.geometry, second.geometry); Same("instances", first.instanceCount, second.instanceCount);
            Same("pipeline configuration", first.pipelineConfiguration, second.pipelineConfiguration); Same("colorSpace", first.colorSpace, second.colorSpace);
            Same("warmupFrames", first.warmupFrames, second.warmupFrames); Same("sampleFrames", first.sampleFrames, second.sampleFrames);
            Same("resolution.width", first.width, second.width); Same("resolution.height", first.height, second.height); Same("seed", first.seed, second.seed); Same("rounds", first.measurements.Count, second.measurements.Count);
            var left = first.measurements.SelectMany(x => x.markers ?? Array.Empty<RenderingMarkerSummary>()).GroupBy(x => x.name).ToDictionary(x => x.Key, x => x.ToArray(), StringComparer.Ordinal);
            var right = second.measurements.SelectMany(x => x.markers ?? Array.Empty<RenderingMarkerSummary>()).GroupBy(x => x.name).ToDictionary(x => x.Key, x => x.ToArray(), StringComparer.Ordinal);
            if (left.Count == 0 || right.Count == 0) result.mismatches.Add("no verified selected-marker summaries");
            if (!left.Keys.OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(right.Keys.OrderBy(x => x, StringComparer.Ordinal))) result.mismatches.Add("marker set");
            foreach (string name in left.Keys.Intersect(right.Keys))
            {
                if (left[name].Concat(right[name]).Select(x => x.unit).Distinct().Count() != 1) { result.mismatches.Add("marker unit: " + name); continue; }
                long a = left[name].Sum(x => (long)x.sampleCount), b = right[name].Sum(x => (long)x.sampleCount);
                if (a <= 0 || b <= 0) { result.mismatches.Add("no samples: " + name); continue; }
                double av = left[name].Sum(x => x.average * x.sampleCount) / a, bv = right[name].Sum(x => x.average * x.sampleCount) / b;
                result.metrics.Add(new RenderingMetricDelta { name = name, unit = left[name][0].unit, firstAverage = av, secondAverage = bv, delta = bv - av, firstSamples = a, secondSamples = b });
            }
            result.comparable = result.mismatches.Count == 0;
            if (!result.comparable) result.metrics.Clear(); // never publish a delta for incompatible environments or units
            return result;
        }
    }
}
