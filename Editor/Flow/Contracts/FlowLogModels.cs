using System;
using System.Collections.Generic;

namespace CodingRiver.UPilot.Flow
{
    [Serializable]
    public sealed class FlowLogInterval
    {
        public string phaseId;
        public string caseId;
        public long fromSequenceInclusive;
        public long toSequenceExclusive;
    }

    [Serializable]
    public sealed class FlowLogEvidence
    {
        public string expectedSessionId;
        public string actualSessionId;
        public bool identityMatches = true;
        public bool pagesComplete = true;
        public bool readSucceeded = true;
        public bool writeSucceeded = true;
        public bool timedOut;
        public long lostRecordCount;
        public string detail;
    }

    [Serializable]
    public sealed class FlowLogContext
    {
        public string phaseId;
        public string caseId;
        public bool known;
    }

    [Serializable]
    public sealed class FlowLogClassification
    {
        public FlowConsoleRecord record;
        public FlowLogContext context;
        public string disposition;
        public string ruleId;
        public string reason;
        public string fingerprint;
    }

    [Serializable]
    public sealed class FlowLogFingerprintCount
    {
        public string fingerprint;
        public string level;
        public int count;
        public long firstSequence;
        public long lastSequence;
    }

    [Serializable]
    public sealed class FlowLogRuleSummary
    {
        public int index;
        public string ruleId, action;
        public int maximumCount;
        public bool valid, budgetApplicable;
        public int effectiveMatchCount, allowedCount, blockedCount, overBudgetCount;
        public long firstSequence = -1, lastSequence = -1;
        public bool textTruncated;
    }

    [Serializable]
    public sealed class FlowLogPolicyResult
    {
        public bool ok;
        public bool passed;
        public bool policyValid;
        public bool evidenceComplete;
        public int totalCount;
        public int allowedCount;
        public int blockedCount;
        public int ignoredCount;
        public bool explicitRulesOnly;
        public int errorLevelCount; // Observed Error/Exception/Assert records, independent of policy decisions.
        public List<FlowDiagnostic> diagnostics = new();
        public List<FlowLogClassification> classifications = new();
        public List<FlowLogFingerprintCount> fingerprints = new();
        public List<FlowLogRuleSummary> ruleSummaries = new();
    }

    [Serializable]
    public class FlowConsoleRecord
    {
        [System.Runtime.Serialization.OptionalField] public long firstLine, lastLine;
        public string diagnosticSource;
        public long sequence;
        public long timestampUtcMs;
        public string logType;
        public string message;
        public string stackTrace;
        public bool isPlaying;
        public int threadId;
    }
}
