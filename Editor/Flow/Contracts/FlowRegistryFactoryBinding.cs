using System;
using System.Collections.Generic;
using System.Threading;

namespace CodingRiver.UPilot.Flow
{
    [AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
    public sealed class FlowRegistryFactoryProviderAttribute : Attribute { }

    /// <summary>BCL discovery metadata; constructing the provider is explicit and never runs Unity initialization.</summary>
    [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
    public sealed class FlowRegistryFactoryAssemblyAttribute : Attribute
    {
        public Type ProviderType { get; }
        public FlowRegistryFactoryAssemblyAttribute(Type providerType) { ProviderType = providerType; }
    }

    public interface IFlowStepRegistryFactory
    {
        IFlowStepRegistry Create(IEnumerable<FlowStepRegistrationCandidate> candidates, Action<Exception> reportException);
    }

    /// <summary>Composition binding only; no registry or execution state. Install never replaces a provider.</summary>
    public sealed class FlowRegistryFactoryBinding
    {
        private IFlowStepRegistryFactory _factory;
        public bool IsInstalled => Volatile.Read(ref _factory) != null;

        public void Install(IFlowStepRegistryFactory factory)
        {
            if (factory == null) throw new ArgumentNullException(nameof(factory));
            var installed = Interlocked.CompareExchange(ref _factory, factory, null);
            if (installed != null && installed.GetType() != factory.GetType())
                throw new InvalidOperationException("FLOW_REGISTRY_BINDING_ALREADY_INSTALLED");
        }

        public T RequireService<T>() where T : class
        {
            var factory = Volatile.Read(ref _factory);
            if (factory == null) throw new InvalidOperationException("FLOW_REGISTRY_NOT_INITIALIZED");
            return factory as T ?? throw new InvalidOperationException("FLOW_SERVICE_NOT_AVAILABLE: " + typeof(T).FullName);
        }

        public IFlowStepRegistry Create(IEnumerable<FlowStepRegistrationCandidate> candidates, Action<Exception> reportException)
        {
            var factory = Volatile.Read(ref _factory);
            if (factory == null) throw new InvalidOperationException("FLOW_REGISTRY_NOT_INITIALIZED");
            return factory.Create(candidates, reportException)
                ?? throw new InvalidOperationException("FLOW_REGISTRY_FACTORY_RETURNED_NULL");
        }
    }
}
