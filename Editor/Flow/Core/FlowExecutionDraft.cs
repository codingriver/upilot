using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace CodingRiver.UPilot.Flow.Core
{
    /// <summary>仅复制仍可改变的执行状态；已经结束的步骤和已接纳计划共享同一份对象。</summary>
    internal static class FlowExecutionDraft
    {
        private static T Shallow<T>(T source) where T : class, new()
        {
            if (source == null) return null;
            var target = new T();
            foreach (var field in typeof(T).GetFields(BindingFlags.Instance | BindingFlags.Public)) field.SetValue(target, field.GetValue(source));
            return target;
        }
        private static T Copy<T>(T value) => FlowDtoGraph.Copy(value, FlowPersistenceDtoPolicy.Instance);
        internal static FlowSuiteCheckpointV2 Create(FlowSuiteCheckpointV2 source)
        {
            if (source == null) return null;
            var target = Shallow(source); target.suite = Shallow(source.suite);
            target.suite.caseRuns = source.suite.caseRuns.Select(Shallow).ToArray();
            target.pause = Copy(source.pause); target.fixtureGroups = Copy(source.fixtureGroups);
            if (source.activeChild == null) return target;
            var before = source.activeChild; var child = target.activeChild = Shallow(before);
            var run = child.header = Shallow(before.header);
            run.steps = before.header.steps.Select(item => item.stage == "Completed" ? item : Copy(item)).ToList();
            // 关闭日志区间会修改最后一个区间；旧区间只用于生成报告。
            run.intervals = new List<FlowLogInterval>(before.header.intervals);
            if (run.intervals.Count > 0) run.intervals[run.intervals.Count - 1] = Copy(run.intervals.Last());
            run.secondaryErrors = new List<FlowStepError>(before.header.secondaryErrors);
            run.registeredArtifacts = new List<FlowReportArtifact>(before.header.registeredArtifacts);
            run.snapshots = Copy(before.header.snapshots); run.gizmosState = Copy(before.header.gizmosState);
            child.actionRuntime = before.actionRuntime.Select(item => item.recordIndex < before.header.cursor ? item : Copy(item)).ToArray();
            child.phaseReceipts = before.phaseReceipts.Select(item => item.state == "Observed" ? item : Copy(item)).ToArray();
            child.resourceReceipts = Copy(before.resourceReceipts);
            return target;
        }
    }
}
