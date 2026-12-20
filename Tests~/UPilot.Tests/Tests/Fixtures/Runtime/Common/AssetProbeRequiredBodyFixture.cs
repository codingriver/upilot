using UnityEngine;

namespace CodingRiver.UPilot.Tests
{
    [RequireComponent(typeof(Rigidbody))]
    public sealed class AssetProbeRequiredBodyFixture : MonoBehaviour
    {
        public int fixtureSentinel;
    }
}
