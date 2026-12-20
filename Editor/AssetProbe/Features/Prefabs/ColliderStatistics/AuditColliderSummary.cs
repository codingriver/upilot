using System;

namespace Codingriver.AssetProbe.Editor
{
    [Serializable]
    public sealed class AuditColliderSummary
    {
        public int sourceCount;
        public int sourceWithColliderCount;
        public int colliderCount;
        public int triggerOnCount;
        public int triggerOffCount;
        public int enabledColliderCount;
        public int disabledColliderCount;
        public int inactiveHierarchyCount;
        public int rigidbodyCount;
        public int boxColliderCount;
        public int sphereColliderCount;
        public int capsuleColliderCount;
        public int meshColliderCount;
        public int otherColliderCount;
        public AuditColliderSummary Clone() => (AuditColliderSummary)MemberwiseClone();
    }
}
