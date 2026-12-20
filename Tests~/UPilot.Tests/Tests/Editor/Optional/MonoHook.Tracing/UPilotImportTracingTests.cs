// -----------------------------------------------------------------------
// UPilot Editor tests - import target resolution and causal request scopes.
// These tests do not install Hooks or declare import processors in the project.
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.AssetImporters;
using UnityEngine;

namespace CodingRiver.UPilot.Tests
{
    public sealed class UPilotImportTracingTests
    {
        private class CallbackParent
        {
            protected void OnPreprocessAsset() { }
            private void PrivateMessage() { }
        }

        private sealed class CallbackChild : CallbackParent { }

        private static Type _runtimeProcessor;
        private static Type _runtimeImporter;
        private static Type _runtimeInheritedImporter;

        [OneTimeSetUp]
        public void CreateRuntimeOnlyTypes()
        {
            var name = new AssemblyName("UPilot.ImportTracing.SemanticTests." + Guid.NewGuid().ToString("N"));
            var module = AppDomain.CurrentDomain.DefineDynamicAssembly(name, AssemblyBuilderAccess.Run)
                .DefineDynamicModule(name.Name);

            var processor = module.DefineType("RuntimeProcessor", TypeAttributes.Public, typeof(AssetPostprocessor));
            var callback = processor.DefineMethod("OnPostprocessAllAssets", MethodAttributes.Public | MethodAttributes.Static,
                typeof(void), new[] { typeof(string[]), typeof(string[]), typeof(string[]), typeof(string[]), typeof(bool) });
            callback.GetILGenerator().Emit(OpCodes.Ret);
            _runtimeProcessor = processor.CreateType();

            var importer = module.DefineType("RuntimeImporter", TypeAttributes.Public, typeof(ScriptedImporter));
            var import = importer.DefineMethod("OnImportAsset", MethodAttributes.Public | MethodAttributes.Virtual,
                typeof(void), new[] { typeof(AssetImportContext) });
            var importIl = import.GetILGenerator();
            for (int i = 0; i < 12; i++) importIl.Emit(OpCodes.Nop);
            importIl.Emit(OpCodes.Ret);
            importer.DefineMethodOverride(import, typeof(ScriptedImporter).GetMethod("OnImportAsset"));
            _runtimeImporter = importer.CreateType();
            _runtimeInheritedImporter = module.DefineType("RuntimeInheritedImporter", TypeAttributes.Public,
                _runtimeImporter).CreateType();
        }

        [Test]
        public void CentralTargetsResolveOnlyTheirExactNonGenericSignatures()
        {
            var instance = UPilotImportTraceTargets.InstanceDispatcher;
            var allAssets = UPilotImportTraceTargets.StaticDispatcher;
            var batch = UPilotImportTraceTargets.BatchDispatcher;
            Assert.That(instance, Is.Not.Null);
            Assert.That(instance.IsGenericMethod, Is.False);
            Assert.That(instance.ReturnType, Is.EqualTo(typeof(bool)));
            Assert.That(instance.GetParameters().Select(parameter => parameter.ParameterType),
                Is.EqualTo(new[] { typeof(object), typeof(string), typeof(object[]) }));
            Assert.That(allAssets.GetParameters().Select(parameter => parameter.ParameterType),
                Is.EqualTo(new[] { typeof(MethodInfo), typeof(object[]) }));
            Assert.That(batch.GetParameters().Select(parameter => parameter.ParameterType),
                Is.EqualTo(new[] { typeof(string[]), typeof(string[]), typeof(string[]), typeof(string[]), typeof(string[]), typeof(bool) }));
        }

        [Test]
        public void InstanceResolutionPreservesUnityInheritanceAndMissingMessageRules()
        {
            var target = new CallbackChild();
            var callback = UPilotImportTraceTargets.ResolveInstanceCallback(target, "OnPreprocessAsset");
            Assert.That(callback, Is.Not.Null);
            Assert.That(callback.DeclaringType, Is.EqualTo(typeof(CallbackParent)));
            Assert.That(UPilotImportTraceTargets.ResolveInstanceCallback(target, "PrivateMessage"), Is.Null);
            Assert.That(UPilotImportTraceTargets.ResolveInstanceCallback(target, "MissingMessage"), Is.Null);
            Assert.That(UPilotImportTraceTargets.ResolveInstanceCallback(null, "OnPreprocessAsset"), Is.Null);
        }

        [Test]
        public void StaticDispatcherFilterAcceptsOnlyActualAllAssetsMessageShapes()
        {
            var callback = _runtimeProcessor.GetMethod("OnPostprocessAllAssets");
            Assert.That(UPilotImportTraceTargets.IsAllAssetsCallback(callback), Is.True);
            Assert.That(UPilotImportTraceTargets.IsAllAssetsCallback(
                typeof(UPilotImportTracingTests).GetMethod(nameof(UnrelatedStaticCallback), BindingFlags.NonPublic | BindingFlags.Static)),
                Is.False);
            Assert.That(UPilotImportTraceTargets.IsAllAssetsCallback(
                typeof(AssetPostprocessor).GetMethod(nameof(AssetPostprocessor.GetVersion))), Is.False);
            Assert.That(UPilotImportTraceTargets.IsAllAssetsCallback(null), Is.False);
        }

        [Test]
        public void ScriptedImporterDiscoveryDeduplicatesAnInheritedActualOverride()
        {
            var methods = UPilotImportTraceTargets.ScriptedImporterOverrides(new[]
            {
                typeof(ScriptedImporter), typeof(AssetImporter), _runtimeImporter, _runtimeInheritedImporter, null,
            }).ToArray();
            Assert.That(methods, Has.Length.EqualTo(1));
            Assert.That(methods[0].DeclaringType, Is.EqualTo(_runtimeImporter));
            Assert.That(methods[0].ReflectedType, Is.EqualTo(_runtimeImporter));
            Assert.That(methods[0].IsAbstract, Is.False);
            Assert.That(methods[0].Name, Is.EqualTo("OnImportAsset"));
            var childFirst = UPilotImportTraceTargets.ScriptedImporterOverrides(new[]
                { _runtimeInheritedImporter, _runtimeImporter, _runtimeInheritedImporter }).ToArray();
            Assert.That(childFirst, Has.Length.EqualTo(1));
            Assert.That(childFirst[0], Is.EqualTo(methods[0]));
            Assert.That(childFirst[0].ReflectedType, Is.EqualTo(_runtimeImporter));
            var childOnly = UPilotImportTraceTargets.ScriptedImporterOverrides(new[] { _runtimeInheritedImporter }).Single();
            Assert.That(childOnly, Is.EqualTo(methods[0]));
            Assert.That(childOnly.ReflectedType, Is.EqualTo(_runtimeImporter));
        }

        [Test]
        public void ImportRequestUsesTheSharedTwoArgumentEntryOnly()
        {
            var target = UPilotImportTraceTargets.ImportRequest;
            Assert.That(target, Is.Not.Null);
            Assert.That(target.GetParameters().Select(parameter => parameter.ParameterType),
                Is.EqualTo(new[] { typeof(string), typeof(ImportAssetOptions) }));
            Assert.That(UPilotImportTraceTargets.SaveRequest.GetParameters(), Is.Empty);
        }

        [Test]
        public void RefreshCannotBypassTheExistingSafetyGate()
        {
            var targets = UPilotImportTraceTargets.RefreshRequests().ToArray();
            bool anySafe = targets.Any(target => UPilotTraceMethodPointBase.Validate(target, out _));
            var support = new UPilotAssetRefreshTracePoint().CheckSupport(UPilotMonoHookRegistry.Instance.Context);
            Assert.That(support.IsSupported, Is.EqualTo(anySafe));
            if (!anySafe) Assert.That(support.Message, Is.Not.Empty);
        }

        [Test]
        public void BatchSnapshotMapsTheExtraAddedArgumentAndPreservesOriginalArrays()
        {
            var imported = new[] { "Assets/Imported.png" };
            var added = new[] { "Assets/Added.png" };
            var deleted = new[] { "Assets/Deleted.png" };
            var moved = new[] { "Assets/New.png" };
            var old = new[] { "Assets/Old.png" };
            var record = new UPilotMonoHookEvent();
            UPilotImportTraceTargets.SetBatchPaths(record,
                new object[] { imported, added, deleted, moved, old, false }, true);
            Assert.That(record.assetPaths, Is.EqualTo(imported));
            Assert.That(record.deletedAssetPaths, Is.EqualTo(deleted));
            Assert.That(record.movedAssetPaths, Is.EqualTo(moved));
            Assert.That(record.oldAssetPaths, Is.EqualTo(old));
            imported[0] = "Assets/Changed.png";
            deleted[0] = "Assets/ChangedDeleted.png";
            Assert.That(record.assetPaths[0], Is.EqualTo("Assets/Imported.png"));
            Assert.That(record.deletedAssetPaths[0], Is.EqualTo("Assets/Deleted.png"));
        }

        [Test]
        public void StaticCallbackSnapshotUsesItsFourArrayLayout()
        {
            var record = new UPilotMonoHookEvent();
            UPilotImportTraceTargets.SetBatchPaths(record, new object[]
            {
                new[] { "Assets/Imported.png" }, new[] { "Assets/Deleted.png" },
                new[] { "Assets/New.png" }, new[] { "Assets/Old.png" }, true,
            }, false);
            Assert.That(record.deletedAssetPaths, Is.EqualTo(new[] { "Assets/Deleted.png" }));
            Assert.That(record.movedAssetPaths, Is.EqualTo(new[] { "Assets/New.png" }));
            Assert.That(record.oldAssetPaths, Is.EqualTo(new[] { "Assets/Old.png" }));
        }

        [Test]
        public void ForwardingSharesARequestButAReentrantCallbackCreatesANewRequest()
        {
            var previous = UPilotTraceScope.Current;
            var callback = UPilotTraceScope.Begin(UPilotImportTracePointIds.Callbacks,
                "Example.Processor.OnPreprocessAsset()", "Example.Processor", "callback", "Assets/Loop.asset");
            var save = UPilotTraceScope.Begin(UPilotImportTracePointIds.SaveAndReimport,
                "UnityEditor.AssetImporter.SaveAndReimport()", "UnityEditor.AssetImporter", "api", "Assets/Loop.asset", true);
            try
            {
                var forwarded = BeginImportRequest("Assets/Loop.asset");
                try
                {
                    Assert.That(forwarded.Event.requestId, Is.EqualTo(save.Event.requestId));
                    Assert.That(forwarded.Event.causality, Is.EqualTo("forwarded"));
                    var reentrant = UPilotTraceScope.Begin(UPilotImportTracePointIds.Callbacks,
                        "Example.Processor.OnPreprocessAsset()", "Example.Processor", "callback", "Assets/Loop.asset");
                    try
                    {
                        var repeated = BeginImportRequest("Assets/Loop.asset");
                        try
                        {
                            Assert.That(repeated.Event.requestId, Is.Not.EqualTo(save.Event.requestId));
                            Assert.That(repeated.Event.parentSpanId, Is.EqualTo(reentrant.Event.spanId));
                        }
                        finally { repeated.Complete(null, null); }
                    }
                    finally { reentrant.Complete(null, null); }
                }
                finally { forwarded.Complete(null, null); }
            }
            finally
            {
                save.Complete(null, null);
                callback.Complete(null, null);
            }
            Assert.That(UPilotTraceScope.Current, Is.SameAs(previous));
        }

        [Test]
        public void RepeatedRequestsForTheSamePathAreNotCollapsedByPathOrTime()
        {
            var first = BeginImportRequest("Assets/Loop.asset");
            string firstId = first.Event.requestId;
            first.Complete(null, null);
            var second = BeginImportRequest("Assets/Loop.asset");
            try { Assert.That(second.Event.requestId, Is.Not.EqualTo(firstId)); }
            finally { second.Complete(null, null); }
        }

        [Test]
        public void ImportOptionsPreserveBothFlagsAndTheirNumericValue()
        {
            const ImportAssetOptions options = ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport;
            var record = new UPilotMonoHookEvent();
            UPilotImportTraceTargets.SetImportOptions(record, new object[] { "Assets/data", options }, 1);
            var details = JsonUtility.FromJson<UPilotImportTraceTargets.ImportRequestDetails>(record.beforeValue);
            Assert.That(details.optionsValue, Is.EqualTo((int)options));
            Assert.That(details.options, Does.Contain(nameof(ImportAssetOptions.ForceUpdate)));
            Assert.That(details.options, Does.Contain(nameof(ImportAssetOptions.ForceSynchronousImport)));
            var noOptions = new UPilotMonoHookEvent();
            UPilotImportTraceTargets.SetImportOptions(noOptions, Array.Empty<object>(), 0);
            Assert.That(noOptions.beforeValue, Is.Null, "Missing options are not fabricated as Default.");
        }

        [TestCase(true)]
        [TestCase(false)]
        public void BatchDetailsCaptureActualAddedCountAndReloadFlag(bool didDomainReload)
        {
            var record = new UPilotMonoHookEvent();
            UPilotImportTraceTargets.SetBatchPaths(record, new object[]
            {
                new[] { "Assets/imported" }, new[] { "Assets/new1", "Assets/new2" },
                new[] { "Assets/deleted" }, new[] { "Assets/moved" }, new[] { "Assets/old" }, didDomainReload,
            }, true);
            var details = JsonUtility.FromJson<UPilotImportTraceTargets.BatchDetails>(record.beforeValue);
            Assert.That(details.importedAssetCount, Is.EqualTo(1));
            Assert.That(details.deletedAssetCount, Is.EqualTo(1));
            Assert.That(details.movedAssetCount, Is.EqualTo(1));
            Assert.That(details.oldAssetCount, Is.EqualTo(1));
            Assert.That(details.hasAddedAssetCount, Is.True);
            Assert.That(details.addedAssetCount, Is.EqualTo(2));
            Assert.That(details.hasDidDomainReload, Is.True);
            Assert.That(details.didDomainReload, Is.EqualTo(didDomainReload));
        }

        [Test]
        public void CallbackDetailsDoNotInventAddedCountOrMissingReloadArgument()
        {
            var arrays = new object[] { new[] { "Assets/imported" }, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>() };
            var record = new UPilotMonoHookEvent();
            UPilotImportTraceTargets.SetBatchPaths(record, arrays, false);
            var details = JsonUtility.FromJson<UPilotImportTraceTargets.BatchDetails>(record.beforeValue);
            Assert.That(details.hasAddedAssetCount, Is.False);
            Assert.That(details.hasDidDomainReload, Is.False);
            UPilotImportTraceTargets.SetBatchPaths(record, arrays.Concat(new object[] { true }).ToArray(), false);
            details = JsonUtility.FromJson<UPilotImportTraceTargets.BatchDetails>(record.beforeValue);
            Assert.That(details.hasAddedAssetCount, Is.False);
            Assert.That(details.hasDidDomainReload, Is.True);
            Assert.That(details.didDomainReload, Is.True);
        }

        [Test]
        public void ForwardingRequiresActualApiPointsAndAnExistingParentRequest()
        {
            AssertIndependentRequest("tests.otherSaveAndReimport", "api", true, UPilotImportTracePointIds.ImportAsset);
            AssertIndependentRequest(UPilotImportTracePointIds.SaveAndReimport, "callback", false, UPilotImportTracePointIds.ImportAsset);
            AssertIndependentRequest(UPilotImportTracePointIds.SaveAndReimport, "api", false, UPilotImportTracePointIds.ImportAsset);
            AssertIndependentRequest(UPilotImportTracePointIds.SaveAndReimport, "api", true, "tests.otherImportAsset");
        }

        private static void AssertIndependentRequest(string parentPoint, string parentSource, bool parentRequest, string childPoint)
        {
            var parent = UPilotTraceScope.Begin(parentPoint, "Example.SaveAndReimport()", "Example", parentSource, "Assets/a", parentRequest);
            try
            {
                var child = UPilotTraceScope.Begin(new UPilotTraceInvocation(childPoint,
                    UPilotImportTraceTargets.ImportRequest, null, new object[] { "Assets/a", ImportAssetOptions.Default }),
                    "api", "Assets/a", true);
                try
                {
                    Assert.That(child.Event.requestId, Is.Not.Null.And.Not.Empty);
                    Assert.That(child.Event.requestId, Is.Not.EqualTo(parent.Event.requestId));
                    Assert.That(child.Event.causality, Is.Not.EqualTo("forwarded"));
                }
                finally { child.Complete(); }
            }
            finally { parent.Complete(); }
        }

        [Test]
        public void ImportPointsDefaultToDisabledAndPreservePassThroughPolicy()
        {
            var types = new[]
            {
                typeof(UPilotAssetImportCallbacksTracePoint), typeof(UPilotAssetImportAllAssetsTracePoint),
                typeof(UPilotScriptedImporterTracePoint), typeof(UPilotImportAssetRequestTracePoint),
                typeof(UPilotSaveAndReimportTracePoint), typeof(UPilotAssetRefreshTracePoint),
                typeof(UPilotAssetImportBatchTracePoint),
            };
            foreach (var type in types)
            {
                var attribute = type.GetCustomAttribute<UPilotMonoHookPointAttribute>();
                Assert.That(attribute.DefaultEnabled, Is.False, type.Name);
                var provider = (IUPilotMonoHookExecutionPolicyProvider)Activator.CreateInstance(type, true);
                Assert.That(provider.GuaranteesPassThrough, Is.True, type.Name);
                Assert.That(provider.SupportsInterception, Is.False, type.Name);
                Assert.That(provider.ExecutionMode, Is.EqualTo(UPilotMonoHookExecutionMode.PassThrough), type.Name);
            }
        }

        private static UPilotTraceScope BeginImportRequest(string path)
        {
            return UPilotTraceScope.Begin(new UPilotTraceInvocation(UPilotImportTracePointIds.ImportAsset,
                UPilotImportTraceTargets.ImportRequest, null, new object[] { path, ImportAssetOptions.Default }),
                "api", path, true);
        }

        private static void UnrelatedStaticCallback(string[] imported, string[] deleted, string[] moved, string[] old) { }
    }
}
