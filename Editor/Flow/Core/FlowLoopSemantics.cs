using System;
using System.Collections.Generic;
using System.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    // Pure frozen-plan/control helpers. The original parent remains the only clock, storage and execution owner.
    internal static class FlowLoopSemantics
    {
        internal const int ExtendedControlFormatVersion = 2;
        internal const int PrepareControlFormatVersion = 3;
        internal static IEnumerable<FlowNode> Nodes(FlowNode node)
        {
            yield return node;
            IEnumerable<FlowNode> children = node is FlowSequence sequence ? sequence.Children
                : node is FlowIf branch ? new[] { branch.Then, branch.Else }.Where(item => item != null)
                : node is FlowBoundedLoop loop ? new[] { loop.Probe, loop.Body }.Where(item => item != null)
                : Array.Empty<FlowNode>();
            foreach (var child in children) foreach (var nested in Nodes(child)) yield return nested;
        }
        internal static int ControlFormat(FlowPlan plan) => plan.Cases.SelectMany(item => Nodes(item.Normal)).OfType<FlowSequence>().Any(item => item.PrepareTimeoutMs > 0)
            ? PrepareControlFormatVersion : plan.Cases
            .SelectMany(item => Nodes(item.Normal).Concat(Nodes(item.Finally)))
            .OfType<FlowBoundedLoop>().Any(loop => loop.TimeoutMs.HasValue || loop.FinalProbeOnLimit)
            ? ExtendedControlFormatVersion : FlowControlStorageMapper.StorageFormatVersion;
        internal static bool AllowsIteration(FlowBoundedLoop loop, int iteration, string nodeId, bool predicate = false)
            => iteration >= 0 && (iteration < loop.MaxIterations || iteration == loop.MaxIterations && loop.FinalProbeOnLimit
                && (predicate && nodeId == loop.NodeId || loop.Probe != null && Nodes(loop.Probe).Any(item => item.NodeId == nodeId)));
        internal static long ActiveDeadline(IEnumerable<FlowControlFrame> frames) => frames
            .Where(item => item.LoopDeadlineUtcMs > 0).Select(item => item.LoopDeadlineUtcMs).DefaultIfEmpty(long.MaxValue).Min();
        internal static long WorstCase(int count, FlowNode probe, FlowNode body, long? timeout, bool finalProbe)
        {
            long natural = checked(count * checked((probe?.WorstCaseMs ?? 0) + body.WorstCaseMs)
                + (finalProbe ? probe?.WorstCaseMs ?? 0 : 0));
            if (!timeout.HasValue) return natural;
            // A deadline stops new business work; the current action still owns its original cleanup budget.
            long cleanup = Nodes(body).Concat(probe == null ? Array.Empty<FlowNode>() : Nodes(probe))
                .OfType<FlowAction>().Select(item => item.CleanupTimeoutMs).DefaultIfEmpty(0).Max();
            return Math.Min(natural, checked(timeout.Value + cleanup));
        }
    }
}
