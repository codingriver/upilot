using System;
using System.Collections.Generic;
using System.Linq;

namespace CodingRiver.UPilot.Flow
{
    [Serializable] public sealed class FlowProgressCounts
    {
        public int total, finished, succeeded, warnings, failed, skipped, canceled;
    }

    [Serializable] public sealed class FlowStepProgressSnapshot
    {
        public bool available, variable, totalKnown;
        public int definitions, generated, total, finished, failed, skipped, canceled;
    }

    // Pure presentation of original records. No execution, persistence or lifecycle decisions.
    internal static class FlowProgressProjection
    {
        internal static bool IsTerminal(string status) => status == "Succeeded" || status == "SucceededWithWarnings"
            || status == "Failed" || status == "TimedOut" || status == "Aborted" || status == "Skipped" || status == "Canceled";
        internal static bool IsFailed(string status) => status == "Failed" || status == "TimedOut" || status == "Aborted";
        private static FlowProgressCounts Count(IEnumerable<(string Status, bool Finished)> rows)
        {
            var result = new FlowProgressCounts();
            foreach (var row in rows)
            {
                result.total++;
                if (!row.Finished) continue;
                result.finished++;
                if (row.Status == "Succeeded" || row.Status == "SucceededWithWarnings") result.succeeded++;
                if (row.Status == "SucceededWithWarnings") result.warnings++;
                if (IsFailed(row.Status)) result.failed++;
                if (row.Status == "Skipped") result.skipped++;
                if (row.Status == "Canceled") result.canceled++;
            }
            return result;
        }
        internal static FlowProgressCounts Batch(FlowSourceBatchCheckpoint batch) => Count(
            (batch?.items ?? Array.Empty<FlowSourceBatchItem>()).Select(row => (row?.status ?? "", IsTerminal(row?.status))));
        internal static FlowProgressCounts Cases(IEnumerable<FlowStepSuiteCaseResult> rows, bool suiteTerminal = false) => Count(
            (rows ?? Array.Empty<FlowStepSuiteCaseResult>()).Select(row => {
                bool skipped = suiteTerminal && row?.status == "NotRun";
                return (skipped ? "Skipped" : row?.status ?? "", skipped || row?.finishedAtUtcMs > 0 || row?.status == "Skipped");
            }));
        internal static IEnumerable<FlowNode> Nodes(FlowNode node)
        {
            if (node == null) yield break;
            yield return node;
            IEnumerable<FlowNode> children = node is FlowSequence sequence ? sequence.Children
                : node is FlowIf condition ? new[] { condition.Then, condition.Else }
                : node is FlowBoundedLoop loop ? new[] { loop.Probe, loop.Body } : Array.Empty<FlowNode>();
            foreach (var child in children)
                foreach (var descendant in Nodes(child)) yield return descendant;
        }
        internal static FlowStepProgressSnapshot Steps(FlowCase definition, FlowStepRun run, FlowStepSuiteCaseResult summary = null)
        {
            var nodes = definition == null ? Array.Empty<FlowNode>() : Nodes(definition.Normal).Concat(Nodes(definition.Finally)).ToArray();
            bool variable = nodes.Any(node => node is FlowIf || node is FlowBoundedLoop);
            var records = run?.steps ?? new List<FlowStepRecord>();
            var finished = records.Where(row => row.stage == "Completed" || row.finishedAtUtcMs > 0).ToArray();
            int? total = variable ? run?.terminal == true ? records.Count : (int?)null
                : definition != null ? nodes.OfType<FlowAction>().Count() : run?.plan?.steps?.Length;
            if (run == null && summary?.finishedAtUtcMs > 0) total = null;
            return new FlowStepProgressSnapshot {
                available = run != null, variable = variable, definitions = nodes.OfType<FlowAction>().Count(),
                generated = records.Count, totalKnown = total.HasValue, total = total ?? 0, finished = finished.Length,
                failed = finished.Count(row => row.outcome == FlowStepStatus.Failed || row.outcome == FlowStepStatus.TimedOut),
                skipped = finished.Count(row => row.outcome == FlowStepStatus.Skipped),
                canceled = finished.Count(row => row.outcome == FlowStepStatus.Canceled)
            };
        }
    }
}
