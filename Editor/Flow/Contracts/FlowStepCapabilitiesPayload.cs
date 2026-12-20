using System;
namespace CodingRiver.UPilot.Flow
{
    [Serializable]
    public sealed class FlowStepCapabilitiesPayload
    {
        public int discoveryVersion = 1;
        // Discovery envelope v1 is retained; these are the currently executable plan versions.
        public int[] supportedPlanVersions = { 2 };
        public int[] supportedSuiteVersions = { 2 };
        public int[] supportedTestDefinitionVersions = { 2 };
        public int metadataVersion = 1;
        public bool supportsBoundInputs = true;
        public string[] reportFormats = { "json", "text", "csv", "junit" };
        public string callbackContract = "jsonString";
        public string[] captureOwnershipModes = { "planOwned" };
    }

}
