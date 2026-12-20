using System;
namespace CodingRiver.UPilot.Flow
{
    [Serializable]
    public sealed class FlowObjectSelector
    {
        public string scenePath, sceneGuid, hierarchyPath, globalObjectId, instanceId;
        public string[] hierarchy;
        public string sceneHandle;
    }

    [Serializable]
    public sealed class FlowObjectBinding
    {
        public string instanceId, domain;
        public string sceneHandle;
    }

}
