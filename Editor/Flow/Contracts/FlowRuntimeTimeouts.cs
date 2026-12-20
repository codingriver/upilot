using System;
using System.Collections.Generic;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>框架操作的默认额度；接纳时复制，执行时仍受原父级期限限制。</summary>
    [Serializable]
    public sealed class FlowRuntimeTimeouts
    {
        public int recoveryMs = 60000, historyReadMs = 60000, stopReleaseMs = 10000;
        public int caseDispatchMs = 60000, consoleReadMs = 30000;
        public int snapshotWaitMs = 3000, snapshotCancelMs = 2000, operationMs = 300000;
        public FlowRuntimeTimeouts Copy()
        {
            foreach (var item in Values()) if (item.Value <= 0) throw new ArgumentOutOfRangeException(item.Key);
            return (FlowRuntimeTimeouts)MemberwiseClone();
        }
        public IEnumerable<KeyValuePair<string, int>> Values()
        {
            yield return new("recoveryMs", recoveryMs); yield return new("historyReadMs", historyReadMs);
            yield return new("stopReleaseMs", stopReleaseMs); yield return new("caseDispatchMs", caseDispatchMs);
            yield return new("consoleReadMs", consoleReadMs); yield return new("snapshotWaitMs", snapshotWaitMs);
            yield return new("snapshotCancelMs", snapshotCancelMs); yield return new("operationMs", operationMs);
        }
        public void Set(string key, int value)
        {
            if (value <= 0) throw new ArgumentOutOfRangeException(key);
            switch (key)
            {
                case "recoveryMs": recoveryMs = value; break; case "historyReadMs": historyReadMs = value; break;
                case "stopReleaseMs": stopReleaseMs = value; break; case "caseDispatchMs": caseDispatchMs = value; break;
                case "consoleReadMs": consoleReadMs = value; break; case "snapshotWaitMs": snapshotWaitMs = value; break;
                case "snapshotCancelMs": snapshotCancelMs = value; break; case "operationMs": operationMs = value; break;
                default: throw new ArgumentException("Unknown Flow timeout: " + key);
            }
        }
    }
    public interface IFlowRuntimeTimeoutDefaults { FlowRuntimeTimeouts RuntimeTimeouts { get; } }
    public interface IFlowTimedEvidenceHost
    {
        IFlowConsoleCollector CreateConsoleCollector(string sessionId, long from, long to, int timeoutMs);
    }
}
