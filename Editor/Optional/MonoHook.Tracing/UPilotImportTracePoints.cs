// -----------------------------------------------------------------------
// UPilot Editor - pass-through asset import tracing points.
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditor.AssetImporters;
using UnityEngine;

namespace CodingRiver.UPilot
{
    internal static class UPilotImportTracePointIds
    {
        internal const string Callbacks = "assetImport.callbacks";
        internal const string AllAssets = "assetImport.allAssets";
        internal const string ScriptedImporter = "assetImport.scriptedImporter";
        internal const string ImportAsset = "assetImport.importAsset";
        internal const string SaveAndReimport = "assetImport.saveAndReimport";
        internal const string Refresh = "assetImport.refresh";
        internal const string Batch = "assetImport.batch";
    }

    internal static class UPilotImportTraceTargets
    {
        private const BindingFlags StaticFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        private const BindingFlags InstanceFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private static readonly object CallbackMethodsLock = new object();
        private static readonly Dictionary<Type, Dictionary<string, MethodInfo>> CallbackMethods =
            new Dictionary<Type, Dictionary<string, MethodInfo>>();

        internal static MethodInfo InstanceDispatcher => FindInternal(
            "InvokeMethodIfAvailable", typeof(bool), typeof(object), typeof(string), typeof(object[]));

        internal static MethodInfo StaticDispatcher => FindInternal(
            "InvokeMethod", typeof(object), typeof(MethodInfo), typeof(object[]));

        internal static MethodInfo BatchDispatcher => FindInternal(
            "PostprocessAllAssets", typeof(void), typeof(string[]), typeof(string[]), typeof(string[]),
            typeof(string[]), typeof(string[]), typeof(bool));

        internal static MethodInfo ImportRequest => typeof(AssetDatabase).GetMethod(
            nameof(AssetDatabase.ImportAsset), StaticFlags, null,
            new[] { typeof(string), typeof(ImportAssetOptions) }, null);

        internal static MethodInfo SaveRequest => typeof(AssetImporter).GetMethod(
            nameof(AssetImporter.SaveAndReimport), InstanceFlags, null, Type.EmptyTypes, null);

        internal static IEnumerable<MethodInfo> RefreshRequests()
        {
            yield return typeof(AssetDatabase).GetMethod(
                nameof(AssetDatabase.Refresh), StaticFlags, null, Type.EmptyTypes, null);
            yield return typeof(AssetDatabase).GetMethod(
                nameof(AssetDatabase.Refresh), StaticFlags, null, new[] { typeof(ImportAssetOptions) }, null);
        }

        internal static MethodInfo ResolveInstanceCallback(object target, string methodName)
        {
            if (target == null || string.IsNullOrEmpty(methodName)) return null;
            // Match Unity's lookup, including its inherited/private message rules.
            var type = target.GetType();
            lock (CallbackMethodsLock)
            {
                if (!CallbackMethods.TryGetValue(type, out var methods))
                {
                    methods = new Dictionary<string, MethodInfo>(StringComparer.Ordinal);
                    CallbackMethods.Add(type, methods);
                }
                if (!methods.TryGetValue(methodName, out var method))
                {
                    method = type.GetMethod(methodName, InstanceFlags);
                    methods.Add(methodName, method);
                }
                return method;
            }
        }

        internal static bool IsAllAssetsCallback(MethodInfo method)
        {
            if (method == null || !method.IsStatic || method.ReturnType != typeof(void) ||
                method.ContainsGenericParameters || method.Name != "OnPostprocessAllAssets" ||
                method.DeclaringType == null || !typeof(AssetPostprocessor).IsAssignableFrom(method.DeclaringType))
                return false;

            var parameters = method.GetParameters();
            return (parameters.Length == 4 || parameters.Length == 5) &&
                   parameters.Take(4).All(parameter => parameter.ParameterType == typeof(string[])) &&
                   (parameters.Length == 4 || parameters[4].ParameterType == typeof(bool));
        }

        internal static IEnumerable<MethodInfo> ScriptedImporterOverrides(IEnumerable<Type> types)
        {
            var seen = new HashSet<MethodInfo>();
            foreach (var type in types ?? Enumerable.Empty<Type>())
            {
                if (type == null || !type.IsClass || type.IsAbstract || type.ContainsGenericParameters ||
                    !typeof(ScriptedImporter).IsAssignableFrom(type)) continue;

                var method = type.GetMethod("OnImportAsset", InstanceFlags, null,
                    new[] { typeof(AssetImportContext) }, null);
                // An inherited lookup can return a different MethodInfo for each
                // ReflectedType. Bind the actual declaring method before deduplication.
                method = method?.DeclaringType?.GetMethod("OnImportAsset", InstanceFlags | BindingFlags.DeclaredOnly,
                    null, new[] { typeof(AssetImportContext) }, null);
                if (method != null && method.ReturnType == typeof(void) && !method.IsAbstract &&
                    !method.ContainsGenericParameters && seen.Add(method))
                    yield return method;
            }
        }

        internal static string Signature(MethodInfo method)
        {
            return method.DeclaringType?.FullName + "." + method.Name + "(" +
                   string.Join(",", method.GetParameters().Select(parameter => parameter.ParameterType.FullName)) + ")";
        }

        internal static void SetBatchPaths(UPilotMonoHookEvent record, object[] arguments, bool dispatcher)
        {
            if (record == null || arguments == null) return;
            int deletedIndex = dispatcher ? 2 : 1;
            int movedIndex = dispatcher ? 3 : 2;
            int oldIndex = dispatcher ? 4 : 3;
            record.assetPaths = CopyPaths(arguments, 0);
            record.deletedAssetPaths = CopyPaths(arguments, deletedIndex);
            record.movedAssetPaths = CopyPaths(arguments, movedIndex);
            record.oldAssetPaths = CopyPaths(arguments, oldIndex);
            int reloadIndex = dispatcher ? 5 : 4;
            var details = new BatchDetails
            {
                importedAssetCount = record.assetPaths.Length,
                deletedAssetCount = record.deletedAssetPaths.Length,
                movedAssetCount = record.movedAssetPaths.Length,
                oldAssetCount = record.oldAssetPaths.Length,
                hasAddedAssetCount = dispatcher,
                addedAssetCount = dispatcher && arguments.Length > 1 && arguments[1] is string[] added ? added.Length : 0,
                hasDidDomainReload = arguments.Length > reloadIndex && arguments[reloadIndex] is bool,
            };
            if (details.hasDidDomainReload) details.didDomainReload = (bool)arguments[reloadIndex];
            record.beforeValue = JsonUtility.ToJson(details);
        }

        [Serializable]
        internal sealed class BatchDetails
        {
            public int importedAssetCount;
            public int deletedAssetCount;
            public int movedAssetCount;
            public int oldAssetCount;
            public bool hasAddedAssetCount;
            public int addedAssetCount;
            public bool hasDidDomainReload;
            public bool didDomainReload;
        }

        [Serializable]
        internal sealed class ImportRequestDetails
        {
            public string options;
            public int optionsValue;
        }

        internal static void SetImportOptions(UPilotMonoHookEvent record, object[] arguments, int index)
        {
            if (record == null || arguments == null || arguments.Length <= index ||
                !(arguments[index] is ImportAssetOptions options)) return;
            record.beforeValue = JsonUtility.ToJson(new ImportRequestDetails
            {
                options = options.ToString(), optionsValue = (int)options,
            });
        }

        private static string[] CopyPaths(object[] arguments, int index)
        {
            return index < arguments.Length && arguments[index] is string[] paths
                ? (string[])paths.Clone() : Array.Empty<string>();
        }

        private static MethodInfo FindInternal(string name, Type returnType, params Type[] parameters)
        {
            var type = typeof(AssetDatabase).Assembly.GetType("UnityEditor.AssetPostprocessingInternal", false);
            var method = type?.GetMethod(name, StaticFlags, null, parameters, null);
            return method != null && !method.IsGenericMethod && method.ReturnType == returnType ? method : null;
        }
    }

    [UPilotMonoHookPoint(UPilotImportTracePointIds.Callbacks, "AssetPostprocessor 回调", "assetImport",
        CategoryDisplayName = "资源导入", CategoryOrder = 500, Order = 10, DefaultEnabled = false)]
    internal sealed class UPilotAssetImportCallbacksTracePoint : UPilotTraceMethodPointBase
    {
        protected override string PointId => UPilotImportTracePointIds.Callbacks;
        protected override IEnumerable<MethodInfo> GetTargets()
        {
            yield return UPilotImportTraceTargets.InstanceDispatcher;
        }

        protected override IEnumerable<string> CoverageGaps => new[]
        {
            "带返回值的泛型回调分发（如 OnAssignMaterialModel）未覆盖。",
            "仅覆盖完成安装的当前进程；未确认的 Import Worker 不计入覆盖。",
        };

        protected override UPilotTraceScope OnEnter(UPilotTraceInvocation invocation)
        {
            var arguments = invocation.Arguments;
            if (arguments == null || arguments.Length != 3 || !(arguments[0] is AssetPostprocessor processor))
                return null;
            var method = UPilotImportTraceTargets.ResolveInstanceCallback(processor, arguments[1] as string);
            if (method == null) return null;
            return UPilotTraceScope.Begin(PointId, UPilotImportTraceTargets.Signature(method),
                processor.GetType().FullName, "callback", processor.assetPath);
        }
    }

    [UPilotMonoHookPoint(UPilotImportTracePointIds.AllAssets, "OnPostprocessAllAssets 回调", "assetImport",
        CategoryDisplayName = "资源导入", CategoryOrder = 500, Order = 20, DefaultEnabled = false)]
    internal sealed class UPilotAssetImportAllAssetsTracePoint : UPilotTraceMethodPointBase
    {
        protected override string PointId => UPilotImportTracePointIds.AllAssets;
        protected override IEnumerable<MethodInfo> GetTargets()
        {
            yield return UPilotImportTraceTargets.StaticDispatcher;
        }

        protected override UPilotTraceScope OnEnter(UPilotTraceInvocation invocation)
        {
            var arguments = invocation.Arguments;
            if (arguments == null || arguments.Length != 2 || !(arguments[0] is MethodInfo method) ||
                !UPilotImportTraceTargets.IsAllAssetsCallback(method)) return null;
            var scope = UPilotTraceScope.Begin(PointId, UPilotImportTraceTargets.Signature(method),
                method.DeclaringType?.FullName, "callback");
            UPilotImportTraceTargets.SetBatchPaths(scope?.Event, arguments[1] as object[], false);
            return scope;
        }
    }

    [UPilotMonoHookPoint(UPilotImportTracePointIds.ScriptedImporter, "ScriptedImporter.OnImportAsset", "assetImport",
        CategoryDisplayName = "资源导入", CategoryOrder = 500, Order = 30, DefaultEnabled = false)]
    internal sealed class UPilotScriptedImporterTracePoint : UPilotTraceMethodPointBase
    {
        protected override string PointId => UPilotImportTracePointIds.ScriptedImporter;
        protected override IEnumerable<MethodInfo> GetTargets() =>
            UPilotImportTraceTargets.ScriptedImporterOverrides(TypeCache.GetTypesDerivedFrom<ScriptedImporter>());

        protected override IEnumerable<string> CoverageGaps => new[]
        {
            "仅覆盖当前已加载且通过安全检查的实际 OnImportAsset 实现；不修改基类抽象方法。",
            "仅覆盖完成安装的当前进程；未确认的 Import Worker 不计入覆盖。",
        };

        protected override UPilotTraceScope OnEnter(UPilotTraceInvocation invocation)
        {
            var context = invocation.Arguments != null && invocation.Arguments.Length > 0
                ? invocation.Arguments[0] as AssetImportContext : null;
            return UPilotTraceScope.Begin(invocation, "callback", context?.assetPath);
        }
    }

    [UPilotMonoHookPoint(UPilotImportTracePointIds.ImportAsset, "AssetDatabase.ImportAsset", "assetImport",
        CategoryDisplayName = "资源导入", CategoryOrder = 500, Order = 40, DefaultEnabled = false)]
    internal sealed class UPilotImportAssetRequestTracePoint : UPilotTraceMethodPointBase
    {
        protected override string PointId => UPilotImportTracePointIds.ImportAsset;
        protected override IEnumerable<MethodInfo> GetTargets()
        {
            // The one-argument overload forwards here; do not trace that wrapper twice.
            yield return UPilotImportTraceTargets.ImportRequest;
        }

        protected override UPilotTraceScope OnEnter(UPilotTraceInvocation invocation)
        {
            var scope = UPilotTraceScope.Begin(invocation, "api", invocation.Arguments != null && invocation.Arguments.Length > 0
                ? invocation.Arguments[0] as string : null, true);
            UPilotImportTraceTargets.SetImportOptions(scope.Event, invocation.Arguments, 1);
            return scope;
        }
    }

    [UPilotMonoHookPoint(UPilotImportTracePointIds.SaveAndReimport, "AssetImporter.SaveAndReimport", "assetImport",
        CategoryDisplayName = "资源导入", CategoryOrder = 500, Order = 50, DefaultEnabled = false)]
    internal sealed class UPilotSaveAndReimportTracePoint : UPilotTraceMethodPointBase
    {
        protected override string PointId => UPilotImportTracePointIds.SaveAndReimport;
        protected override IEnumerable<MethodInfo> GetTargets()
        {
            yield return UPilotImportTraceTargets.SaveRequest;
        }

        protected override UPilotTraceScope OnEnter(UPilotTraceInvocation invocation) =>
            UPilotTraceScope.Begin(invocation, "api", (invocation.Target as AssetImporter)?.assetPath, true);
    }

    [UPilotMonoHookPoint(UPilotImportTracePointIds.Refresh, "AssetDatabase.Refresh", "assetImport",
        CategoryDisplayName = "资源导入", CategoryOrder = 500, Order = 60, DefaultEnabled = false)]
    internal sealed class UPilotAssetRefreshTracePoint : UPilotTraceMethodPointBase
    {
        protected override string PointId => UPilotImportTracePointIds.Refresh;
        protected override IEnumerable<MethodInfo> GetTargets() => UPilotImportTraceTargets.RefreshRequests();
        protected override UPilotTraceScope OnEnter(UPilotTraceInvocation invocation)
        {
            var scope = UPilotTraceScope.Begin(invocation, "api", null, true);
            UPilotImportTraceTargets.SetImportOptions(scope.Event, invocation.Arguments, 0);
            return scope;
        }
    }

    [UPilotMonoHookPoint(UPilotImportTracePointIds.Batch, "资源导入批次", "assetImport",
        CategoryDisplayName = "资源导入", CategoryOrder = 500, Order = 70, DefaultEnabled = false)]
    internal sealed class UPilotAssetImportBatchTracePoint : UPilotTraceMethodPointBase
    {
        protected override string PointId => UPilotImportTracePointIds.Batch;
        protected override IEnumerable<MethodInfo> GetTargets()
        {
            yield return UPilotImportTraceTargets.BatchDispatcher;
        }

        protected override UPilotTraceScope OnEnter(UPilotTraceInvocation invocation)
        {
            var scope = UPilotTraceScope.Begin(invocation, "batch");
            UPilotImportTraceTargets.SetBatchPaths(scope?.Event, invocation.Arguments, true);
            return scope;
        }
    }
}
