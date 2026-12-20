using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using CodingRiver.UPilot.Flow.Core;

namespace CodingRiver.UPilot.Flow.Integration
{
    public sealed partial class FlowRegistryIntegration
    {
        private readonly struct AggregateNodeBudget
        {
            internal readonly long Worst, Cleanup;
            internal AggregateNodeBudget(long worst, long cleanup) { Worst = worst; Cleanup = cleanup; }
        }

        // Structural reserve calculation only. Core remains the sole semantic compiler and validator.
        // These formulas mirror the public frozen node budgets; no speculative compiler calls are made.
        private static long AggregateCompleteBudget(XElement root)
        {
            AggregateNodeBudget Node(XElement value, int depth)
            {
                if (value == null) return new AggregateNodeBudget(0, 0);
                if (depth > 64) throw new FormatException("FLOW_YAML_NODE_DEPTH_LIMIT");
                switch (AggText(AggField(value, "kind")))
                {
                    case "Action":
                        long cleanup = AggLong(value, "cleanupTimeoutMs");
                        return new AggregateNodeBudget(checked(AggLong(value, "timeoutMs") + cleanup), cleanup);
                    case "Sequence":
                        var children = AggField(value, "children").Elements().Select(child => Node(child, depth + 1)).ToArray();
                        return new AggregateNodeBudget(children.Aggregate(0L, (sum, child) => checked(sum + child.Worst)),
                            children.Select(child => child.Cleanup).DefaultIfEmpty(0).Max());
                    case "If":
                        var then = Node(AggField(value, "then"), depth + 1); var otherwise = Node(AggField(value, "else"), depth + 1);
                        return new AggregateNodeBudget(Math.Max(then.Worst, otherwise.Worst), Math.Max(then.Cleanup, otherwise.Cleanup));
                    case "BoundedLoop":
                        var probe = Node(AggField(value, "probe"), depth + 1); var body = Node(AggField(value, "body"), depth + 1);
                        long largestCleanup = Math.Max(probe.Cleanup, body.Cleanup);
                        long natural = checked(AggLong(value, "maxIterations") * checked(probe.Worst + body.Worst)
                            + (AggBool(value, "finalProbeOnLimit") ? probe.Worst : 0));
                        return new AggregateNodeBudget(AggField(value, "timeoutMs") == null ? natural
                            : Math.Min(natural, checked(AggLong(value, "timeoutMs") + largestCleanup)), largestCleanup);
                    default: throw new FormatException("FLOW_YAML_NODE_KIND_UNSUPPORTED");
                }
            }
            long reportMs = AggLong(AggField(root, "timeoutDefaults"), "reportMs", FlowTimeoutDefaults.DefaultReportMs);
            long dispatchMs = AggLong(AggField(AggField(root, "timeoutDefaults"), "runtime"), "caseDispatchMs", FlowPlanCompiler.CaseDispatchMs);
            var definitions = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var definition in AggField(root, "caseDefinitions").Elements())
                definitions.Add(AggText(AggField(definition, "caseId")), checked(AggLong(definition, "caseTimeoutMs", checked(Node(AggField(definition, "normal"), 0).Worst + dispatchMs))
                    + AggLong(definition, "finallyTimeoutMs", FlowCase.DefaultFinallyTimeoutMs) + reportMs));
            long total = reportMs;
            foreach (var row in AggField(root, "selection").Elements())
                total = checked(total + definitions[AggText(AggField(row, "caseId"))]);
            foreach (var group in AggField(root, "fixtureGroups")?.Elements() ?? Enumerable.Empty<XElement>())
                total = checked(total + AggLong(AggField(group, "budget"), "acquireMs") + AggLong(AggField(group, "budget"), "releaseMs"));
            return total;
        }
    }
}
