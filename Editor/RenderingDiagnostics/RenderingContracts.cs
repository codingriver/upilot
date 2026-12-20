// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;

namespace CodingRiver.UPilot.Rendering
{
    [Serializable] public sealed class RenderingAuthorization { public string parentRunId, caseActivation, occurrenceId, resourceId; public long originalDeadlineUtcMs; }
    [Serializable] public sealed class RenderingOwnershipReceipt
    {
        public string requestId, kind, domainId, serverLifecycleId, parentRunId, caseActivation, occurrenceId, target, cameraKey, rootKey, meshKey, materialKey, textureKey, outputPath, projectPath, resourceState;
        public long acceptedUtcMs, deadlineUtcMs, originalParentDeadlineUtcMs;
        public int timeoutSeconds, sceneHandle;
        public bool backgroundPlaybackAcquired, backgroundPlaybackOriginal, backgroundPlaybackRestoreVerified;
        public List<string> captureIds = new(), reportPaths = new();
    }
    [Serializable] public sealed class RenderingScanRequest
    {
        public int schemaVersion = 1;
        public string requestId, expectedServerLifecycleId, serverLifecycleId;
        public string scope = "CurrentScene", folder = "Assets", rootGlobalObjectId, rootWireId, cameraGlobalObjectId, cameraWireId, domainId;
        public int timeoutSeconds = 120, maxCandidates = 10000, maxFindings = 50000;
        public bool includeInactive = true, includeDisabled = true;
        public RenderingAuthorization authorization;
    }
    [Serializable] public sealed class RenderingQuery
    {
        public int schemaVersion = 1;
        public string expectedSnapshotId, queryKey;
        public string requestId, objectKey, text = "", kind = "findings";
        public int offset, limit = 100;
    }
    [Serializable] public sealed class RenderingStatus
    {
        public int schemaVersion = 1;
        public string requestId, status, reason = "", coverage = "complete", cleanup = "verified", report = "notWritten", reportPath = "";
        public bool terminal, workerPending;
        public int candidates, processed, rendererCount, meshCount, findingCount;
        public double elapsedSeconds, timeoutSeconds;
        public RenderingOwnershipReceipt ownership;
    }
    [Serializable] public sealed class RenderingSnapshot
    {
        public string snapshotId, projectPath, unityVersion, pipeline, platform, rulesVersion, providerId, providerVersion, domainId;
        public string consistency = "incremental", cameraSampling = "camera and renderer read in the same main-thread slice";
        public bool supportsInstancing, staticBatchingEnabled, dynamicBatchingEnabled;
        public bool batchingConfigurationKnown;
        public RenderingScanRequest request;
        public RenderingStatus status;
        public List<RenderingMeshFact> meshes = new();
        public List<RenderingRendererFact> renderers = new();
        public List<RenderingFinding> findings = new();
        public List<string> limitations = new();
        public List<string> captureIds = new();
        public List<RenderingSampleStatus> associatedSamples = new();
    }
    [Serializable] public sealed class RenderingAssociateRequest
    { public int schemaVersion = 1; public string requestId, scanId, sampleId, expectedServerLifecycleId, serverLifecycleId; }
    [Serializable] public sealed class RenderingEvidenceLink
    { public string requestId, scanId, snapshotId, sampleId, evidenceKind = "measurement"; public string[] captureIds; public string limitation = "Explicit evidence association; it does not establish identical scene workload or causation."; }
    [Serializable] public sealed class RenderingPage
    {
        public string requestId, snapshotId, kind, queryKey, coverage;
        public int offset, nextOffset, total;
        public bool hasMore;
        public List<RenderingFinding> findings = new();
        public List<RenderingRendererFact> renderers = new();
        public List<RenderingMeshFact> meshes = new();
    }
    [Serializable] public sealed class RenderingOverlayRequest
    {
        public int schemaVersion = 1;
        public string expectedServerLifecycleId, serverLifecycleId;
        public string requestId, scanId, windowWireId, objectKey, domainId;
        public int timeoutSeconds = 60;
        public RenderingAuthorization authorization;
    }
    [Serializable] public sealed class RenderingOverlayStatus
    {
        public string requestId, scanId, windowWireId, status, cleanup = "verified", reason = "";
        public int drawnBounds;
        public double timeoutSeconds, elapsedSeconds;
        public bool terminal;
    }
    [Serializable] public sealed class RenderingObservation
    {
        public bool enabled, hasActiveWork, holdsUnityResources, cleanupPending;
        public string ownerId = "", status = "idle";
    }
}
