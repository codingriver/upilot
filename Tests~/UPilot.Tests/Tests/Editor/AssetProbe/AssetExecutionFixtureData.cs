using UnityEngine;

namespace CodingRiver.UPilot.Tests.AssetProbe
{
    /// <summary>Internal test-package asset type; never registered as a user-project creation template.</summary>
    public sealed class AssetExecutionFixtureData : ScriptableObject
    {
        public int amount;
        public string title;
        public Material material;
    }
}
