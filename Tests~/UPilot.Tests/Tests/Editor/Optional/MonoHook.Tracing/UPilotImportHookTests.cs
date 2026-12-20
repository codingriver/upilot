// SPDX-License-Identifier: MIT
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Tests
{
    /// <summary>Installs the real Unity dispatch/request entries against owned, temporary inputs.</summary>
    public sealed class UPilotImportHookTests
    {
        private static Type _processorType;
        private static AssetPostprocessor _ownedProcessor;
        private static object[] _ownedStaticArguments;
        private static string _ownedPath;
        private static Exception _callbackError;
        private static bool _createNestedRequest;
        private static int _callbackCalls;
        private UPilotTracerSettings _settings;
        private string _savedSettings;

        [OneTimeSetUp]
        public void CreateRuntimeOnlyOwnedProcessor()
        {
            var name = new AssemblyName("UPilot.ImportHook.Owned." + Guid.NewGuid().ToString("N"));
            var module = AppDomain.CurrentDomain.DefineDynamicAssembly(name, AssemblyBuilderAccess.Run)
                .DefineDynamicModule(name.Name);
            var type = module.DefineType("OwnedImportHookProcessor", TypeAttributes.Public, typeof(AssetPostprocessor));
            type.DefineDefaultConstructor(MethodAttributes.Public);
            var instance = type.DefineMethod("OnPreprocessAsset", MethodAttributes.Public, typeof(void), Type.EmptyTypes);
            var il = instance.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, typeof(UPilotImportHookTests).GetMethod(nameof(OwnedInstanceCallback)));
            il.Emit(OpCodes.Ret);
            var allAssets = type.DefineMethod("OnPostprocessAllAssets", MethodAttributes.Public | MethodAttributes.Static,
                typeof(void), new[] { typeof(string[]), typeof(string[]), typeof(string[]), typeof(string[]), typeof(bool) });
            il = allAssets.GetILGenerator();
            for (int index = 0; index < 5; index++) il.Emit(OpCodes.Ldarg, index);
            il.Emit(OpCodes.Call, typeof(UPilotImportHookTests).GetMethod(nameof(OwnedAllAssetsCallback)));
            il.Emit(OpCodes.Ret);
            _processorType = type.CreateType();
        }

        [SetUp]
        public void SetUp()
        {
            _settings = UPilotTracerSettings.instance;
            _savedSettings = JsonUtility.ToJson(_settings);
            _settings.EnsureDefaults();
            _settings.masterEnabled = true;
            _settings.autoInjectEnabled = false;
            _settings.autoApplyOnEditorLoad = false;
            _settings.autoApplyOnPlayMode = false;
            _settings.globalFilterProfileId = UPilotTraceFilterProfileIds.None;
            _settings.pointFilterOverridesEnabled = false;
            _settings.enableIngressBudget = false;
            _settings.enablePerObjectRateLimit = false;
            _settings.suppressDuplicateEvents = false;
            _settings.suppressUnchangedValues = false;
            _settings.logEventsToConsole = false;
            _settings.stackTraceCaptureMode = UPilotStackTraceCaptureMode.Disabled;
            _settings.maxEventsPerSecond = 10000;
            _ownedPath = "Assets/__UPilotImportHook_" + Guid.NewGuid().ToString("N") + ".asset";
            _ownedProcessor = (AssetPostprocessor)Activator.CreateInstance(_processorType);
            _ownedProcessor.assetPath = _ownedPath;
            _ownedStaticArguments = null;
            _callbackError = null;
            _createNestedRequest = false;
            _callbackCalls = 0;
            UPilotMonoHookTelemetry.Clear();
        }

        [TearDown]
        public void TearDown()
        {
            // The runtime-only processor remains inert outside this fixture's owned invocation.
            _ownedProcessor = null;
            _ownedStaticArguments = null;
            _callbackError = null;
            _createNestedRequest = false;
            UPilotTraceScope.Reset();
            UPilotMonoHookTelemetry.Clear();
            JsonUtility.FromJsonOverwrite(_savedSettings, _settings);
        }

        [Test]
        public void RealInstanceDispatcherSkipsMissingMessagesAndCapturesActualCallbackAndNestedRequest()
        {
            var target = UPilotImportTraceTargets.InstanceDispatcher;
            var provider = new UPilotAssetImportCallbacksTracePoint();
            var context = Context();
            try
            {
                InstallOrIgnore(provider, target, context);
                var absent = target.Invoke(null, new object[] { _ownedProcessor, "OnPostprocessTexture", Array.Empty<object>() });
                Assert.That(absent, Is.EqualTo(false));
                Assert.That(UPilotMonoHookTelemetry.Snapshot(2048), Is.Empty, "An unimplemented message must not create a callback event.");
                _createNestedRequest = true;
                var implemented = target.Invoke(null, new object[] { _ownedProcessor, "OnPreprocessAsset", Array.Empty<object>() });
                Assert.That(implemented, Is.EqualTo(true));
                Assert.That(_callbackCalls, Is.EqualTo(1), "Pass-through must invoke the actual processor once.");
                var events = UPilotMonoHookTelemetry.Snapshot(2048);
                var callback = events.Single(value => value.pointId == UPilotImportTracePointIds.Callbacks);
                AssertCallbackIdentity(callback, "OnPreprocessAsset");
                Assert.That(callback.phase, Is.EqualTo("returned"));
                Assert.That(callback.assetPath, Is.EqualTo(_ownedPath));
                var request = events.Single(value => value.pointId == UPilotImportTracePointIds.ImportAsset);
                Assert.That(request.parentSpanId, Is.EqualTo(callback.spanId));
                Assert.That(request.requestId, Is.Not.Null.And.Not.Empty);
                Assert.That(UPilotTraceScope.Current, Is.Null);
                Assert.That(UPilotMonoHookTelemetry.GetSummary().rows.Single(row =>
                    row.pointId == UPilotImportTracePointIds.Callbacks).nestedImportRequestCount, Is.EqualTo(1));
            }
            finally { Uninstall(provider, context); }
        }

        [Test]
        public void RealInstanceDispatcherPreservesOwnedCallbackExceptionChain()
        {
            var target = UPilotImportTraceTargets.InstanceDispatcher;
            var provider = new UPilotAssetImportCallbacksTracePoint();
            var context = Context();
            try
            {
                InstallOrIgnore(provider, target, context);
                _callbackError = new InvalidOperationException("owned instance callback failure");
                var error = Assert.Throws<TargetInvocationException>(() => target.Invoke(null,
                    new object[] { _ownedProcessor, "OnPreprocessAsset", Array.Empty<object>() }));
                Assert.That(error.GetBaseException(), Is.SameAs(_callbackError));
                Assert.That(_callbackCalls, Is.EqualTo(1));
                var callback = UPilotMonoHookTelemetry.Snapshot(2048).Single(value => value.pointId == UPilotImportTracePointIds.Callbacks);
                AssertCallbackIdentity(callback, "OnPreprocessAsset");
                Assert.That(callback.phase, Is.EqualTo("exception"));
                Assert.That(callback.exceptionType, Is.EqualTo(error.InnerException.GetType().FullName));
                Assert.That(callback.exceptionStackTrace, Does.Contain(_callbackError.Message));
                Assert.That(UPilotTraceScope.Current, Is.Null);
            }
            finally { Uninstall(provider, context); }
        }

        [Test]
        public void RealStaticDispatcherPreservesOwnedArgumentsAndCallbackIdentity()
        {
            var target = UPilotImportTraceTargets.StaticDispatcher;
            var provider = new UPilotAssetImportAllAssetsTracePoint();
            var context = Context();
            _ownedStaticArguments = new object[]
            {
                new[] { _ownedPath }, new[] { _ownedPath + ".deleted" },
                new[] { _ownedPath + ".moved" }, new[] { _ownedPath + ".old" }, true,
            };
            try
            {
                InstallOrIgnore(provider, target, context);
                var method = _processorType.GetMethod("OnPostprocessAllAssets");
                Assert.That(target.Invoke(null, new object[] { method, _ownedStaticArguments }), Is.Null);
                Assert.That(_callbackCalls, Is.EqualTo(1));
                var callback = UPilotMonoHookTelemetry.Snapshot(2048).Single(value => value.pointId == UPilotImportTracePointIds.AllAssets);
                AssertCallbackIdentity(callback, "OnPostprocessAllAssets");
                Assert.That(callback.assetPaths, Is.EqualTo(_ownedStaticArguments[0]));
                Assert.That(callback.deletedAssetPaths, Is.EqualTo(_ownedStaticArguments[1]));
                Assert.That(callback.movedAssetPaths, Is.EqualTo(_ownedStaticArguments[2]));
                Assert.That(callback.oldAssetPaths, Is.EqualTo(_ownedStaticArguments[3]));
                Assert.That(callback.assetPaths, Is.Not.SameAs(_ownedStaticArguments[0]));
                var details = JsonUtility.FromJson<UPilotImportTraceTargets.BatchDetails>(callback.beforeValue);
                Assert.That(details.hasDidDomainReload, Is.True);
                Assert.That(details.didDomainReload, Is.True);
                Assert.That(details.hasAddedAssetCount, Is.False);
                Assert.That(UPilotTraceScope.Current, Is.Null);
            }
            finally { Uninstall(provider, context); }
        }

        [Test]
        public void RealStaticDispatcherPreservesOwnedCallbackExceptionChain()
        {
            var target = UPilotImportTraceTargets.StaticDispatcher;
            var provider = new UPilotAssetImportAllAssetsTracePoint();
            var context = Context();
            _ownedStaticArguments = new object[] { new[] { _ownedPath }, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), false };
            try
            {
                InstallOrIgnore(provider, target, context);
                _callbackError = new InvalidOperationException("owned static callback failure");
                var method = _processorType.GetMethod("OnPostprocessAllAssets");
                var error = Assert.Throws<TargetInvocationException>(() => target.Invoke(null, new object[] { method, _ownedStaticArguments }));
                Assert.That(error.GetBaseException(), Is.SameAs(_callbackError));
                Assert.That(_callbackCalls, Is.EqualTo(1));
                var callback = UPilotMonoHookTelemetry.Snapshot(2048).Single(value => value.pointId == UPilotImportTracePointIds.AllAssets);
                AssertCallbackIdentity(callback, "OnPostprocessAllAssets");
                Assert.That(callback.exceptionType, Is.EqualTo(error.InnerException.GetType().FullName));
                Assert.That(callback.exceptionStackTrace, Does.Contain(_callbackError.Message));
                Assert.That(UPilotTraceScope.Current, Is.Null);
            }
            finally { Uninstall(provider, context); }
        }

        [Test]
        public void RealImportAssetCapturesOneOwnedTemporaryFileRequestAndItsOptions()
        {
            var provider = new UPilotImportAssetRequestTracePoint();
            var context = Context();
            string assetPath = "Assets/__UPilotImportHook_" + Guid.NewGuid().ToString("N") + ".txt";
            string fullPath = Path.Combine(Application.dataPath, Path.GetFileName(assetPath));
            bool ownsFile = false;
            const string content = "UPilot owned import hook probe";
            const ImportAssetOptions options = ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport;
            try
            {
                InstallOrIgnore(provider, UPilotImportTraceTargets.ImportRequest, context);
                Assert.That(File.Exists(fullPath) || File.Exists(fullPath + ".meta"), Is.False,
                    "The unique temporary asset and metadata paths must be unoccupied.");
                ownsFile = true;
                File.WriteAllText(fullPath, content);
                AssetDatabase.ImportAsset(assetPath, options);
                var imported = AssetDatabase.LoadAssetAtPath<TextAsset>(assetPath);
                Assert.That(imported, Is.Not.Null, "The real Unity import must finish, beyond observing its API request.");
                Assert.That(imported.text, Is.EqualTo(content));
                var request = UPilotMonoHookTelemetry.Snapshot(2048).Single(value =>
                    value.pointId == UPilotImportTracePointIds.ImportAsset && value.assetPath == assetPath);
                Assert.That(request.phase, Is.EqualTo("returned"));
                Assert.That(request.observationSource, Is.EqualTo("api"));
                Assert.That(request.requestId, Is.Not.Null.And.Not.Empty);
                Assert.That(request.methodSignature, Does.Contain("ImportAsset"));
                var details = JsonUtility.FromJson<UPilotImportTraceTargets.ImportRequestDetails>(request.beforeValue);
                Assert.That(details.optionsValue, Is.EqualTo((int)options));
            }
            finally
            {
                try { Uninstall(provider, context); }
                finally
                {
                    // This path is created and owned by this one test; no project-wide refresh.
                    if (ownsFile && (File.Exists(fullPath) || File.Exists(fullPath + ".meta")))
                    {
                        if (!AssetDatabase.DeleteAsset(assetPath))
                        {
                            if (File.Exists(fullPath)) File.Delete(fullPath);
                            if (File.Exists(fullPath + ".meta")) File.Delete(fullPath + ".meta");
                        }
                    }
                }
            }
        }

        // Public bridges are called by the owned runtime assembly only. Other processors
        // or later Unity imports cannot activate the test's nested request/error behavior.
        public static void OwnedInstanceCallback(AssetPostprocessor processor)
        {
            if (!ReferenceEquals(processor, _ownedProcessor)) return;
            ExecuteOwnedBody();
        }

        public static void OwnedAllAssetsCallback(string[] imported, string[] deleted, string[] moved, string[] old, bool didDomainReload)
        {
            if (_ownedStaticArguments == null || !ReferenceEquals(imported, _ownedStaticArguments[0])) return;
            Assert.That(deleted, Is.SameAs(_ownedStaticArguments[1]));
            Assert.That(moved, Is.SameAs(_ownedStaticArguments[2]));
            Assert.That(old, Is.SameAs(_ownedStaticArguments[3]));
            Assert.That(didDomainReload, Is.EqualTo(_ownedStaticArguments[4]));
            ExecuteOwnedBody();
        }

        private static void ExecuteOwnedBody()
        {
            _callbackCalls++;
            if (_createNestedRequest)
            {
                // Exercise causality only; no recursive native import is dispatched.
                var request = UPilotTraceScope.Begin(new UPilotTraceInvocation(UPilotImportTracePointIds.ImportAsset,
                    UPilotImportTraceTargets.ImportRequest, null, new object[] { _ownedPath, ImportAssetOptions.Default }),
                    "api", _ownedPath, true);
                try { Assert.That(request.Parent, Is.Not.Null); }
                finally { request.Complete(); }
            }
            if (_callbackError != null) throw _callbackError;
        }

        private static void AssertCallbackIdentity(UPilotMonoHookEvent value, string method)
        {
            Assert.That(value.targetType, Is.EqualTo(_processorType.FullName));
            Assert.That(value.methodSignature, Does.StartWith(_processorType.FullName + "." + method + "("));
            Assert.That(value.observationSource, Is.EqualTo("callback"));
            Assert.That(value.spanId, Is.Not.Null.And.Not.Empty);
        }

        private static UPilotMonoHookContext Context() =>
            new UPilotMonoHookContext(new UPilotMonoHookFactory(), new UPilotMonoHookEventSink(), Application.unityVersion);

        private static void InstallOrIgnore(UPilotTraceMethodPointBase provider, MethodInfo target, UPilotMonoHookContext context)
        {
            if (!UPilotTraceMethodPointBase.Validate(target, out var reason))
                Assert.Ignore("Real Unity import entry is unsupported by its installation gate: " + reason);
            var support = provider.CheckSupport(context);
            if (!support.IsSupported) Assert.Ignore("Real Unity import provider is unsupported: " + support.Message);
            var result = provider.Install(context);
            Assert.That(result.Success, Is.True, result.Message);
            Assert.That(provider.IsInstalled, Is.True);
        }

        private static void Uninstall(UPilotTraceMethodPointBase provider, UPilotMonoHookContext context)
        {
            var result = provider.Uninstall(context);
            Assert.That(result.Success, Is.True, result.Message);
            Assert.That(provider.IsInstalled, Is.False);
        }
    }
}
