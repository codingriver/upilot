#if (UNITY_6000_3 && UPILOT_FLOW_UI_TEST_FRAMEWORK_6_3) || (UNITY_6000_4 && UPILOT_FLOW_UI_TEST_FRAMEWORK_6_4)
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using CodingRiver.UPilot.Flow.Editor;
using CodingRiver.UPilot.Flow.Providers.UIToolkitTestFramework;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Flow.Tests
{
    // Prepare-only components under actual Runner leases, with test-input bindings rather than public Core Start.
    // No Host creation, SDK setup, synthetic NUnit context, fabricated accepted DTO or test quota override.
    public sealed class OfficialNativeOriginRetentionTests
    {
        private const BindingFlags PrivateInstance = BindingFlags.NonPublic | BindingFlags.Instance;
        private static IDictionary Index(OfficialUiToolkitFixtureResources provider, string name)
        {
            for (var type = provider.GetType(); type != null; type = type.BaseType)
            {
                var field = type.GetField(name, PrivateInstance | BindingFlags.DeclaredOnly);
                if (field != null) return (IDictionary)field.GetValue(provider);
            }
            throw new MissingFieldException(provider.GetType().FullName, name);
        }
        private static object WeakLease(object credential) =>
            credential.GetType().GetField("LeaseReference", PrivateInstance).GetValue(credential);
        private static object WeakTarget(object reference)
        {
            object[] arguments = { null };
            return (bool)reference.GetType().GetMethod("TryGetTarget").Invoke(reference, arguments) ? arguments[0] : null;
        }
        private static void AssertRetired(object credential, string runId)
        {
            var reference = WeakLease(credential);
            Assert.That(reference.GetType().GetGenericTypeDefinition(), Is.EqualTo(typeof(WeakReference<>)));
            Type leaseType = reference.GetType().GetGenericArguments().Single();
            Assert.That(credential.GetType().GetFields(PrivateInstance).Any(field => field.FieldType == leaseType), Is.False,
                "The provider credential must contain no direct strong Lease field.");
            var lease = WeakTarget(reference);
            if (lease == null) return; // Collection is permitted, never required on a particular frame.
            Assert.That((bool)leaseType.GetProperty("Alive", PrivateInstance).GetValue(lease), Is.False);
            Assert.That((bool)leaseType.GetMethod("BoundTo", PrivateInstance).Invoke(lease, new object[] { runId, "native-provider-test" }), Is.False);
        }
        [UnityTest]
        public IEnumerator EndedRunnerLeasesLeaveWeakTombstonesAndNeverReissueAnOldActivation()
        {
            var provider = new OfficialUiToolkitFixtureResources("sdk-fixture-editor");
            var fixtures = new List<OfficialNativeOriginFixture>();
            var credentials = new List<object>();
            var total = System.Diagnostics.Stopwatch.StartNew();
            int windows = Resources.FindObjectsOfTypeAll<CodingRiver.UPilot.Flow.Editor.Tests.FixtureNativeProviderWindow>().Length;
            try
            {
                for (int ordinal = 0; ordinal < 3; ordinal++)
                {
                    Assert.That(total.Elapsed.TotalSeconds, Is.LessThan(30), "Original total retention-test observation budget expired.");
                    var fixture = new OfficialNativeOriginFixture(provider); fixtures.Add(fixture);
                    yield return fixture.Run(() => {
                        fixture.Scenario.Call(FlowNativeResourceKind.Host, FlowNativeResourceOperation.Prepare);
                        string id = OfficialNativeOriginFixture.Fact(fixture.Scenario.HostFacts, "originLeaseId");
                        object credential = Index(provider, "_originCredentials")[id]; credentials.Add(credential);
                        using (FlowFixtureInvocationProviders.SuppressInvocation())
                            Assert.Throws<InvalidOperationException>(() => provider.Observe(fixture.Scenario.Request(FlowNativeResourceKind.Host), fixture.Scenario.HostFacts));
                        // Suppression is only lexical deferral; it must not erase or retire the live authority.
                        Assert.That(provider.Observe(fixture.Scenario.Request(FlowNativeResourceKind.Host), fixture.Scenario.HostFacts).Verified, Is.True);
                        Assert.That(Index(provider, "_originCredentials")[id], Is.SameAs(credential));
                        return true;
                    });
                    AssertRetired(credentials[ordinal], fixture.Scenario.RunId);
                    Assert.That(Index(provider, "_originCredentials").Count, Is.EqualTo(ordinal + 1));
                    Assert.That(Index(provider, "_activationCredentials").Count, Is.EqualTo(ordinal + 1));
                }
                // No forced collection or GC-timing claim. Revoke/binding checks and weak field shape
                // are deterministic; the following negative-only disassociation tests expiration.
                Assert.That(total.Elapsed.TotalSeconds, Is.LessThan(30), "Original total retention-test observation budget expired.");
                for (int ordinal = 0; ordinal < fixtures.Count; ordinal++)
                    AssertRetired(credentials[ordinal], fixtures[ordinal].Scenario.RunId);
                // Deterministic negative-only weak expiration: erase an already retired weak association.
                // This cannot grant authority or manufacture a lease/context and does not claim GC collection.
                var expired = WeakLease(credentials[0]);
                expired.GetType().GetMethod("SetTarget").Invoke(expired, new object[] { null });
                Assert.That(WeakTarget(expired), Is.Null);
                string originalFacts = fixtures[0].Scenario.HostFacts;
                yield return fixtures[0].Run(() => {
                    Assert.That(total.Elapsed.TotalSeconds, Is.LessThan(30), "Original total retention-test observation budget expired.");
                    var scenario = fixtures[0].Scenario;
                    var prepare = Assert.Throws<InvalidOperationException>(() => provider.Prepare(scenario.Request(FlowNativeResourceKind.Host)));
                    Assert.That(prepare.Message, Is.EqualTo("FLOW_UI_TEST_FRAMEWORK_ORIGINAL_LEASE_CHANGED"));
                    var observe = Assert.Throws<InvalidOperationException>(() => provider.Observe(scenario.Request(FlowNativeResourceKind.Host), originalFacts));
                    Assert.That(observe.Message, Is.EqualTo("FLOW_UI_TEST_FRAMEWORK_ORIGINAL_LEASE_CHANGED"));
                    Assert.That(scenario.HostFacts, Is.EqualTo(originalFacts));
                    Assert.That(Index(provider, "_originCredentials").Count, Is.EqualTo(3));
                    Assert.That(Index(provider, "_activationCredentials").Count, Is.EqualTo(3));
                    return true;
                });
                Assert.That(Resources.FindObjectsOfTypeAll<CodingRiver.UPilot.Flow.Editor.Tests.FixtureNativeProviderWindow>().Length, Is.EqualTo(windows));
            }
            finally { foreach (var fixture in fixtures) fixture.Dispose(); }
        }
        [UnityTest]
        public IEnumerator FixedQuotaRejectsNewHostsAndPreservesAllPriorCredentialAuthorities()
        {
            using var fixture = new OfficialNativeOriginFixture();
            var provider = fixture.Provider;
            FlowNativeResourceRequest original = null;
            string originalFacts = null, originalId = null;
            object credential = null;
            int capacity = 0, prepared = 0;
            FlowNativeResourceRequest Request(int ordinal) => new(original.RunId, original.OperationId,
                "quota-component-" + ordinal, original.ResourceId + "/quota/" + ordinal,
                FlowNativeResourceKind.Host, original.PayloadJson, original.DeadlineUtcMs);
            yield return fixture.Run(() => {
                Assert.That(fixture.Budget.Elapsed.TotalSeconds, Is.LessThan(30), "Original component budget expired; no quota retry is allowed.");
                int prepareCalls = 0;
                if (original == null)
                {
                    fixture.Scenario.Call(FlowNativeResourceKind.Host, FlowNativeResourceOperation.Prepare);
                    prepareCalls++; prepared = 1;
                    original = fixture.Scenario.Request(FlowNativeResourceKind.Host);
                    originalFacts = fixture.Scenario.HostFacts;
                    originalId = OfficialNativeOriginFixture.Fact(originalFacts, "originLeaseId");
                    credential = Index(provider, "_originCredentials")[originalId];
                    capacity = (int)typeof(OfficialUiToolkitFixtureResources).GetField("OriginCredentialCapacity", BindingFlags.NonPublic | BindingFlags.Static).GetRawConstantValue();
                    Assert.That(capacity, Is.EqualTo(4096));
                }
                if (prepared < capacity)
                {
                    while (prepared < capacity && prepareCalls < 32)
                    {
                        Assert.That(fixture.Budget.Elapsed.TotalSeconds, Is.LessThan(30), "Original component budget expired; no quota retry is allowed.");
                        Assert.That(provider.Prepare(Request(prepared)).Verified, Is.True);
                        prepared++; prepareCalls++;
                    }
                    // Yield even on the capacity boundary. The same original Client/lease resumes;
                    // terminal assertions run once on a distinct continuation with at most two Prepare calls.
                    return false;
                }
                var denied = Assert.Throws<InvalidOperationException>(() => provider.Prepare(Request(capacity)));
                Assert.That(denied.Message, Is.EqualTo("FLOW_UI_TEST_FRAMEWORK_ORIGIN_CAPACITY_EXHAUSTED"));
                Assert.That(Index(provider, "_originCredentials").Count, Is.EqualTo(capacity));
                Assert.That(Index(provider, "_activationCredentials").Count, Is.EqualTo(capacity));
                Assert.That(Index(provider, "_originCredentials")[originalId], Is.SameAs(credential));
                Assert.That(provider.Observe(original, originalFacts).Verified, Is.True);
                Assert.That(OfficialNativeOriginFixture.Fact(provider.Prepare(original).FactsJson, "originLeaseId"), Is.EqualTo(originalId));
                Assert.That(fixture.Scenario.HostFacts, Is.EqualTo(originalFacts));
                Assert.That(Index(provider, "_hostLeases").Count, Is.Zero);
                Assert.That(Index(provider, "_simulators").Count, Is.Zero);
                return true;
            });
        }
    }
}
#endif
