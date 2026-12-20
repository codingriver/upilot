using System;
using System.Collections.Generic;
using System.Linq;
using CodingRiver.UPilot.Flow;
using System.Reflection;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Explicit composition before first use, including callers in their own InitializeOnLoad callbacks.</summary>
    internal static class FlowServiceBinding
    {
        private static readonly FlowRegistryFactoryBinding Binding = new();

        internal static IFlowStepRegistry Create(IEnumerable<FlowStepRegistrationCandidate> candidates, Action<Exception> reportException)
        {
            EnsureFactory();
            return Binding.Create(candidates, reportException);
        }

        internal static IFlowDefinitionServices DefinitionServices
        {
            get { EnsureFactory(); return Binding.RequireService<IFlowDefinitionServices>(); }
        }

        internal static T RequireService<T>() where T : class
        {
            EnsureFactory(); return Binding.RequireService<T>();
        }

        internal static IFlowReportServices ReportServices => RequireService<IFlowReportServices>();

        internal static IFlowPersistenceServices PersistenceServices => RequireService<IFlowPersistenceServices>();

        private static void EnsureFactory()
        {
            if (!Binding.IsInstalled) Binding.Install(ResolveFactory(DiscoverProviderTypes()));
        }

        // BCL metadata only: safe for worker-first JSON/schema calls and independent of Unity initialization order.
        // Do not enumerate all Types or construct arbitrary attributes while locating the one declared provider.
        internal static Type[] DiscoverProviderTypes()
        {
            var providers = new List<Type>();
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                // Providers are compiled package modules; Reflection.Emit evaluation assemblies are not module registrations.
                if (assembly.IsDynamic) continue;
                foreach (var attribute in assembly.GetCustomAttributesData())
                {
                    if (attribute.AttributeType != typeof(FlowRegistryFactoryAssemblyAttribute)) continue;
                    if (attribute.ConstructorArguments.Count != 1 || !(attribute.ConstructorArguments[0].Value is Type provider)
                        || provider.Assembly != assembly || !provider.IsDefined(typeof(FlowRegistryFactoryProviderAttribute), false))
                        throw new InvalidOperationException("FLOW_REGISTRY_PROVIDER_INVALID");
                    providers.Add(provider);
                }
            }
            return providers.ToArray();
        }

        internal static IFlowStepRegistryFactory ResolveFactory(IEnumerable<Type> providerTypes)
        {
            var types = providerTypes.ToArray();
            if (types.Length != 1)
                throw new InvalidOperationException(types.Length == 0 ? "FLOW_REGISTRY_PROVIDER_MISSING" : "FLOW_REGISTRY_PROVIDER_AMBIGUOUS");
            var type = types[0];
            if (!type.IsClass || type.IsAbstract || type.ContainsGenericParameters
                || !typeof(IFlowStepRegistryFactory).IsAssignableFrom(type) || type.GetConstructor(Type.EmptyTypes) == null)
                throw new InvalidOperationException("FLOW_REGISTRY_PROVIDER_INVALID");
            return (IFlowStepRegistryFactory)Activator.CreateInstance(type);
        }
    }
}
