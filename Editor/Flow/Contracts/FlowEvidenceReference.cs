using System;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Immutable evidence inside the original project. The digest covers the exact file bytes.</summary>
    [Serializable]
    public sealed class FlowEvidenceReference
    {
        public string path;
        public long bytes;
        public string sha256;
    }
}
