using System.Collections;
using System.Linq;
using UnityEngine;

namespace CodingRiver.UPilot.Acceptance
{
    // The root and the PanelSettings destroyed from OnDestroy can disappear on different frames.
    public sealed class RuntimeUiRelease : MonoBehaviour
    {
        public const string Marker = "UPilot UI release";
        public bool Verified { get; private set; }
        public void Release(UPilotRuntimeUiFixtureOwner owner)
        {
            var root = owner.gameObject;
            var resources = owner.OwnedResources.ToArray();
            Destroy(root);
            StartCoroutine(Observe(root, resources));
        }

        private IEnumerator Observe(GameObject root, Object[] resources)
        {
            while (root || resources.Any(resource => resource)) yield return null;
            Verified = true;
            Destroy(gameObject);
        }
    }
}
