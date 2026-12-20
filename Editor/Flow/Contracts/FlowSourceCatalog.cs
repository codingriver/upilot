using System;
using System.Collections.Generic;

namespace CodingRiver.UPilot.Flow
{
    [Serializable]
    public sealed class FlowSourceSelectionStatus
    {
        public FlowSourceSelectionSummary selection;
        public string executionRejectionCode;
        public bool ok, argumentsComplete, executionSupported;
        public FlowSourceDiagnostic[] diagnostics = Array.Empty<FlowSourceDiagnostic>();
        public FlowDeferredArgumentCheck[] deferredChecks = Array.Empty<FlowDeferredArgumentCheck>();
    }

    [Serializable]
    public sealed class FlowSourceCatalogFile
    {
        public string sourcePath, sourceFormat, sourceSha256;
        // C# entries have a compiled identity, not a filesystem path. Pending discovery never builds a plan.
        public FlowCSharpPlanSource csharpSource;
        public bool pending;
        // File discovery is visible before its presentation parser finishes; no validation is implied.
        public bool validationPending;
        // Restored paths and syntax previews carry no semantic validation receipt.
        public bool unvalidated;
        [NonSerialized] public FlowSourcePreview preview;
        public FlowSourceValidationResult validation;
        public FlowSourceSelectionStatus[] selection = Array.Empty<FlowSourceSelectionStatus>();
    }

    [Serializable]
    public sealed class FlowSourcePreview
    {
        public FlowSourceDocumentSummary document;
        public Dictionary<string, string> parameterDefaults = new(StringComparer.Ordinal);
        public FlowSourcePreviewCase[] cases = Array.Empty<FlowSourcePreviewCase>();
        public FlowSourcePreviewStep[] steps = Array.Empty<FlowSourcePreviewStep>();
        public FlowSourceDiagnostic[] diagnostics = Array.Empty<FlowSourceDiagnostic>();
        public bool conciseYaml;
        public string rawJson;
    }

    [Serializable]
    public sealed class FlowSourcePreviewCase
    {
        public string key, caseId, title, subtitle, parameterDefaultsJson;
    }

    [Serializable]
    public sealed class FlowSourcePreviewStep
    {
        public string caseId, caseKey, phase, nodeId, stepId, location, timeout, arguments, bindings, kind, title;
        public string parentLocation, prepare, onMatchStartAt;
        [System.Runtime.Serialization.OptionalField] public string sourcePath, stepGroupPath;
        public int depth;
    }

    [Serializable]
    public sealed class FlowSourceDiscoveryResult
    {
        public string rootDirectory;
        public bool complete;
        public bool scanStopped;
        public FlowSourceCatalogFile[] files = Array.Empty<FlowSourceCatalogFile>();
        public FlowSourceDiagnostic[] diagnostics = Array.Empty<FlowSourceDiagnostic>();
    }

    public sealed class FlowSourceDiscoveryProgress
    {
        public int discoveredFiles, processedFiles;
        public string currentPath;
        public FlowSourceCatalogFile file;
        public bool discoveryComplete;
    }
}
