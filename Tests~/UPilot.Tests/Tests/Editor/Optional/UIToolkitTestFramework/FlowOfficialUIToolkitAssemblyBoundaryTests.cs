using System;
using System.Linq;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed class FlowOfficialUIToolkitAssemblyBoundaryTests
    {
        [Test]
        public void OfficialSdkHostTypesDoNotReferenceLegacyFlowOrOtherProviders()
        {
            Type[] types = { typeof(OfficialUiToolkitTestAvailability), typeof(OfficialEditorWindowHostBridge), typeof(UPilotFlowMenuBridgeFixture) };
            foreach (Type type in types)
                Assert.That(type.Assembly.GetName().Name, Is.EqualTo("UPilot.Flow.UIToolkit.TestFramework.Editor"));
            string[] references = types[0].Assembly.GetReferencedAssemblies().Select(value => value.Name).ToArray();
            Assert.That(references, Does.Not.Contain("UPilot.Flow"));
            Assert.That(references, Does.Not.Contain("UPilot.Editor"));
            Assert.That(references.Any(value => value.StartsWith("Unity.InputSystem", StringComparison.Ordinal)), Is.False);
            Assert.That(references.Any(value => value.IndexOf("MonoHook", StringComparison.OrdinalIgnoreCase) >= 0), Is.False);
        }

        [Test]
        public void NullWindowIsRejectedBeforeAnyNativeHostIsCreated()
        {
            Assert.Throws<ArgumentNullException>(() => new OfficialEditorWindowHostBridge(null));
        }
    }
}
