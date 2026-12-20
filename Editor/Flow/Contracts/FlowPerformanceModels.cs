using System;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>诊断采样；不同维度及嵌套 span 不可相加，不参与执行准入或期限计算。</summary>
    [Serializable]
    public sealed class FlowPerformanceSample
    {
        public string dimension, name, runId, instanceId;
        public long count, bytes;
        public double totalMs, maxMs;
    }

    /// <summary>单调时钟的有界快照。历史报告缺失该字段表示未知，而不是零耗时。</summary>
    [Serializable]
    public sealed class FlowPerformanceSnapshot
    {
        public int version = 1;
        public string segmentId, boundary;
        public bool resumed, terminal;
        public long droppedSamples;
        public string semantics = "phase/reason are observed owner intervals (count/max refer to sampling slices, not contiguous waits); span/callback/storage overlap; never sum dimensions; no CPU attribution; reload gaps unknown";
        public FlowPerformanceSample[] samples = Array.Empty<FlowPerformanceSample>();
    }
}
