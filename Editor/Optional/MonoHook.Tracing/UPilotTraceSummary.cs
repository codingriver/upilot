// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Linq;

namespace CodingRiver.UPilot
{
    [Serializable]
    public sealed class UPilotTraceSummaryRow
    {
        public string pointId;
        public string targetType;
        public string methodSignature;
        public string assetPath;
        public int maxPathCount;
        public string[] assetPaths = Array.Empty<string>();
        public bool summaryPathsTruncated;
        public double averageDurationMilliseconds;
        public int callCount;
        public int timedCallCount;
        public int uniqueRequestCount;
        public int nestedImportRequestCount;
        public int exceptionCount;
        public double totalDurationMilliseconds;
        public double maxDurationMilliseconds;
        public double totalAsyncDurationMilliseconds;
        public double maxAsyncDurationMilliseconds;
    }

    [Serializable]
    public sealed class UPilotTraceSummary
    {
        public int maximumEvents = 2048;
        public int maximumRows = 20;
        public int sampleEventCount;
        public int terminalSpanCount;
        public int uniqueRequestCount;
        public int pathsTruncatedEventCount;
        public int totalGroupCount;
        public int droppedCount;
        public int queuedDroppedCount;
        public int asyncPendingDroppedCount;
        public int observationFailureCount;
        public bool windowTruncated;
        public string coverageNote = "仅统计当前缓存最多 2048 条事件；已消费、丢弃和未捕获的调用不在统计中。耗时包含子调用；批次仅统计一次，不将批次耗时归属到数组中的各条资源。";
        public List<UPilotTraceSummaryRow> rows = new List<UPilotTraceSummaryRow>();
    }

    internal static class UPilotTraceSummaryBuilder
    {
        internal const int MaximumEvents = 2048;
        internal const int MaximumRows = 20;

        private sealed class Call
        {
            internal UPilotMonoHookEvent Event;
            internal double Duration;
            internal double AsyncDuration;
            internal bool Failed;
            internal bool HasTiming;
        }

        private sealed class Group
        {
            internal readonly UPilotTraceSummaryRow Row = new UPilotTraceSummaryRow();
            internal readonly HashSet<string> Paths = new HashSet<string>(StringComparer.Ordinal);
            internal readonly HashSet<string> Requests = new HashSet<string>(StringComparer.Ordinal);
            internal readonly HashSet<string> NestedRequests = new HashSet<string>(StringComparer.Ordinal);
        }

        internal static UPilotTraceSummary Build(IReadOnlyList<UPilotMonoHookEvent> events, int droppedCount = 0, int bufferedCount = -1)
        {
            var summary = new UPilotTraceSummary { droppedCount = droppedCount };
            if (events == null) return summary;
            int start = Math.Max(0, events.Count - MaximumEvents);
            summary.windowTruncated = start > 0 || bufferedCount > MaximumEvents;
            var calls = new List<Call>();
            var bySpan = new Dictionary<string, Call>(StringComparer.Ordinal);
            var requests = new HashSet<string>(StringComparer.Ordinal);
            for (int i = start; i < events.Count; i++)
            {
                var value = events[i];
                if (value == null) continue;
                summary.sampleEventCount++;
                if (value.pathsTruncated) summary.pathsTruncatedEventCount++;
                if (!IsTerminal(value)) continue;
                if (!string.IsNullOrEmpty(value.requestId)) requests.Add(value.requestId);
                Call call;
                if (string.IsNullOrEmpty(value.spanId) || !bySpan.TryGetValue(value.spanId, out call))
                {
                    call = new Call { Event = value };
                    calls.Add(call);
                    if (!string.IsNullOrEmpty(value.spanId)) bySpan[value.spanId] = call;
                }
                call.Duration = Math.Max(call.Duration, value.durationMilliseconds);
                call.AsyncDuration = Math.Max(call.AsyncDuration, value.asyncDurationMilliseconds);
                call.HasTiming |= value.observationSource == "api" || value.observationSource == "callback" ||
                    value.observationSource == "batch" || value.observationSource == "asyncCompletion";
                call.Failed |= !string.IsNullOrEmpty(value.exceptionType) || value.phase == "exception" || value.result == "exception";
            }
            summary.terminalSpanCount = calls.Count;
            summary.uniqueRequestCount = requests.Count;
            var groups = new Dictionary<string, Group>(StringComparer.Ordinal);
            foreach (var call in calls)
            {
                var value = call.Event;
                var group = GetGroup(groups, value, GetSummaryPath(value));
                group.Row.callCount++;
                if (!string.IsNullOrEmpty(value.requestId)) group.Requests.Add(value.requestId);
                if (call.Failed) group.Row.exceptionCount++;
                if (call.HasTiming)
                {
                    group.Row.timedCallCount++;
                    group.Row.totalDurationMilliseconds += call.Duration;
                    group.Row.maxDurationMilliseconds = Math.Max(group.Row.maxDurationMilliseconds, call.Duration);
                    group.Row.totalAsyncDurationMilliseconds += call.AsyncDuration;
                    group.Row.maxAsyncDurationMilliseconds = Math.Max(group.Row.maxAsyncDurationMilliseconds, call.AsyncDuration);
                }
                if (string.IsNullOrEmpty(value.requestId)) continue;
                var ancestor = value;
                var visited = new HashSet<string>(StringComparer.Ordinal);
                while (!string.IsNullOrEmpty(ancestor.parentSpanId) && visited.Add(ancestor.parentSpanId) &&
                    bySpan.TryGetValue(ancestor.parentSpanId, out var parent))
                {
                    ancestor = parent.Event;
                    if (ancestor.observationSource != "callback") continue;
                    GetGroup(groups, ancestor, GetSummaryPath(ancestor)).NestedRequests.Add(value.requestId);
                    break;
                }
            }
            foreach (var group in groups.Values)
            {
                group.Row.averageDurationMilliseconds = group.Row.timedCallCount == 0 ? 0
                    : group.Row.totalDurationMilliseconds / group.Row.timedCallCount;
                group.Row.assetPaths = group.Paths.OrderBy(path => path, StringComparer.Ordinal).ToArray();
                group.Row.uniqueRequestCount = group.Requests.Count;
                group.Row.nestedImportRequestCount = group.NestedRequests.Count;
            }
            summary.totalGroupCount = groups.Count;
            summary.rows = groups.Values.Select(group => group.Row)
                .OrderByDescending(row => row.totalDurationMilliseconds)
                .ThenByDescending(row => row.callCount)
                .ThenBy(row => row.methodSignature, StringComparer.Ordinal)
                .ThenBy(row => row.assetPath, StringComparer.Ordinal)
                .Take(MaximumRows).ToList();
            return summary;
        }

        private static bool IsTerminal(UPilotMonoHookEvent value) =>
            string.IsNullOrEmpty(value.spanId) || value.phase == "returned" || value.phase == "exception" ||
            value.phase == "observed" || value.phase == "completed";

        private static Group GetGroup(Dictionary<string, Group> groups, UPilotMonoHookEvent value, string path)
        {
            string key = (value.pointId ?? value.kind ?? string.Empty) + "\u001f" + value.targetType + "\u001f" +
                value.methodSignature;
            int pathCount = Math.Max(value.pathCount, GetPaths(value).Length);
            if (groups.TryGetValue(key, out var group))
            {
                group.Row.maxPathCount = Math.Max(group.Row.maxPathCount, pathCount);
                if (group.Row.assetPath != path) group.Row.assetPath = string.Empty;
                AddGroupPaths(group, value);
                return group;
            }
            group = new Group();
            group.Row.pointId = value.pointId ?? value.kind ?? string.Empty;
            group.Row.targetType = value.targetType ?? string.Empty;
            group.Row.methodSignature = value.methodSignature ?? string.Empty;
            group.Row.assetPath = path ?? string.Empty;
            group.Row.maxPathCount = pathCount;
            AddGroupPaths(group, value);
            groups.Add(key, group);
            return group;
        }

        private static void AddGroupPaths(Group group, UPilotMonoHookEvent value)
        {
            foreach (string path in GetPaths(value))
            {
                if (group.Paths.Contains(path)) continue;
                if (group.Paths.Count < 20) group.Paths.Add(path);
                else group.Row.summaryPathsTruncated = true;
            }
            group.Row.summaryPathsTruncated |= value.pathsTruncated;
        }

        // Array entries describe a whole observation. Only an explicit single assetPath
        // attributes its timing to that resource; batch timing always remains aggregate.
        private static string GetSummaryPath(UPilotMonoHookEvent value) =>
            value.observationSource == "batch" ? string.Empty : value.assetPath ?? string.Empty;

        internal static string[] GetPaths(UPilotMonoHookEvent value)
        {
            if (string.IsNullOrEmpty(value.assetPath) && (value.assetPaths == null || value.assetPaths.Length == 0) &&
                (value.deletedAssetPaths == null || value.deletedAssetPaths.Length == 0) &&
                (value.movedAssetPaths == null || value.movedAssetPaths.Length == 0) &&
                (value.oldAssetPaths == null || value.oldAssetPaths.Length == 0)) return Array.Empty<string>();
            var paths = new HashSet<string>(StringComparer.Ordinal);
            if (!string.IsNullOrEmpty(value.assetPath)) paths.Add(value.assetPath);
            AddPaths(paths, value.assetPaths);
            AddPaths(paths, value.deletedAssetPaths);
            AddPaths(paths, value.movedAssetPaths);
            AddPaths(paths, value.oldAssetPaths);
            return paths.ToArray();
        }

        private static void AddPaths(HashSet<string> paths, string[] values)
        {
            if (values == null) return;
            foreach (string path in values)
                if (!string.IsNullOrEmpty(path)) paths.Add(path);
        }
    }
}
