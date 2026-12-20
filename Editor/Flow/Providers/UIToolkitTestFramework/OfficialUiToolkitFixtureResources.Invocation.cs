using System;
using System.Collections.Generic;
using System.Xml.Linq;

namespace CodingRiver.UPilot.Flow.Providers.UIToolkitTestFramework
{
    public partial class OfficialUiToolkitFixtureResources
    {
        // Lookup-only credentials: a persisted string can never reconstruct this CLR association.
        private sealed class OriginCredential
        {
            internal readonly string Id = Guid.NewGuid().ToString("N");
            internal readonly string RunId, OperationId, ActivationId;
            // Never root a retired NUnit context/method/result through the long-lived provider.
            internal readonly WeakReference<FlowNUnitInvocationProvider.Lease> LeaseReference;
            internal readonly string TestId;
            internal bool MatchesLease(FlowNUnitInvocationProvider.Lease lease) =>
                LeaseReference.TryGetTarget(out var original) && ReferenceEquals(original, lease);
            internal OriginCredential(FlowNativeResourceRequest request, FlowNUnitInvocationProvider.Lease lease)
            { RunId = request.RunId; OperationId = request.OperationId; ActivationId = request.InstanceId; LeaseReference = new WeakReference<FlowNUnitInvocationProvider.Lease>(lease); TestId = lease.TestId; }
        }
        // Immutable tombstones prevent an old run/activation from acquiring a replacement authority.
        // Never clear/evict on run completion, suppression, quota pressure or terminal lease revocation.
        // Explicitly bounded for this closed production provider; capacity exhaustion rejects new Hosts.
        private const int OriginCredentialCapacity = 4096;
        private readonly Dictionary<string, OriginCredential> _originCredentials = new(StringComparer.Ordinal);
        private readonly Dictionary<string, OriginCredential> _activationCredentials = new(StringComparer.Ordinal);
        private static string ActivationKey(string runId, string activationId) => runId + "/" + activationId;
        protected override void RequireInvocationOrigin(FlowNativeResourceRequest request)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            var lease = FlowNUnitInvocationProvider.RequireBoundNativeInvocation(request.RunId, request.OperationId);
            if (_activationCredentials.TryGetValue(ActivationKey(request.RunId, request.InstanceId), out var origin)
                && (!origin.MatchesLease(lease) || origin.OperationId != request.OperationId))
                throw new InvalidOperationException("FLOW_UI_TEST_FRAMEWORK_ORIGINAL_LEASE_CHANGED");
        }
        protected override void StampInvocationOrigin(FlowNativeResourceRequest request, XElement facts)
        {
            var lease = FlowNUnitInvocationProvider.RequireBoundNativeInvocation(request.RunId, request.OperationId);
            string key = ActivationKey(request.RunId, request.InstanceId);
            if (!_activationCredentials.TryGetValue(key, out var origin))
            {
                if (request.Kind != FlowNativeResourceKind.Host)
                    throw new InvalidOperationException("FLOW_UI_TEST_FRAMEWORK_ORIGINAL_HOST_REQUIRED");
                if (_originCredentials.Count >= OriginCredentialCapacity || _activationCredentials.Count >= OriginCredentialCapacity)
                    throw new InvalidOperationException("FLOW_UI_TEST_FRAMEWORK_ORIGIN_CAPACITY_EXHAUSTED");
                origin = new OriginCredential(request, lease);
                _originCredentials.Add(origin.Id, origin); _activationCredentials.Add(key, origin);
            }
            if (!origin.MatchesLease(lease) || origin.OperationId != request.OperationId)
                throw new InvalidOperationException("FLOW_UI_TEST_FRAMEWORK_ORIGINAL_LEASE_CHANGED");
            CodingRiver.UPilot.Flow.Core.FlowJsonCodec.SetProperty(facts, "originBindingVersion", new XElement("root", new XAttribute("type", "number"), "1"));
            Put(facts, "originLeaseId", origin.Id); Put(facts, "operationId", origin.OperationId);
            Put(facts, "nunitTestId", lease.TestId); // Diagnostic only; never sufficient authority.
        }
        protected override void ValidateInvocationOrigin(string runId, string activationId, XElement facts)
        {
            var version = Field(facts, "originBindingVersion");
            string id = Text(facts, "originLeaseId");
            if ((string)version?.Attribute("type") != "number" || version.Value != "1" || string.IsNullOrEmpty(id)
                || !_originCredentials.TryGetValue(id, out var origin) || origin.RunId != runId || origin.ActivationId != activationId
                || Text(facts, "operationId") != origin.OperationId || Text(facts, "nunitTestId") != origin.TestId
                || !_activationCredentials.TryGetValue(ActivationKey(runId, activationId), out var same) || !ReferenceEquals(origin, same))
                throw new InvalidOperationException("FLOW_UI_TEST_FRAMEWORK_ORIGINAL_FACTS_UNVERIFIED");
            var current = FlowNUnitInvocationProvider.RequireBoundNativeInvocation(runId, origin.OperationId);
            if (!origin.MatchesLease(current)) throw new InvalidOperationException("FLOW_UI_TEST_FRAMEWORK_ORIGINAL_LEASE_CHANGED");
        }
        private void RequireContext(XElement facts) => ValidateInvocationOrigin(Text(facts, "runId"), Text(facts, "activationId"), facts);
    }
}
