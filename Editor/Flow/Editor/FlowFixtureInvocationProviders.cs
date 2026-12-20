using System;
using System.Collections.Generic;
using System.Linq;

namespace CodingRiver.UPilot.Flow.Editor
{
    /// <summary>Framework CLR credentials only; the original Core owns execution/storage state.</summary>
    public interface IFlowFixtureInvocationProvider
    {
        IDisposable SuppressInvocation();
        string CheckStartInvocation();
        void Bind(IFlowExecutor executor, FlowInvocationIdentity identity);
        FlowInvocationDisposition Check(IFlowExecutor executor, FlowInvocationIdentity identity);
        void RequireContinuation(IFlowExecutor executor, string suiteRunId, string operationId);
    }
    public interface IFlowManagedFixtureInvocationProvider : IFlowFixtureInvocationProvider
    {
        string CheckManagedStart();
        void BindManaged(IFlowExecutor executor, FlowInvocationIdentity identity, string[] groupIds);
        void Advance(IFlowExecutor executor, FlowInvocationIdentity identity, FlowFixtureSnapshot fixtures,
            bool ending, long now, Action continueOriginalOwner);
        FlowInvocationDisposition CheckScoped(IFlowExecutor executor, FlowInvocationIdentity identity, FlowFixtureSnapshot fixtures);
    }
    public static class FlowFixtureInvocationProviders
    {
        private static readonly Dictionary<string, IFlowFixtureInvocationProvider> Providers = new(StringComparer.Ordinal);
        public static void Register(string providerId, IFlowFixtureInvocationProvider provider)
        {
            EditorWindowFixtureResources.RequireMainThread();
            if (string.IsNullOrWhiteSpace(providerId) || provider == null || Providers.ContainsKey(providerId))
                throw new InvalidOperationException("FLOW_FIXTURE_INVOCATION_PROVIDER_REGISTRATION_INVALID");
            Providers.Add(providerId, provider);
        }
        private static IEnumerable<IFlowFixtureInvocationProvider> For(FlowPlan plan) =>
            (plan?.Suite.FixtureGroups ?? throw new ArgumentNullException(nameof(plan)))
                .Select(group => group.LifecyclePolicy?.ProviderId ?? "").Distinct(StringComparer.Ordinal)
                .Where(Providers.ContainsKey).Select(id => Providers[id]).Distinct();
        // Suppression can remove privileges only. A provider cannot grant a new caller here.
        public static IDisposable SuppressInvocation()
        {
            EditorWindowFixtureResources.RequireMainThread();
            var scopes = new List<IDisposable>();
            try
            {
                foreach (var provider in Providers.Values.Distinct()) scopes.Add(provider.SuppressInvocation());
                return new Suppression(scopes);
            }
            catch { new Suppression(scopes).Dispose(); throw; }
        }
        private sealed class Suppression : IDisposable
        {
            private List<IDisposable> _scopes;
            internal Suppression(List<IDisposable> scopes) { _scopes = scopes; }
            public void Dispose()
            {
                var scopes = _scopes; _scopes = null;
                if (scopes == null) return;
                for (int i = scopes.Count - 1; i >= 0; i--) scopes[i]?.Dispose();
            }
        }
        public static string CheckStartInvocation(FlowPlan plan)
        {
            EditorWindowFixtureResources.RequireMainThread();
            foreach (var provider in For(plan))
            {
                string refusal = provider is IFlowManagedFixtureInvocationProvider managed
                    ? managed.CheckManagedStart() : provider.CheckStartInvocation();
                if (!string.IsNullOrEmpty(refusal)) return refusal;
            }
            return "";
        }
        public static void Bind(IFlowExecutor executor, FlowPlan plan, FlowInvocationIdentity identity)
        {
            EditorWindowFixtureResources.RequireMainThread();
            foreach (var provider in For(plan))
                if (provider is IFlowManagedFixtureInvocationProvider managed)
                    managed.BindManaged(executor, identity, plan.Suite.FixtureGroups.Where(group =>
                        Providers.TryGetValue(group.LifecyclePolicy?.ProviderId ?? "", out var owner)
                            && ReferenceEquals(owner, provider)).Select(group => group.GroupId).ToArray());
                else provider.Bind(executor, identity);
        }
        public static FlowInvocationDisposition Check(IFlowExecutor executor, FlowPlan plan, FlowInvocationIdentity identity)
        {
            EditorWindowFixtureResources.RequireMainThread();
            bool required = false, deferred = false;
            foreach (var provider in For(plan))
            {
                required = true;
                var decision = provider.Check(executor, identity);
                if (decision == FlowInvocationDisposition.Revoked) return decision;
                if (decision == FlowInvocationDisposition.Deferred) deferred = true;
                else if (decision != FlowInvocationDisposition.Authorized) return FlowInvocationDisposition.Revoked;
            }
            return !required ? FlowInvocationDisposition.NotRequired
                : deferred ? FlowInvocationDisposition.Deferred : FlowInvocationDisposition.Authorized;
        }
        public static void RequireContinuation(IFlowExecutor executor, FlowPlan plan, string suiteRunId, string operationId)
        {
            EditorWindowFixtureResources.RequireMainThread();
            foreach (var provider in For(plan)) provider.RequireContinuation(executor, suiteRunId, operationId);
        }
        public static void Advance(IFlowExecutor executor, FlowPlan plan, FlowInvocationIdentity identity,
            FlowFixtureSnapshot fixtures, bool ending, long now, Action continueOriginalOwner)
        {
            EditorWindowFixtureResources.RequireMainThread();
            foreach (var provider in For(plan).OfType<IFlowManagedFixtureInvocationProvider>())
                provider.Advance(executor, identity, fixtures, ending, now, continueOriginalOwner);
        }
        public static FlowInvocationDisposition CheckScoped(IFlowExecutor executor, FlowPlan plan,
            FlowInvocationIdentity identity, FlowFixtureSnapshot fixtures)
        {
            EditorWindowFixtureResources.RequireMainThread();
            bool required = false, deferred = false;
            foreach (var provider in For(plan))
            {
                var decision = provider is IFlowManagedFixtureInvocationProvider managed
                    ? managed.CheckScoped(executor, identity, fixtures) : provider.Check(executor, identity);
                if (decision == FlowInvocationDisposition.ReleaseUnverified) return decision;
                if (decision == FlowInvocationDisposition.Revoked) return decision;
                if (decision == FlowInvocationDisposition.NotRequired) continue;
                required = true;
                if (decision == FlowInvocationDisposition.Deferred) deferred = true;
                else if (decision != FlowInvocationDisposition.Authorized) return FlowInvocationDisposition.Revoked;
            }
            return !required ? FlowInvocationDisposition.NotRequired
                : deferred ? FlowInvocationDisposition.Deferred : FlowInvocationDisposition.Authorized;
        }
    }
}
