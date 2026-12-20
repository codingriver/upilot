using System;
using System.Collections.Generic;

namespace CodingRiver.UPilot.Flow
{
    [Serializable]
    public sealed class FlowCaseDescriptor
    {
        public string id;
        public string displayName;
        public string[] beforeCaseIds = Array.Empty<string>();
        public string[] afterCaseIds = Array.Empty<string>();
        public bool mustBeLast;
    }

    [Serializable]
    public sealed class FlowSuiteDescriptor
    {
        public string id;
        public string displayName;
        public string[] caseIds = Array.Empty<string>();
    }

    [Serializable]
    public sealed class FlowCatalogDescriptor
    {
        public int version = 1;
        public FlowCaseDescriptor[] cases = Array.Empty<FlowCaseDescriptor>();
        public FlowSuiteDescriptor[] suites = Array.Empty<FlowSuiteDescriptor>();
    }

    [Serializable]
    public sealed class FlowCatalogValidationResult
    {
        public bool ok;
        public List<FlowDiagnostic> diagnostics = new();
    }

    [Serializable]
    public sealed class FlowSelectionRequest
    {
        public string suiteId;

        // null means not supplied. An empty array means explicitly supplied and is invalid.
        public string[] caseIds;
    }

    [Serializable]
    public sealed class FlowSelectionResult
    {
        public bool ok;
        public string source;
        public string suiteId;
        public string[] selectedCaseIds = Array.Empty<string>();
        public List<FlowDiagnostic> diagnostics = new();
    }

}
