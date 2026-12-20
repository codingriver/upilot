// -----------------------------------------------------------------------
// UPilot Editor - lightweight MonoHook event record.
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using UnityEngine;

namespace CodingRiver.UPilot
{
    [Serializable]
    public sealed class UPilotMonoHookEvent
    {
        public long sequence;
        public string timestampUtc;
        public string pointId;
        public string kind;
        public string phase;
        public int frame;
        public string objectName;
        public ulong instanceId;
        public string hierarchyPath;
        public string scenePath;
        public string prefabStagePath;
        public string componentType;
        public string targetType;
        public string targetGlobalObjectId;
        public string eventSource;
        public string methodSignature;
        public string beforeValue;
        public string afterValue;
        public string diagnosticSessionId;
        public string propertyName;
        public string requestedValue;
        public bool beforeKnown;
        public bool afterKnown;
        public bool valueChangedKnown;
        public bool valueChanged;
        public string observationStage;
        public double sampleIntervalMs;
        public string stackTrace;
        public string filterProfileId;
        public string filterProfileName;
        public string filterReason;

        // Optional observation data. Old providers and serialized records remain valid.
        public string spanId;
        public string parentSpanId;
        public string requestId;
        public string batchId;
        public string compileOperationId;
        public string reloadId;
        public string assetPath;
        public string[] assetPaths;
        public string[] deletedAssetPaths;
        public string[] movedAssetPaths;
        public string[] oldAssetPaths;
        public int pathCount;
        public bool pathsTruncated;
        public double durationMilliseconds;
        public double asyncDurationMilliseconds;
        public string result;
        public string exceptionType;
        public string exceptionMessage;
        public string exceptionStackTrace;
        public string observationSource;
        public string causality;
        public int processId;
        public string domainId;
        public int threadId;

        internal UPilotMonoHookEvent Copy() => (UPilotMonoHookEvent)MemberwiseClone();

        [NonSerialized] public UnityEngine.Object target;
        [NonSerialized] internal bool filterEvaluated;
    }
}
