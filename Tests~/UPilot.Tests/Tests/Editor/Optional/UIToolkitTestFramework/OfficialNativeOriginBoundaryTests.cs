#if (UNITY_6000_3 && UPILOT_FLOW_UI_TEST_FRAMEWORK_6_3) || (UNITY_6000_4 && UPILOT_FLOW_UI_TEST_FRAMEWORK_6_4)
using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using CodingRiver.UPilot.Flow.Core;
using CodingRiver.UPilot.Flow.Editor;
using CodingRiver.UPilot.Flow.Editor.Tests;
using CodingRiver.UPilot.Flow.Providers.UIToolkitTestFramework;
using NUnit.Framework;
using UnityEditor.UIElements.TestFramework;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed class OfficialNativeOriginBoundaryTests
    {
        private static int Windows() => Resources.FindObjectsOfTypeAll<FixtureNativeProviderWindow>().Count(window => window != null);
        private static FlowCommittedResourcePhase Phase(FixtureNativeScenario scenario, FlowNativeResourceKind kind, FlowNativeResourceOperation operation) =>
            new(scenario.Request(kind), operation, scenario.ActivationId + "/component-guard", kind == FlowNativeResourceKind.Host ? scenario.HostFacts : scenario.SessionFacts);
        [Test]
        public void OrdinaryNUnitCannotPrepareOrExecuteFirstHostEffect()
        {
            var provider = new OfficialUiToolkitFixtureResources("sdk-fixture-editor"); var scenario = new FixtureNativeScenario(provider); int windows = Windows();
            Assert.Throws<InvalidOperationException>(() => provider.Prepare(scenario.Request(FlowNativeResourceKind.Host)));
            Assert.Throws<InvalidOperationException>(() => provider.ExecuteCommitted(Phase(scenario, FlowNativeResourceKind.Host, FlowNativeResourceOperation.Prepare), () => { }));
            Assert.That(Windows(), Is.EqualTo(windows)); Assert.That(scenario.HostFacts, Is.EqualTo("{}"));
        }
        [UnityTest]
        public IEnumerator FirstHostFactsAreOpaqueAndAllSuppressedHostOperationsRefuseWithoutEffects()
        {
            using var fixture = new OfficialNativeOriginFixture(); var scenario = fixture.Scenario; int windows = Windows();
            yield return fixture.Run(() => {
                scenario.Call(FlowNativeResourceKind.Host, FlowNativeResourceOperation.Prepare);
                Assert.That(OfficialNativeOriginFixture.Fact(scenario.HostFacts, "originBindingVersion"), Is.EqualTo("1"));
                Assert.That(OfficialNativeOriginFixture.Fact(scenario.HostFacts, "originLeaseId"), Is.Not.Empty);
                Assert.That(OfficialNativeOriginFixture.Fact(scenario.HostFacts, "sessionLease"), Is.Empty);
                Assert.That(OfficialNativeOriginFixture.Fact(scenario.HostFacts, "nunitTestId"), Is.EqualTo(fixture.OriginalTestId));
                using (FlowFixtureInvocationProviders.SuppressInvocation())
                {
                    foreach (var operation in new[] { FlowNativeResourceOperation.Prepare, FlowNativeResourceOperation.Create,
                        FlowNativeResourceOperation.Show, FlowNativeResourceOperation.Focus, FlowNativeResourceOperation.CloseFrozen,
                        FlowNativeResourceOperation.Detach, FlowNativeResourceOperation.CloseOwned, FlowNativeResourceOperation.Observe, FlowNativeResourceOperation.Verify })
                        Assert.Throws<InvalidOperationException>(() => fixture.Provider.ExecuteCommitted(Phase(scenario, FlowNativeResourceKind.Host, operation), () => { }));
                    Assert.Throws<InvalidOperationException>(() => fixture.Provider.Prepare(scenario.Request(FlowNativeResourceKind.Host)));
                    Assert.Throws<InvalidOperationException>(() => fixture.Provider.Observe(scenario.Request(FlowNativeResourceKind.Host), scenario.HostFacts));
                }
                foreach (var field in new[] { "originLeaseId", "operationId", "nunitTestId", "originBindingVersion" })
                {
                    string tampered = OfficialNativeOriginFixture.ChangeFact(scenario.HostFacts, field, "foreign");
                    Assert.Throws<InvalidOperationException>(() => fixture.Provider.Observe(scenario.Request(FlowNativeResourceKind.Host), tampered));
                }
                var legacy = FlowJsonCodec.ParseObject(scenario.HostFacts);
                FlowJsonSchema.Property(legacy, "originLeaseId").Remove(); FlowJsonSchema.Property(legacy, "originBindingVersion").Remove();
                Assert.Throws<InvalidOperationException>(() => fixture.Provider.Observe(scenario.Request(FlowNativeResourceKind.Host), FlowCanonicalJson.Write(legacy)));
                Assert.Throws<InvalidOperationException>(() => new OfficialUiToolkitFixtureResources("sdk-fixture-editor")
                    .Observe(scenario.Request(FlowNativeResourceKind.Host), scenario.HostFacts));
                Assert.That(Windows(), Is.EqualTo(windows)); return true;
            });
        }
        [UnityTest]
        public IEnumerator SameTestIdAndPersistedFactsCannotRecreateARevokedLease()
        {
            using var fixture = new OfficialNativeOriginFixture(); var scenario = fixture.Scenario;
            yield return fixture.Run(() => { scenario.Call(FlowNativeResourceKind.Host, FlowNativeResourceOperation.Prepare); return true; });
            string original = scenario.HostFacts;
            Assert.Throws<InvalidOperationException>(() => fixture.Provider.Observe(scenario.Request(FlowNativeResourceKind.Host), original));
            yield return fixture.Run(() => {
                Assert.That(OfficialNativeOriginFixture.Fact(original, "nunitTestId"), Is.EqualTo(TestContext.CurrentTestExecutionContext.CurrentTest.Id));
                var denied = Assert.Throws<InvalidOperationException>(() => fixture.Provider.Observe(scenario.Request(FlowNativeResourceKind.Host), original));
                Assert.That(denied.Message, Is.EqualTo("FLOW_UI_TEST_FRAMEWORK_ORIGINAL_LEASE_CHANGED"));
                Assert.That(scenario.HostFacts, Is.EqualTo(original)); return true;
            });
        }
        [UnityTest]
        public IEnumerator AdjacentHostGuardRevocationPreventsCreateWithoutImplicitRelease()
        {
            using var fixture = new OfficialNativeOriginFixture(); var scenario = fixture.Scenario; int windows = Windows();
            yield return fixture.Run(() => {
                scenario.Call(FlowNativeResourceKind.Host, FlowNativeResourceOperation.Prepare); int guards = 0; IDisposable suppression = null;
                try
                {
                    LogAssert.Expect(LogType.Exception, new Regex("FLOW_NUNIT_ORIGINAL_BOUND_INVOCATION_REQUIRED"));
                    var observed = fixture.Provider.ExecuteCommitted(Phase(scenario, FlowNativeResourceKind.Host, FlowNativeResourceOperation.Create), () => {
                        if (++guards == 2) suppression = FlowFixtureInvocationProviders.SuppressInvocation();
                    });
                    Assert.That(guards, Is.EqualTo(2)); Assert.That(observed.Verified, Is.False);
                    Assert.That(OfficialNativeOriginFixture.Fact(observed.FactsJson, "hostLease"), Is.Empty);
                    Assert.That(Windows(), Is.EqualTo(windows)); return true;
                }
                finally { suppression?.Dispose(); }
            });
        }
        [UnityTest]
        public IEnumerator PostCreateGuardRevocationRetainsExactFactsAndLeavesHostUnreleased()
        {
            using var fixture = new OfficialNativeOriginFixture(); var scenario = fixture.Scenario; int windows = Windows();
            yield return fixture.Run(() => {
                scenario.Call(FlowNativeResourceKind.Host, FlowNativeResourceOperation.Prepare); int guards = 0; IDisposable suppression = null;
                try
                {
                    LogAssert.Expect(LogType.Exception, new Regex("FLOW_NUNIT_ORIGINAL_BOUND_INVOCATION_REQUIRED"));
                    var observed = fixture.Provider.ExecuteCommitted(Phase(scenario, FlowNativeResourceKind.Host, FlowNativeResourceOperation.Create), () => {
                        if (++guards == 3) suppression = FlowFixtureInvocationProviders.SuppressInvocation();
                    });
                    scenario.HostFacts = observed.FactsJson; fixture.Owned = scenario.OwnedWindow;
                    Assert.That(guards, Is.EqualTo(3)); Assert.That(observed.Verified, Is.False);
                    Assert.That(OfficialNativeOriginFixture.Fact(observed.FactsJson, "hostLease"), Is.Not.Empty);
                    Assert.That(fixture.Owned != null, Is.True); Assert.That(Windows(), Is.EqualTo(windows + 1));
                    Assert.That(OfficialNativeOriginFixture.Fact(observed.FactsJson, "closed"), Is.EqualTo("false")); return true;
                }
                finally { suppression?.Dispose(); }
            });
        }
        [UnityTest]
        public IEnumerator AdjacentSessionGuardRefusalCannotBindOrReleaseTheExactHost()
        {
            using var fixture = new OfficialNativeOriginFixture(); var scenario = fixture.Scenario;
            yield return fixture.Run(fixture.ReadyStages(false).Concat(new Func<bool>[] { () => {
                int guards = 0; IDisposable suppression = null;
                try
                {
                    LogAssert.Expect(LogType.Exception, new Regex("FLOW_NUNIT_ORIGINAL_BOUND_INVOCATION_REQUIRED"));
                    var observed = fixture.Provider.ExecuteCommitted(Phase(scenario, FlowNativeResourceKind.UiSession, FlowNativeResourceOperation.Bind), () => {
                        if (++guards == 2) suppression = FlowFixtureInvocationProviders.SuppressInvocation();
                    });
                    Assert.That(guards, Is.EqualTo(2)); Assert.That(observed.Verified, Is.False);
                    Assert.That(OfficialNativeOriginFixture.Fact(observed.FactsJson, "bound"), Is.EqualTo("false"));
                    Assert.That(OfficialNativeOriginFixture.Fact(observed.FactsJson, "bindDispatched"), Is.Empty);
                    var table = (IDictionary)typeof(OfficialUiToolkitFixtureResources).GetField("_simulators", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(fixture.Provider);
                    foreach (EditorWindowPanelSimulator simulator in table.Values) Assert.That(simulator.window == null && simulator.panel == null, Is.True);
                    Assert.That(fixture.Owned != null, Is.True); return true;
                }
                finally { suppression?.Dispose(); }
            }}).ToArray());
        }
        [UnityTest]
        public IEnumerator EachExplicitSessionEffectRejectsAnAdjacentRevokedOriginWithoutNativeEffects()
        {
            using var fixture = new OfficialNativeOriginFixture(); var scenario = fixture.Scenario;
            // A component credential fixture only. Public production execution is covered by the independent sample leaf.
            void Refuse(FlowNativeResourceOperation operation)
            {
                var table = (IDictionary)typeof(OfficialUiToolkitFixtureResources).GetField("_simulators", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(fixture.Provider);
                var simulator = table.Values.Cast<EditorWindowPanelSimulator>().Single();
                var window = simulator.window; var panel = simulator.panel; var root = simulator.rootVisualElement;
                int count = table.Count, guards = 0;
                object owner = fixture.EventOwner;
                double time = UnityEngine.UIElements.TestFramework.PanelSimulator.currentTime;
                string previous = scenario.SessionFacts;
                IDisposable suppression = null;
                try
                {
                    LogAssert.Expect(LogType.Exception, new Regex("FLOW_NUNIT_ORIGINAL_BOUND_INVOCATION_REQUIRED"));
                    var observed = fixture.Provider.ExecuteCommitted(Phase(scenario, FlowNativeResourceKind.UiSession, operation), () => {
                        if (++guards == 2) suppression = FlowFixtureInvocationProviders.SuppressInvocation();
                    });
                    Assert.That(guards, Is.EqualTo(2)); Assert.That(observed.Verified, Is.False);
                    Assert.That(observed.ErrorCode, Is.EqualTo("FLOW_FIXTURE_NATIVE_UNVERIFIED"));
                    Assert.That(scenario.SessionFacts, Is.EqualTo(previous));
                    // Only diagnostic failure fields may be added; no business facts or dispatch marker may advance.
                    var before = FlowJsonCodec.ParseObject(previous); var after = FlowJsonCodec.ParseObject(observed.FactsJson);
                    foreach (var key in new[] { "nativeErrorType", "nativeErrorStack" }) FlowJsonSchema.Property(after, key)?.Remove();
                    Assert.That(FlowCanonicalJson.Write(after), Is.EqualTo(FlowCanonicalJson.Write(before)));
                    Assert.That(table.Count, Is.EqualTo(count)); Assert.That(table.Values.Cast<EditorWindowPanelSimulator>().Single(), Is.SameAs(simulator));
                    Assert.That(simulator.window, Is.SameAs(window)); Assert.That(simulator.panel, Is.SameAs(panel)); Assert.That(simulator.rootVisualElement, Is.SameAs(root));
                    Assert.That(fixture.EventOwner, Is.EqualTo(owner));
                    Assert.That(UnityEngine.UIElements.TestFramework.PanelSimulator.currentTime, Is.EqualTo(time));
                    Assert.That(fixture.Owned != null, Is.True);
                }
                finally { suppression?.Dispose(); }
            }
            yield return fixture.Run(
                () => {
                    Assert.That(fixture.EventOwner, Is.Null);
                    scenario.Call(FlowNativeResourceKind.Host, FlowNativeResourceOperation.Prepare);
                    scenario.Call(FlowNativeResourceKind.Host, FlowNativeResourceOperation.Create); fixture.Owned = scenario.OwnedWindow;
                    scenario.Call(FlowNativeResourceKind.Host, FlowNativeResourceOperation.Show); return true;
                },
                () => fixture.Owned != null && fixture.Owned.rootVisualElement.panel != null,
                () => {
                    scenario.Call(FlowNativeResourceKind.Host, FlowNativeResourceOperation.Prepare);
                    scenario.Call(FlowNativeResourceKind.UiSession, FlowNativeResourceOperation.Create);
                    Refuse(FlowNativeResourceOperation.EventSetUp); // No ReadyStages(false): it already sets up the event owner.
                    fixture.SetupAttempted = true; scenario.Call(FlowNativeResourceKind.UiSession, FlowNativeResourceOperation.EventSetUp);
                    scenario.Call(FlowNativeResourceKind.UiSession, FlowNativeResourceOperation.Bind);
                    Refuse(FlowNativeResourceOperation.FrameUpdate);
                    scenario.Call(FlowNativeResourceKind.UiSession, FlowNativeResourceOperation.FrameUpdate);
                    Refuse(FlowNativeResourceOperation.Detach);
                    scenario.Call(FlowNativeResourceKind.UiSession, FlowNativeResourceOperation.Detach);
                    Refuse(FlowNativeResourceOperation.EventTearDown);
                    scenario.Call(FlowNativeResourceKind.UiSession, FlowNativeResourceOperation.EventTearDown);
                    Refuse(FlowNativeResourceOperation.Dispose);
                    scenario.Call(FlowNativeResourceKind.UiSession, FlowNativeResourceOperation.Dispose);
                    scenario.Call(FlowNativeResourceKind.Host, FlowNativeResourceOperation.CloseOwned);
                    Assert.That(fixture.Owned == null, Is.True); return true;
                });
        }
        [UnityTest]
        public IEnumerator ChangedSimulatorAssociationCannotResolveOrReconstructAnExistingReadyRoot()
        {
            using var fixture = new OfficialNativeOriginFixture(); var scenario = fixture.Scenario;
            yield return fixture.Run(fixture.ReadyStages().Concat(new Func<bool>[] { () => {
                string tampered = OfficialNativeOriginFixture.ChangeFact(scenario.SessionFacts, "originLeaseId", Guid.NewGuid().ToString("N"));
                Assert.Throws<InvalidOperationException>(() => fixture.Provider.ResolveReadyRoot(scenario.RunId, scenario.ActivationId, scenario.HostFacts, tampered));
                var table = (IDictionary)typeof(OfficialUiToolkitFixtureResources).GetField("_simulators", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(fixture.Provider);
                Assert.That(table.Count, Is.EqualTo(1));
                foreach (EditorWindowPanelSimulator simulator in table.Values) simulator.SetWindow(null); // Controlled external invalidation, not provider recovery.
                Assert.Throws<InvalidOperationException>(() => fixture.Provider.ResolveReadyRoot(scenario.RunId, scenario.ActivationId, scenario.HostFacts, scenario.SessionFacts));
                Assert.Throws<InvalidOperationException>(() => fixture.Provider.Observe(scenario.Request(FlowNativeResourceKind.UiSession), scenario.SessionFacts));
                foreach (EditorWindowPanelSimulator simulator in table.Values) Assert.That(simulator.window == null && simulator.panel == null, Is.True);
                Assert.That(fixture.Owned != null, Is.True); Assert.That((string)fixture.EventOwner, Is.EqualTo(fixture.OriginalTestId)); return true;
            }}).ToArray());
        }
        [UnityTest]
        public IEnumerator PostBindGuardRevocationRetainsExactAssociationWithoutImplicitDetachOrTearDown()
        {
            using var fixture = new OfficialNativeOriginFixture(); var scenario = fixture.Scenario;
            yield return fixture.Run(fixture.ReadyStages(false).Concat(new Func<bool>[] { () => {
                int guards = 0; IDisposable suppression = null;
                try
                {
                    LogAssert.Expect(LogType.Exception, new Regex("FLOW_NUNIT_ORIGINAL_BOUND_INVOCATION_REQUIRED"));
                    var observed = fixture.Provider.ExecuteCommitted(Phase(scenario, FlowNativeResourceKind.UiSession, FlowNativeResourceOperation.Bind), () => {
                        if (++guards == 3) suppression = FlowFixtureInvocationProviders.SuppressInvocation();
                    });
                    Assert.That(guards, Is.EqualTo(3)); Assert.That(observed.Verified, Is.False);
                    Assert.That(OfficialNativeOriginFixture.Fact(observed.FactsJson, "bound"), Is.EqualTo("true"));
                    Assert.That(OfficialNativeOriginFixture.Fact(observed.FactsJson, "bindDispatched"), Is.EqualTo("true"));
                    var table = (IDictionary)typeof(OfficialUiToolkitFixtureResources).GetField("_simulators", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(fixture.Provider);
                    foreach (EditorWindowPanelSimulator simulator in table.Values) Assert.That(simulator.window, Is.SameAs(fixture.Owned));
                    Assert.That(fixture.Owned != null, Is.True); Assert.That((string)fixture.EventOwner, Is.EqualTo(fixture.OriginalTestId)); return true;
                }
                finally { suppression?.Dispose(); }
            }}).ToArray());
        }
    }
}
#endif
