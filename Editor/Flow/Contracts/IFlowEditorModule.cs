using System;
using System.Linq;
using System.Reflection;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Read-only execution facts. This is not a service lifecycle authority.</summary>
    public sealed class FlowActivitySnapshot
    {
        public readonly bool initialized, busy;
        public readonly FlowStepRun run;
        public FlowActivitySnapshot(bool initialized, bool busy, FlowStepRun run)
        { this.initialized = initialized; this.busy = busy; this.run = run; }
    }

    [Serializable]
    public sealed class FlowProviderCapability
    {
        public string provider, packageVersion, requirement;
        public bool dependenciesPresent, supported, compiled;
    }

    public interface IFlowEditorModule
    {
        IFlowDefinitionServices Definitions { get; }
        void DrawProjectSettings();
        FlowProviderCapability[] ObserveProviderCapabilities();
        void RegisterCommands(object bridge);
        void ResetActive();
        FlowActivitySnapshot ObserveActivity();
    }

    /// <summary>Optional admission projection from the original accepted callback, never a new executor.</summary>
    public interface IFlowPluginAdmissionSource
    {
        string RequirePluginCallback(string runId, string instanceId);
        Action CapturePluginOwner(string runId, string instanceId);
        long RemainingPluginMilliseconds(string runId, string instanceId);
        Action CapturePluginResourceRelease(string runId, string instanceId);
    }

    /// <summary>Original executor permission to release already acquired plugin resources, never to acquire new work.</summary>
    public interface IFlowPluginResourceReleaseGuard
    {
        void RequirePluginResourceRelease(string runId, string instanceId);
    }

    [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = false)]
    public sealed class FlowEditorModuleAssemblyAttribute : Attribute
    {
        public Type ProviderType { get; }
        public FlowEditorModuleAssemblyAttribute(Type providerType) { ProviderType = providerType; }
    }

    /// <summary>Explicit module composition only; no execution or lifecycle state.</summary>
    public static class FlowEditorModules
    {
        private static IFlowEditorModule _module;
        public static IFlowEditorModule Current
        {
            get
            {
                if (_module != null) return _module;
                var providers = AppDomain.CurrentDomain.GetAssemblies().Where(a => !a.IsDynamic)
                    .SelectMany(a => a.GetCustomAttributesData().Where(x => x.AttributeType == typeof(FlowEditorModuleAssemblyAttribute))
                        .Select(x => new { Assembly = a, Type = x.ConstructorArguments.Count == 1 ? x.ConstructorArguments[0].Value as Type : null }))
                    .ToArray();
                if (providers.Length != 1) throw new InvalidOperationException(providers.Length == 0
                    ? "FLOW_EDITOR_MODULE_MISSING" : "FLOW_EDITOR_MODULE_AMBIGUOUS");
                var provider = providers[0];
                if (provider.Type == null || provider.Type.Assembly != provider.Assembly || !provider.Type.IsClass
                    || provider.Type.IsAbstract || provider.Type.ContainsGenericParameters
                    || !typeof(IFlowEditorModule).IsAssignableFrom(provider.Type)
                    || provider.Type.GetConstructor(Type.EmptyTypes) == null)
                    throw new InvalidOperationException("FLOW_EDITOR_MODULE_INVALID");
                return _module = (IFlowEditorModule)Activator.CreateInstance(provider.Type);
            }
        }
    }
}
