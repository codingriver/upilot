#if (UNITY_6000_3 && UPILOT_FLOW_UI_TEST_FRAMEWORK_6_3) || (UNITY_6000_4 && UPILOT_FLOW_UI_TEST_FRAMEWORK_6_4)
using System;
using System.Collections;
using System.Linq;
using CodingRiver.UPilot.Flow.Editor;
using CodingRiver.UPilot.Flow.Providers.UIToolkitTestFramework;
using NUnit.Framework;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed class OfficialFixtureNativeProviderTests
    {
        [UnityTest]
        public IEnumerator OfficialSdkUsesOnlyTheCurrentRealNUnitContextAndExplicitEventLifecycle()
        {
            using var fixture = new OfficialNativeOriginFixture(); var scenario = fixture.Scenario; var provider = fixture.Provider;
            Assert.That(provider.CapabilityError, Is.Empty);
            yield return fixture.Run(fixture.ReadyStages().Concat(new Func<bool>[] { () => {
                scenario.Call(FlowNativeResourceKind.UiSession, FlowNativeResourceOperation.FrameUpdate);
                Assert.That(provider.Observe(scenario.Request(FlowNativeResourceKind.UiSession), scenario.SessionFacts).Verified, Is.True);
                int guards = scenario.GuardCalls;
                var root = provider.ResolveReadyRoot(scenario.RunId, scenario.ActivationId, scenario.HostFacts, scenario.SessionFacts);
                Assert.That(root, Is.SameAs(fixture.Owned.rootVisualElement)); Assert.That(scenario.GuardCalls, Is.EqualTo(guards));
                Assert.Throws<InvalidOperationException>(() => new OfficialUiToolkitFixtureResources("sdk-fixture-editor")
                    .ResolveReadyRoot(scenario.RunId, scenario.ActivationId, scenario.HostFacts, scenario.SessionFacts));
                Assert.Throws<InvalidOperationException>(() => provider.ResolveReadyRoot("foreign", scenario.ActivationId, scenario.HostFacts, scenario.SessionFacts));
                Assert.Throws<InvalidOperationException>(() => provider.ResolveReadyRoot(scenario.RunId, "foreign", scenario.HostFacts, scenario.SessionFacts));
                using (FlowFixtureInvocationProviders.SuppressInvocation())
                {
                    Assert.Throws<InvalidOperationException>(() => provider.Prepare(scenario.Request(FlowNativeResourceKind.Host)));
                    Assert.Throws<InvalidOperationException>(() => provider.Observe(scenario.Request(FlowNativeResourceKind.Host), scenario.HostFacts));
                    Assert.Throws<InvalidOperationException>(() => provider.Observe(scenario.Request(FlowNativeResourceKind.UiSession), scenario.SessionFacts));
                    Assert.Throws<InvalidOperationException>(() => provider.ResolveReadyRoot(scenario.RunId, scenario.ActivationId, scenario.HostFacts, scenario.SessionFacts));
                }
                scenario.Call(FlowNativeResourceKind.UiSession, FlowNativeResourceOperation.Detach);
                Assert.Throws<InvalidOperationException>(() => provider.ResolveReadyRoot(scenario.RunId, scenario.ActivationId, scenario.HostFacts, scenario.SessionFacts));
                scenario.Call(FlowNativeResourceKind.UiSession, FlowNativeResourceOperation.EventTearDown);
                scenario.Call(FlowNativeResourceKind.UiSession, FlowNativeResourceOperation.Dispose);
                scenario.Call(FlowNativeResourceKind.Host, FlowNativeResourceOperation.CloseOwned);
                Assert.That(fixture.Owned == null, Is.True); return true;
            }}).ToArray());
        }
    }
}
#endif
