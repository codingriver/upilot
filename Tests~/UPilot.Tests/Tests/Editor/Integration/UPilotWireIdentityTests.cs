// SPDX-License-Identifier: MIT
using NUnit.Framework;
using UnityEngine;

namespace CodingRiver.UPilot.Tests
{
    public sealed class UPilotWireIdentityTests
    {
        [Test]
        public void CoreAndCaptureShareTheEditorsObjectIdentity()
        {
            var go = new GameObject("UPilot wire identity fixture") { hideFlags = HideFlags.HideAndDontSave };
            try
            {
                var id = UPilotEntityIds.ToWireId(go);
                Assert.That(id, Is.Not.Zero);
#if UNITY_6000_4_OR_NEWER
                Assert.That(id, Is.EqualTo(EntityId.ToULong(go.GetEntityId())));
#else
                Assert.That(id, Is.EqualTo((ulong)unchecked((uint)go.GetInstanceID())));
#endif
                Assert.That(FastCaptureObjectIds.ToWireId(go), Is.EqualTo(id));
                Assert.That(UPilotEntityIds.ObjectFromWireId(id), Is.SameAs(go));
                Assert.That(UPilotEntityIds.GameObjectFromWireId(id), Is.SameAs(go));
                Assert.That(FastCaptureObjectIds.ObjectFromWireId(id), Is.SameAs(go));
                var info = UPilotGameObjectService.BuildInfo(go);
                Assert.That(Flow.FlowTargetService.SceneId(go.scene),
                    Is.EqualTo(info.sceneHandle.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                var component = UPilotEntityIds.ToWireId(go.transform);
                Assert.That(component, Is.Not.EqualTo(id));
                Assert.That(FastCaptureObjectIds.ObjectFromWireId(component), Is.SameAs(go.transform));
            }
            finally { Object.DestroyImmediate(go); }
        }

        [Test]
        public void ZeroRepresentsNullAcrossAdapters()
        {
            Assert.That(UPilotEntityIds.ToWireId(null), Is.Zero);
            Assert.That(FastCaptureObjectIds.ToWireId(null), Is.Zero);
            Assert.That(UPilotEntityIds.ObjectFromWireId(0), Is.Null);
            Assert.That(UPilotEntityIds.GameObjectFromWireId(0), Is.Null);
            Assert.That(FastCaptureObjectIds.ObjectFromWireId(0), Is.Null);
        }
    }
}
