// -----------------------------------------------------------------------
// UPilot Editor - resource and scene tracing through safe managed entrances.
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CodingRiver.UPilot
{
    internal static class UPilotResourceTracePointIds
    {
        internal const string ResourcesLoad = "resources.load";
        internal const string ResourcesLoadAll = "resources.loadAll";
        internal const string ResourcesLoadAsync = "resources.loadAsync";
        internal const string ResourcesUnloadAsset = "resources.unloadAsset";
        internal const string ResourcesUnloadUnusedAssets = "resources.unloadUnusedAssets";
        internal const string SceneLoad = "scene.load";
        internal const string SceneLoadAsync = "scene.loadAsync";
        internal const string SceneUnloadAsync = "scene.unloadAsync";
        internal const string SceneLoaded = "scene.loaded";
        internal const string SceneUnloaded = "scene.unloaded";
        internal const string SceneActiveChanged = "scene.activeChanged";
        internal const string BundleLoadFile = "assetBundle.loadFromFile";
        internal const string BundleLoadFileAsync = "assetBundle.loadFromFileAsync";
        internal const string BundleLoadMemory = "assetBundle.loadFromMemory";
        internal const string BundleLoadMemoryAsync = "assetBundle.loadFromMemoryAsync";
        internal const string BundleLoadStream = "assetBundle.loadFromStream";
        internal const string BundleLoadStreamAsync = "assetBundle.loadFromStreamAsync";
        internal const string BundleLoadAsset = "assetBundle.loadAsset";
        internal const string BundleLoadAssetAsync = "assetBundle.loadAssetAsync";
        internal const string BundleUnload = "assetBundle.unload";
        internal const string BundleUnloadAsync = "assetBundle.unloadAsync";
    }

    internal abstract class UPilotResourceMethodTracePoint : UPilotTraceMethodPointBase
    {
        protected override UPilotTraceScope OnEnter(UPilotTraceInvocation invocation)
        {
            // Resource keys and bundle-internal keys are not AssetDatabase paths.
            var path = UPilotResourceTraceArguments.GetFilePath(invocation.Method, invocation.Arguments);
            var scope = UPilotTraceScope.Begin(invocation, assetPath: path);
            if (scope == null) return null;
            try
            {
                scope.Event.beforeValue = UPilotResourceTraceArguments.Describe(invocation.Method, invocation.Arguments);
                if (invocation.Method.DeclaringType == typeof(Resources) &&
                    invocation.Method.Name == "UnloadAsset" &&
                    invocation.Arguments.Length > 0 &&
                    invocation.Arguments[0] is UnityEngine.Object asset && asset != null)
                {
                    // Capture while the object is alive; completion must not
                    // dereference an object destroyed by UnloadAsset.
                    scope.Event.target = asset;
                    scope.Event.targetType = asset.GetType().FullName;
                    scope.Event.instanceId = UPilotMonoHookInstallationService.GetObjectId(asset);
                    scope.Event.objectName = asset.name;
                    scope.Event.assetPath = AssetDatabase.GetAssetPath(asset);
                }
            }
            catch (Exception exception) { UPilotTraceScope.ReportFailure("resource arguments " + invocation.PointId, exception); }
            return scope;
        }

        protected override void OnExit(
            UPilotTraceScope scope, UPilotTraceInvocation invocation, object result, Exception error)
        {
            if (scope != null && error == null)
            {
                try
                {
                    scope.Event.result = result is AsyncOperation ? "pending"
                        : result == null && invocation.Method.ReturnType != typeof(void) ? "returned_null" : "returned";
                    scope.Event.afterValue = result is Array array ? "count=" + array.Length
                        : result == null ? string.Empty : UPilotResourceTraceArguments.DescribeValue(result);
                }
                catch (Exception exception) { UPilotTraceScope.ReportFailure("resource result " + invocation.PointId, exception); }
            }
            scope?.Complete(result, error);
            // No ResourceRequest.asset / AssetBundleRequest.asset / assetBundle reads.
            // The completion callback is an observation, not evidence of success.
            if (error == null && result is AsyncOperation operation)
                scope?.ObserveAsync(operation);
        }
    }

    internal static class UPilotResourceTraceTargets
    {
        private const BindingFlags AllMethods =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

        internal static IEnumerable<MethodInfo> Exact(Type type, string name, params Type[] parameters)
        {
            var method = type.GetMethod(name, AllMethods, null, parameters, null);
            if (method != null) yield return method;
        }

        internal static IEnumerable<MethodInfo> SceneLoads(bool asynchronous)
        {
            string name = asynchronous ? "LoadSceneAsync" : "LoadScene";
            foreach (var type in new[] { typeof(string), typeof(int) })
            {
                foreach (var method in Exact(typeof(SceneManager), name, type, typeof(LoadSceneParameters)))
                    yield return method;
            }

            // Unity 6.6 adds this independent route; reflect its type so the
            // same package still compiles on the minimum Unity 2022.3 version.
            if (!asynchronous) yield break;
            foreach (var method in typeof(SceneManager).GetMethods(BindingFlags.Public | BindingFlags.Static))
            {
                if (method.Name != name || method.ContainsGenericParameters) continue;
                var parameters = method.GetParameters();
                if (parameters.Length == 2 &&
                    parameters[0].ParameterType.FullName == "UnityEngine.Loading.LoadableSceneId" &&
                    parameters[1].ParameterType == typeof(LoadSceneParameters))
                    yield return method;
            }
        }

        internal static IEnumerable<MethodInfo> SceneUnloads()
        {
            foreach (var type in new[] { typeof(string), typeof(int) })
            {
                foreach (var method in Exact(typeof(SceneManager), "UnloadSceneAsync", type))
                    yield return method;
                foreach (var method in Exact(typeof(SceneManager), "UnloadSceneAsync", type, typeof(UnloadSceneOptions)))
                    yield return method;
            }

            var sceneParameters = new[] { typeof(Scene), typeof(UnloadSceneOptions) };
            var funnel = typeof(SceneManager).GetMethod("UnloadSceneAsyncInternal", AllMethods, null, sceneParameters, null);
            if (HasManagedBody(funnel))
            {
                yield return funnel;
                yield break;
            }

            // Old bindings can be native. Keep safe public candidates and let
            // the shared installer report any short/native methods as skipped.
            foreach (var method in Exact(typeof(SceneManager), "UnloadSceneAsync", typeof(Scene)))
                yield return method;
            foreach (var method in Exact(typeof(SceneManager), "UnloadSceneAsync", sceneParameters))
                yield return method;
        }

        internal static IEnumerable<MethodInfo> BundleCreates(string methodName)
        {
            if (methodName.StartsWith("LoadFromFile", StringComparison.Ordinal))
                return PreferManagedFunnel(typeof(AssetBundle), methodName + "_Internal",
                    methodName, typeof(string), typeof(uint), typeof(ulong));
            if (methodName.StartsWith("LoadFromMemory", StringComparison.Ordinal))
                return PreferManagedFunnel(typeof(AssetBundle), methodName + "_Internal",
                    methodName, typeof(byte[]), typeof(uint));
            return PreferManagedFunnel(typeof(AssetBundle), methodName + "Internal",
                methodName, typeof(Stream), typeof(uint), typeof(uint));
        }

        internal static IEnumerable<MethodInfo> PreferManagedFunnel(
            Type type, string funnelName, string publicName, params Type[] parameters)
        {
            var funnel = type.GetMethod(funnelName, AllMethods, null, parameters, null);
            if (HasManagedBody(funnel))
            {
                yield return funnel;
                yield break;
            }

            // Install either the common entrance or independent public wrappers,
            // never both. The shared base remains the authoritative safety gate.
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance))
            {
                if (method.Name == publicName && !method.ContainsGenericParameters)
                    yield return method;
            }
        }

        private static bool HasManagedBody(MethodInfo method)
        {
            if (method == null || (method.MethodImplementationFlags & MethodImplAttributes.InternalCall) != 0)
                return false;
            try { return method.GetMethodBody()?.GetILAsByteArray() != null; }
            catch (Exception exception)
            {
                UPilotTraceScope.ReportFailure("inspect resource candidate " + method.Name, exception);
                return false;
            }
        }
    }

    internal static class UPilotResourceTraceArguments
    {
        internal static string GetFilePath(MethodInfo method, object[] arguments)
        {
            if (method.DeclaringType == typeof(AssetBundle) &&
                method.Name.StartsWith("LoadFromFile", StringComparison.Ordinal) &&
                arguments != null && arguments.Length > 0)
                return arguments[0] as string;
            return null;
        }

        internal static string Describe(MethodInfo method, object[] arguments)
        {
            if (arguments == null || arguments.Length == 0) return string.Empty;
            var parameters = method.GetParameters();
            var values = new string[arguments.Length];
            for (int index = 0; index < arguments.Length; index++)
            {
                string name = index < parameters.Length ? parameters[index].Name : "argument" + index;
                values[index] = name + "=" + DescribeValue(arguments[index]);
            }
            return string.Join(", ", values);
        }

        internal static string DescribeValue(object value)
        {
            if (value == null) return "null";
            if (value is string text) return text;
            if (value is Type type) return type.FullName ?? type.Name;
            if (value is byte[] bytes) return "byte[" + bytes.Length + "]";
            // Stream properties and ToString may execute arbitrary user code.
            if (value is Stream stream) return stream.GetType().FullName;
            if (value is Scene scene)
                return "Scene(handle=" + scene.handle + ",path=" + ScenePath(scene) + ")";
            if (value is LoadSceneParameters parameters)
                return "mode=" + parameters.loadSceneMode + ",physics=" + parameters.localPhysicsMode;
            if (value is UnloadSceneOptions options) return options.ToString();
            if (value is bool boolean) return boolean ? "true" : "false";
            if (value is int || value is uint || value is long || value is ulong)
                return Convert.ToString(value, CultureInfo.InvariantCulture);
            // Do not call user-defined ToString or asynchronous result getters.
            return value.GetType().FullName;
        }

        internal static string ScenePath(Scene scene) => scene.IsValid() ? scene.path : string.Empty;
    }

    [UPilotMonoHookPoint(UPilotResourceTracePointIds.ResourcesLoad, "Load", "resources",
        CategoryDisplayName = "Resources", CategoryOrder = 600, Order = 10, DefaultEnabled = false)]
    internal sealed class UPilotResourcesLoadTracePoint : UPilotResourceMethodTracePoint
    {
        protected override string PointId => UPilotResourceTracePointIds.ResourcesLoad;
        protected override IEnumerable<MethodInfo> GetTargets() => UPilotResourceTraceTargets.Exact(typeof(Resources), "Load", typeof(string), typeof(Type));
    }

    [UPilotMonoHookPoint(UPilotResourceTracePointIds.ResourcesLoadAll, "LoadAll", "resources",
        CategoryDisplayName = "Resources", CategoryOrder = 600, Order = 20, DefaultEnabled = false)]
    internal sealed class UPilotResourcesLoadAllTracePoint : UPilotResourceMethodTracePoint
    {
        protected override string PointId => UPilotResourceTracePointIds.ResourcesLoadAll;
        protected override IEnumerable<MethodInfo> GetTargets() => UPilotResourceTraceTargets.Exact(typeof(Resources), "LoadAll", typeof(string), typeof(Type));
    }

    [UPilotMonoHookPoint(UPilotResourceTracePointIds.ResourcesLoadAsync, "LoadAsync", "resources",
        CategoryDisplayName = "Resources", CategoryOrder = 600, Order = 30, DefaultEnabled = false)]
    internal sealed class UPilotResourcesLoadAsyncTracePoint : UPilotResourceMethodTracePoint
    {
        protected override string PointId => UPilotResourceTracePointIds.ResourcesLoadAsync;
        protected override IEnumerable<MethodInfo> GetTargets() => UPilotResourceTraceTargets.Exact(typeof(Resources), "LoadAsync", typeof(string), typeof(Type));
    }

    [UPilotMonoHookPoint(UPilotResourceTracePointIds.ResourcesUnloadAsset, "UnloadAsset", "resources",
        CategoryDisplayName = "Resources", CategoryOrder = 600, Order = 40, DefaultEnabled = false)]
    internal sealed class UPilotResourcesUnloadAssetTracePoint : UPilotResourceMethodTracePoint
    {
        protected override string PointId => UPilotResourceTracePointIds.ResourcesUnloadAsset;
        protected override IEnumerable<MethodInfo> GetTargets() => UPilotResourceTraceTargets.Exact(typeof(Resources), "UnloadAsset", typeof(UnityEngine.Object));
    }

    [UPilotMonoHookPoint(UPilotResourceTracePointIds.ResourcesUnloadUnusedAssets, "UnloadUnusedAssets", "resources",
        CategoryDisplayName = "Resources", CategoryOrder = 600, Order = 50, DefaultEnabled = false)]
    internal sealed class UPilotResourcesUnloadUnusedAssetsTracePoint : UPilotResourceMethodTracePoint
    {
        protected override string PointId => UPilotResourceTracePointIds.ResourcesUnloadUnusedAssets;
        protected override IEnumerable<MethodInfo> GetTargets() => UPilotResourceTraceTargets.Exact(typeof(Resources), "UnloadUnusedAssets");
    }

    [UPilotMonoHookPoint(UPilotResourceTracePointIds.SceneLoad, "LoadScene", "scene",
        CategoryDisplayName = "场景加载", CategoryOrder = 700, Order = 10, DefaultEnabled = false)]
    internal sealed class UPilotSceneLoadTracePoint : UPilotResourceMethodTracePoint
    {
        protected override string PointId => UPilotResourceTracePointIds.SceneLoad;
        protected override IEnumerable<MethodInfo> GetTargets() => UPilotResourceTraceTargets.SceneLoads(false);
    }

    [UPilotMonoHookPoint(UPilotResourceTracePointIds.SceneLoadAsync, "LoadSceneAsync", "scene",
        CategoryDisplayName = "场景加载", CategoryOrder = 700, Order = 20, DefaultEnabled = false)]
    internal sealed class UPilotSceneLoadAsyncTracePoint : UPilotResourceMethodTracePoint
    {
        protected override string PointId => UPilotResourceTracePointIds.SceneLoadAsync;
        protected override IEnumerable<MethodInfo> GetTargets() => UPilotResourceTraceTargets.SceneLoads(true);
    }

    [UPilotMonoHookPoint(UPilotResourceTracePointIds.SceneUnloadAsync, "UnloadSceneAsync", "scene",
        CategoryDisplayName = "场景加载", CategoryOrder = 700, Order = 30, DefaultEnabled = false)]
    internal sealed class UPilotSceneUnloadAsyncTracePoint : UPilotResourceMethodTracePoint
    {
        protected override string PointId => UPilotResourceTracePointIds.SceneUnloadAsync;
        protected override IEnumerable<MethodInfo> GetTargets() => UPilotResourceTraceTargets.SceneUnloads();
    }

    [UPilotMonoHookPoint(UPilotResourceTracePointIds.BundleLoadFile, "LoadFromFile", "assetBundle",
        CategoryDisplayName = "AssetBundle", CategoryOrder = 800, Order = 10, DefaultEnabled = false)]
    internal sealed class UPilotBundleLoadFileTracePoint : UPilotResourceMethodTracePoint
    {
        protected override string PointId => UPilotResourceTracePointIds.BundleLoadFile;
        protected override IEnumerable<MethodInfo> GetTargets() => UPilotResourceTraceTargets.BundleCreates("LoadFromFile");
    }

    [UPilotMonoHookPoint(UPilotResourceTracePointIds.BundleLoadFileAsync, "LoadFromFileAsync", "assetBundle",
        CategoryDisplayName = "AssetBundle", CategoryOrder = 800, Order = 20, DefaultEnabled = false)]
    internal sealed class UPilotBundleLoadFileAsyncTracePoint : UPilotResourceMethodTracePoint
    {
        protected override string PointId => UPilotResourceTracePointIds.BundleLoadFileAsync;
        protected override IEnumerable<MethodInfo> GetTargets() => UPilotResourceTraceTargets.BundleCreates("LoadFromFileAsync");
    }

    [UPilotMonoHookPoint(UPilotResourceTracePointIds.BundleLoadMemory, "LoadFromMemory", "assetBundle",
        CategoryDisplayName = "AssetBundle", CategoryOrder = 800, Order = 30, DefaultEnabled = false)]
    internal sealed class UPilotBundleLoadMemoryTracePoint : UPilotResourceMethodTracePoint
    {
        protected override string PointId => UPilotResourceTracePointIds.BundleLoadMemory;
        protected override IEnumerable<MethodInfo> GetTargets() => UPilotResourceTraceTargets.BundleCreates("LoadFromMemory");
    }

    [UPilotMonoHookPoint(UPilotResourceTracePointIds.BundleLoadMemoryAsync, "LoadFromMemoryAsync", "assetBundle",
        CategoryDisplayName = "AssetBundle", CategoryOrder = 800, Order = 40, DefaultEnabled = false)]
    internal sealed class UPilotBundleLoadMemoryAsyncTracePoint : UPilotResourceMethodTracePoint
    {
        protected override string PointId => UPilotResourceTracePointIds.BundleLoadMemoryAsync;
        protected override IEnumerable<MethodInfo> GetTargets() => UPilotResourceTraceTargets.BundleCreates("LoadFromMemoryAsync");
    }

    [UPilotMonoHookPoint(UPilotResourceTracePointIds.BundleLoadStream, "LoadFromStream", "assetBundle",
        CategoryDisplayName = "AssetBundle", CategoryOrder = 800, Order = 50, DefaultEnabled = false)]
    internal sealed class UPilotBundleLoadStreamTracePoint : UPilotResourceMethodTracePoint
    {
        protected override string PointId => UPilotResourceTracePointIds.BundleLoadStream;
        protected override IEnumerable<MethodInfo> GetTargets() => UPilotResourceTraceTargets.BundleCreates("LoadFromStream");

        protected override IEnumerable<string> CoverageGaps
        {
            get { yield return "共同入口不包含外层 Stream 校验；旧版仅覆盖通过安全检查的公开重载。"; }
        }
    }

    [UPilotMonoHookPoint(UPilotResourceTracePointIds.BundleLoadStreamAsync, "LoadFromStreamAsync", "assetBundle",
        CategoryDisplayName = "AssetBundle", CategoryOrder = 800, Order = 60, DefaultEnabled = false)]
    internal sealed class UPilotBundleLoadStreamAsyncTracePoint : UPilotResourceMethodTracePoint
    {
        protected override string PointId => UPilotResourceTracePointIds.BundleLoadStreamAsync;
        protected override IEnumerable<MethodInfo> GetTargets() => UPilotResourceTraceTargets.BundleCreates("LoadFromStreamAsync");

        protected override IEnumerable<string> CoverageGaps
        {
            get { yield return "共同入口不包含外层 Stream 校验；旧版仅覆盖通过安全检查的公开重载。"; }
        }
    }

    [UPilotMonoHookPoint(UPilotResourceTracePointIds.BundleLoadAsset, "LoadAsset", "assetBundle",
        CategoryDisplayName = "AssetBundle", CategoryOrder = 800, Order = 70, DefaultEnabled = false)]
    internal sealed class UPilotBundleLoadAssetTracePoint : UPilotResourceMethodTracePoint
    {
        protected override string PointId => UPilotResourceTracePointIds.BundleLoadAsset;
        protected override IEnumerable<MethodInfo> GetTargets() => UPilotResourceTraceTargets.Exact(typeof(AssetBundle), "LoadAsset", typeof(string), typeof(Type));
    }

    [UPilotMonoHookPoint(UPilotResourceTracePointIds.BundleLoadAssetAsync, "LoadAssetAsync", "assetBundle",
        CategoryDisplayName = "AssetBundle", CategoryOrder = 800, Order = 80, DefaultEnabled = false)]
    internal sealed class UPilotBundleLoadAssetAsyncTracePoint : UPilotResourceMethodTracePoint
    {
        protected override string PointId => UPilotResourceTracePointIds.BundleLoadAssetAsync;
        protected override IEnumerable<MethodInfo> GetTargets() => UPilotResourceTraceTargets.Exact(typeof(AssetBundle), "LoadAssetAsync", typeof(string), typeof(Type));
    }

    [UPilotMonoHookPoint(UPilotResourceTracePointIds.BundleUnload, "Unload", "assetBundle",
        CategoryDisplayName = "AssetBundle", CategoryOrder = 800, Order = 90, DefaultEnabled = false)]
    internal sealed class UPilotBundleUnloadTracePoint : UPilotResourceMethodTracePoint
    {
        protected override string PointId => UPilotResourceTracePointIds.BundleUnload;
        protected override IEnumerable<MethodInfo> GetTargets() => UPilotResourceTraceTargets.Exact(typeof(AssetBundle), "Unload", typeof(bool));
    }

    [UPilotMonoHookPoint(UPilotResourceTracePointIds.BundleUnloadAsync, "UnloadAsync", "assetBundle",
        CategoryDisplayName = "AssetBundle", CategoryOrder = 800, Order = 100, DefaultEnabled = false)]
    internal sealed class UPilotBundleUnloadAsyncTracePoint : UPilotResourceMethodTracePoint
    {
        protected override string PointId => UPilotResourceTracePointIds.BundleUnloadAsync;
        protected override IEnumerable<MethodInfo> GetTargets() => UPilotResourceTraceTargets.Exact(typeof(AssetBundle), "UnloadAsync", typeof(bool));
    }

    internal abstract class UPilotSceneEventTracePoint :
        UPilotMonoHookPointBase, IUPilotMonoHookExecutionPolicyProvider
    {
        protected abstract string PointId { get; }
        protected abstract string EventName { get; }
        public bool GuaranteesPassThrough => true;
        public bool SupportsInterception => false;
        public UPilotMonoHookExecutionMode ExecutionMode { get; set; } = UPilotMonoHookExecutionMode.PassThrough;

        protected void Observe(Scene scene, string before, string after)
        {
            if (!IsInstalled) return;
            UPilotTraceScope scope = null;
            try
            {
                string path = UPilotResourceTraceArguments.ScenePath(scene);
                scope = UPilotTraceScope.Begin(PointId,
                    "UnityEngine.SceneManagement.SceneManager." + EventName,
                    typeof(SceneManager).FullName, "event", path);
                if (scope == null) return;
                // Official events describe scene facts. Concurrent loads, Single
                // mode unloads and SetActiveScene prevent path/time attribution.
                scope.Event.parentSpanId = string.Empty;
                scope.Event.requestId = string.Empty;
                scope.Event.causality = "unattributed_event";
                scope.Event.scenePath = path;
                scope.Event.beforeValue = before;
                scope.Event.afterValue = after;
                scope.Event.result = "observed";
                scope.Complete(null, null);
            }
            catch (Exception exception)
            {
                UPilotTraceScope.ReportFailure("scene event " + PointId, exception);
            }
            finally { scope?.Complete(null, null); }
        }
    }

    [UPilotMonoHookPoint(UPilotResourceTracePointIds.SceneLoaded, "sceneLoaded", "scene",
        CategoryDisplayName = "场景加载", CategoryOrder = 700, Order = 40, DefaultEnabled = false)]
    internal sealed class UPilotSceneLoadedTracePoint : UPilotSceneEventTracePoint
    {
        protected override string PointId => UPilotResourceTracePointIds.SceneLoaded;
        protected override string EventName => "sceneLoaded";
        protected override void InstallCore(UPilotMonoHookContext context) => SceneManager.sceneLoaded += OnLoaded;
        protected override void UninstallCore(UPilotMonoHookContext context) => SceneManager.sceneLoaded -= OnLoaded;
        private void OnLoaded(Scene scene, LoadSceneMode mode) =>
            Observe(scene, string.Empty, "handle=" + scene.handle + ",mode=" + mode);
    }

    [UPilotMonoHookPoint(UPilotResourceTracePointIds.SceneUnloaded, "sceneUnloaded", "scene",
        CategoryDisplayName = "场景加载", CategoryOrder = 700, Order = 50, DefaultEnabled = false)]
    internal sealed class UPilotSceneUnloadedTracePoint : UPilotSceneEventTracePoint
    {
        protected override string PointId => UPilotResourceTracePointIds.SceneUnloaded;
        protected override string EventName => "sceneUnloaded";
        protected override void InstallCore(UPilotMonoHookContext context) => SceneManager.sceneUnloaded += OnUnloaded;
        protected override void UninstallCore(UPilotMonoHookContext context) => SceneManager.sceneUnloaded -= OnUnloaded;
        private void OnUnloaded(Scene scene) => Observe(scene, "handle=" + scene.handle, string.Empty);
    }

    [UPilotMonoHookPoint(UPilotResourceTracePointIds.SceneActiveChanged, "activeSceneChanged", "scene",
        CategoryDisplayName = "场景加载", CategoryOrder = 700, Order = 60, DefaultEnabled = false)]
    internal sealed class UPilotSceneActiveChangedTracePoint : UPilotSceneEventTracePoint
    {
        protected override string PointId => UPilotResourceTracePointIds.SceneActiveChanged;
        protected override string EventName => "activeSceneChanged";
        protected override void InstallCore(UPilotMonoHookContext context) =>
            SceneManager.activeSceneChanged += OnChanged;
        protected override void UninstallCore(UPilotMonoHookContext context) =>
            SceneManager.activeSceneChanged -= OnChanged;
        private void OnChanged(Scene previous, Scene current) =>
            Observe(current, "handle=" + previous.handle, "handle=" + current.handle);
    }
}

