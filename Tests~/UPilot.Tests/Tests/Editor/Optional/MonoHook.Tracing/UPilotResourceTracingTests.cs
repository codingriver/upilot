// -----------------------------------------------------------------------
// UPilot Editor tests - resource coverage and isolated typed-hook semantics.
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests
{
    public sealed class UPilotResourceTracingTests
    {
        private static readonly Type[] MethodPointTypes =
        {
            typeof(UPilotResourcesLoadTracePoint), typeof(UPilotResourcesLoadAllTracePoint),
            typeof(UPilotResourcesLoadAsyncTracePoint), typeof(UPilotResourcesUnloadAssetTracePoint),
            typeof(UPilotResourcesUnloadUnusedAssetsTracePoint), typeof(UPilotSceneLoadTracePoint),
            typeof(UPilotSceneLoadAsyncTracePoint), typeof(UPilotSceneUnloadAsyncTracePoint),
            typeof(UPilotBundleLoadFileTracePoint), typeof(UPilotBundleLoadFileAsyncTracePoint),
            typeof(UPilotBundleLoadMemoryTracePoint), typeof(UPilotBundleLoadMemoryAsyncTracePoint),
            typeof(UPilotBundleLoadStreamTracePoint), typeof(UPilotBundleLoadStreamAsyncTracePoint),
            typeof(UPilotBundleLoadAssetTracePoint), typeof(UPilotBundleLoadAssetAsyncTracePoint),
            typeof(UPilotBundleUnloadTracePoint), typeof(UPilotBundleUnloadAsyncTracePoint)
        };

        [TearDown]
        public void ClearProbeObservations()
        {
            UPilotTraceScope.Reset();
            UPilotMonoHookTelemetry.Clear();
        }

        [Test]
        public void ResourceAndSceneCatalogDeclaresAllTwentyOneOptInPassThroughPoints()
        {
            var pointTypes = MethodPointTypes.Concat(new[]
            {
                typeof(UPilotSceneLoadedTracePoint), typeof(UPilotSceneUnloadedTracePoint),
                typeof(UPilotSceneActiveChangedTracePoint)
            }).ToArray();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var type in pointTypes)
            {
                var attribute = type.GetCustomAttribute<UPilotMonoHookPointAttribute>();
                Assert.That(attribute, Is.Not.Null, type.Name);
                Assert.That(attribute.DefaultEnabled, Is.False, type.Name);
                Assert.That(ids.Add(attribute.Id), Is.True, attribute.Id);
                var policy = (IUPilotMonoHookExecutionPolicyProvider)Activator.CreateInstance(type, true);
                Assert.That(policy.GuaranteesPassThrough, Is.True, type.Name);
                Assert.That(policy.SupportsInterception, Is.False, type.Name);
                Assert.That(policy.ExecutionMode, Is.EqualTo(UPilotMonoHookExecutionMode.PassThrough), type.Name);
            }
            Assert.That(ids.Count, Is.EqualTo(21));
        }

        [Test]
        public void ResourcesAndBundleAssetsUseNonGenericTypeEntrances()
        {
            AssertSignature(typeof(UPilotResourcesLoadTracePoint), "Load", typeof(string), typeof(Type));
            AssertSignature(typeof(UPilotResourcesLoadAllTracePoint), "LoadAll", typeof(string), typeof(Type));
            AssertSignature(typeof(UPilotResourcesLoadAsyncTracePoint), "LoadAsync", typeof(string), typeof(Type));
            AssertSignature(typeof(UPilotBundleLoadAssetTracePoint), "LoadAsset", typeof(string), typeof(Type));
            AssertSignature(typeof(UPilotBundleLoadAssetAsyncTracePoint), "LoadAssetAsync", typeof(string), typeof(Type));
        }

        [Test]
        public void SceneSelectionIncludesStringIndexAndVersionSpecificIndependentEntrances()
        {
            var asynchronous = UPilotResourceTraceTargets.SceneLoads(true).ToArray();
            var synchronous = UPilotResourceTraceTargets.SceneLoads(false).ToArray();
            foreach (var type in new[] { typeof(string), typeof(int) })
            {
                Assert.That(asynchronous.Any(method => method.GetParameters()[0].ParameterType == type), Is.True);
                Assert.That(synchronous.Any(method => method.GetParameters()[0].ParameterType == type), Is.True);
            }
            var optional = typeof(SceneManager).GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Where(method => method.Name == "LoadSceneAsync" && method.GetParameters().Length == 2)
                .Where(method => method.GetParameters()[0].ParameterType.FullName == "UnityEngine.Loading.LoadableSceneId");
            foreach (var method in optional)
                Assert.That(asynchronous, Does.Contain(method), "The new route does not forward through string/index.");
        }

        [TestCase("LoadFromFile")]
        [TestCase("LoadFromStreamAsync")]
        public void BundleSelectionNeverMixesCommonEntranceAndItsPublicWrappers(string name)
        {
            var targets = UPilotResourceTraceTargets.BundleCreates(name).ToArray();
            Assert.That(targets, Is.Not.Empty);
            Assert.That(targets.All(method => !method.IsGenericMethod && !method.Name.EndsWith("_Injected")), Is.True);
            if (targets.Any(method => method.Name != name))
            {
                Assert.That(targets.Length, Is.EqualTo(1), "A managed funnel covers the public wrappers itself.");
                Assert.That(targets[0].Name, Does.Contain("Internal"));
            }
            else
            {
                Assert.That(targets.All(method => method.IsPublic), Is.True);
            }
        }

        [Test]
        public void MissingPrivateEntranceRetainsIndependentPublicCandidates()
        {
            var targets = UPilotResourceTraceTargets.PreferManagedFunnel(
                typeof(FallbackProbe), "NoSuchPrivateEntrance", "Load", typeof(string)).ToArray();
            Assert.That(targets.Length, Is.EqualTo(2));
            Assert.That(targets.All(method => method.Name == "Load" && method.IsPublic), Is.True);
        }

        [Test]
        public void CandidateDiagnosticsExplainNativeAndShortBindingsWithoutInstallingHooks()
        {
            foreach (var type in MethodPointTypes)
            {
                var point = (UPilotTraceMethodPointBase)Activator.CreateInstance(type, true);
                var support = point.CheckSupport(null);
                Assert.That(point.Coverage, Is.Not.Null, type.Name);
                if (!support.IsSupported)
                    Assert.That(support.Message, Is.Not.Empty, type.Name);
                foreach (var skipped in point.Coverage.Entries.Where(entry => entry.Status == "Skipped"))
                    Assert.That(skipped.Reason, Is.Not.Empty, type.Name);
            }
        }

        [Test]
        public void ArgumentDescriptionsNeverReadStreamsContentOrUserToString()
        {
            var method = typeof(AssetBundle).GetMethod("LoadFromStream",
                new[] { typeof(Stream), typeof(uint), typeof(uint) });
            using (var stream = new PoisonStream())
            {
                string description = null;
                Assert.DoesNotThrow(() => description = UPilotResourceTraceArguments.Describe(
                    method, new object[] { stream, 17u, 4096u }));
                Assert.That(description, Does.Contain(typeof(PoisonStream).FullName));
                Assert.That(description, Does.Contain("17"));
                Assert.That(description, Does.Contain("4096"));
                Assert.That(stream.AccessCount, Is.Zero);
            }

            Assert.That(UPilotResourceTraceArguments.DescribeValue(new byte[] { 11, 22, 33 }), Is.EqualTo("byte[3]"));
            Assert.That(UPilotResourceTraceArguments.DescribeValue(new PoisonToString()), Is.EqualTo(typeof(PoisonToString).FullName));
        }

        [Test]
        public void AsyncResourceDescriptionNeverObtainsAsset()
        {
            var request = new PoisonResourceRequest();
            Assert.That(UPilotResourceTraceArguments.DescribeValue(request), Is.EqualTo(typeof(PoisonResourceRequest).FullName));
            Assert.That(request.ResultReads, Is.Zero);
        }

        [Test]
        public void VirtualResourceKeysAreNotClaimedAsProjectAssetPaths()
        {
            var method = typeof(Resources).GetMethod("Load", new[] { typeof(string), typeof(Type) });
            Assert.That(UPilotResourceTraceArguments.GetFilePath(method, new object[] { "Items/Thing", typeof(Texture2D) }), Is.Null);
            var bundle = typeof(AssetBundle).GetMethod("LoadAsset", new[] { typeof(string), typeof(Type) });
            Assert.That(UPilotResourceTraceArguments.GetFilePath(bundle, new object[] { "bundle-key", typeof(Texture2D) }), Is.Null);
            var file = typeof(AssetBundle).GetMethod("LoadFromFile", new[] { typeof(string) });
            Assert.That(UPilotResourceTraceArguments.GetFilePath(file, new object[] { "bundle-file" }), Is.EqualTo("bundle-file"));
        }

        [Test]
        public void MissingResourceResultIsObservedAsNullWithoutClaimingSuccess()
        {
            var point = new UPilotResourcesLoadTracePoint();
            var method = typeof(Resources).GetMethod("Load", new[] { typeof(string), typeof(Type) });
            var invocation = new UPilotTraceInvocation(UPilotResourceTracePointIds.ResourcesLoad,
                method, null, new object[] { "virtual/key", typeof(Texture2D) });
            var enter = typeof(UPilotResourceMethodTracePoint).GetMethod("OnEnter", BindingFlags.NonPublic | BindingFlags.Instance);
            var exit = typeof(UPilotResourceMethodTracePoint).GetMethod("OnExit", BindingFlags.NonPublic | BindingFlags.Instance);
            var scope = (UPilotTraceScope)enter.Invoke(point, new object[] { invocation });
            try
            {
                exit.Invoke(point, new object[] { scope, invocation, null, null });
                Assert.That(scope.Event.result, Is.EqualTo("returned_null"));
                Assert.That(scope.Event.assetPath, Is.Null.Or.Empty);
                Assert.That(scope.Event.beforeValue, Does.Contain("virtual/key"));
                Assert.That(UPilotTraceScope.Current, Is.Null);
            }
            finally { scope.Complete(); }
        }

        [Test]
        public void ManagedHookCallsOriginalOnceAndReturnsExactReference()
        {
            ProbeCalls = 0;
            var provider = new ProbePoint(nameof(EchoProbe));
            try
            {
                InstallProbe(provider);
                Assert.That(provider.CheckSupport(ProbeContext()).IsSupported, Is.True,
                    "A provider's own installed Hook must not be diagnosed as another owner's conflict.");
                var expected = new object();
                Assert.That(EchoProbe(expected), Is.SameAs(expected));
                Assert.That(ProbeCalls, Is.EqualTo(1));
                Assert.That(provider.Scopes.Count, Is.EqualTo(1));
                Assert.That(provider.Scopes[0].Event.phase, Is.EqualTo("returned"));
            }
            finally { provider.Uninstall(ProbeContext()); }
        }

        [Test]
        public void ManagedHookRethrowsExactBusinessException()
        {
            ProbeCalls = 0;
            var provider = new ProbePoint(nameof(ThrowProbe));
            var expected = new InvalidOperationException("isolated business exception");
            try
            {
                InstallProbe(provider);
                var observed = Assert.Throws<InvalidOperationException>(() => ThrowProbe(expected));
                Assert.That(observed, Is.SameAs(expected));
                Assert.That(ProbeCalls, Is.EqualTo(1));
                Assert.That(provider.Scopes.Single().Event.exceptionType, Is.EqualTo(typeof(InvalidOperationException).FullName));
                Assert.That(UPilotTraceScope.Current, Is.Null);
            }
            finally { provider.Uninstall(ProbeContext()); }
        }

        [Test]
        public void NestedManagedHooksRetainTheirOwnScopeAndRestoreSurroundingScope()
        {
            ProbeCalls = 0;
            var provider = new ProbePoint(nameof(OuterProbe), nameof(EchoProbe));
            var surrounding = UPilotTraceScope.Begin("tests.resource.surrounding", "surrounding", "test", "api");
            try
            {
                InstallProbe(provider);
                var expected = new object();
                Assert.That(OuterProbe(expected), Is.SameAs(expected));
                Assert.That(ProbeCalls, Is.EqualTo(2));
                var outer = provider.Scopes.Single(scope => scope.Event.methodSignature.Contains(nameof(OuterProbe)));
                var inner = provider.Scopes.Single(scope => scope.Event.methodSignature.Contains(nameof(EchoProbe)));
                Assert.That(outer.Parent, Is.SameAs(surrounding));
                Assert.That(inner.Parent, Is.SameAs(outer));
                Assert.That(UPilotTraceScope.Current, Is.SameAs(surrounding));
            }
            finally
            {
                provider.Uninstall(ProbeContext());
                surrounding.Complete();
            }
        }

        [Test]
        public void EnterObserverFailureAfterScopeCreationStillCallsOriginalAndRestoresAmbient()
        {
            ProbeCalls = 0;
            var provider = new ProbePoint(nameof(EchoProbe)) { FailEnter = true };
            var surrounding = UPilotTraceScope.Begin("tests.resource.failure-surrounding", "surrounding", "test", "api");
            try
            {
                InstallProbe(provider);
                LogAssert.Expect(LogType.Exception, new Regex("InvalidOperationException: isolated enter observer"));
                var expected = new object();
                Assert.That(EchoProbe(expected), Is.SameAs(expected));
                Assert.That(ProbeCalls, Is.EqualTo(1));
                Assert.That(UPilotTraceScope.Current, Is.SameAs(surrounding));
            }
            finally
            {
                provider.Uninstall(ProbeContext());
                surrounding.Complete();
            }
        }

        [Test]
        public void ExitObserverFailureCannotReplaceBusinessReturn()
        {
            ProbeCalls = 0;
            var provider = new ProbePoint(nameof(EchoProbe)) { FailExit = true };
            try
            {
                InstallProbe(provider);
                LogAssert.Expect(LogType.Exception, new Regex("InvalidOperationException: isolated exit observer"));
                var expected = new object();
                Assert.That(EchoProbe(expected), Is.SameAs(expected));
                Assert.That(ProbeCalls, Is.EqualTo(1));
                Assert.That(UPilotTraceScope.Current, Is.Null);
            }
            finally { provider.Uninstall(ProbeContext()); }
        }

        [Test]
        public void UninstallingTheProviderInsideOriginalSkipsExitObservationAndRestoresAmbientScope()
        {
            ProbeCalls = 0;
            var settings = UPilotTracerSettings.instance;
            string settingsSnapshot = EditorJsonUtility.ToJson(settings);
            var provider = new ProbePoint(nameof(UninstallDuringOriginalProbe));
            var context = ProbeContext();
            UPilotMonoHookInstallResult uninstallResult = null;
            UPilotTraceScope surrounding = null;
            Action<AsyncOperation> completionHandlers = null;
            int subscriptionCalls = 0;
            int pendingBefore = UPilotTraceAsyncObserver.Count;
            try
            {
                settings.globalFilterProfileId = UPilotTraceFilterProfileIds.None;
                settings.pointFilterOverridesEnabled = false;
                settings.enableIngressBudget = false;
                settings.enablePerObjectRateLimit = false;
                settings.suppressDuplicateEvents = false;
                settings.maxEventsPerSecond = int.MaxValue;
                settings.stackTraceCaptureMode = UPilotStackTraceCaptureMode.Disabled;
                settings.logEventsToConsole = false;
                UPilotTraceRuntime.RefreshSettingsSnapshot();
                provider.ExitObserver = scope => UPilotTraceAsyncObserver.ObserveCompletion(scope,
                    System.Diagnostics.Stopwatch.GetTimestamp(),
                    handler => { subscriptionCalls++; completionHandlers += handler; },
                    handler => completionHandlers -= handler);
                DuringOriginal = () => uninstallResult = provider.Uninstall(context);
                surrounding = UPilotTraceScope.Begin("tests.resource.uninstall-surrounding", "surrounding", "test", "api");
                InstallProbe(provider);
                var expected = new object();

                var returned = UninstallDuringOriginalProbe(expected);

                Assert.That(returned, Is.SameAs(expected));
                Assert.That(ProbeCalls, Is.EqualTo(1));
                Assert.That(uninstallResult, Is.Not.Null);
                Assert.That(uninstallResult.Success, Is.True, uninstallResult.Message);
                Assert.That(provider.IsInstalled, Is.False);
                Assert.That(provider.ExitCalls, Is.Zero, "The invalidated installation cannot enter OnExit.");
                Assert.That(subscriptionCalls, Is.Zero);
                Assert.That(completionHandlers, Is.Null);
                Assert.That(UPilotTraceAsyncObserver.Count, Is.EqualTo(pendingBefore));
                var scope = provider.Scopes.Single();
                Assert.That(scope.CanObserve(), Is.False);
                Assert.That(UPilotTraceScope.Current, Is.SameAs(surrounding));
                Assert.That(UPilotMonoHookTelemetry.Snapshot().Any(value => value.spanId == scope.Event.spanId), Is.False);

                scope.Complete(returned);
                completionHandlers?.Invoke(null);
                UPilotTraceRuntime.DrainQueued();

                Assert.That(UPilotMonoHookTelemetry.Snapshot().Any(value => value.spanId == scope.Event.spanId), Is.False,
                    "No returned or completed observation may arrive after this installation was removed.");
                Assert.That(UPilotTraceScope.Current, Is.SameAs(surrounding));
            }
            finally
            {
                DuringOriginal = null;
                provider.Uninstall(context);
                foreach (var scope in provider.Scopes) UPilotTraceAsyncObserver.Cancel(scope.Event.pointId);
                surrounding?.Complete();
                EditorJsonUtility.FromJsonOverwrite(settingsSnapshot, settings);
                UPilotTraceRuntime.RefreshSettingsSnapshot();
            }
        }

        [Test]
        public void InstanceHookPreservesReceiverValueArgumentsAndLargeStructReturn()
        {
            var receiver = new ProbeReceiver();
            var expected = new ProbeValue { A = 11, B = long.MaxValue, C = -23 };
            var reference = new object();
            var provider = new ProbePoint(typeof(ProbeReceiver).GetMethod(nameof(ProbeReceiver.RoundTrip)));
            try
            {
                InstallProbe(provider);
                var actual = receiver.RoundTrip(expected, reference);
                Assert.That(actual.A, Is.EqualTo(expected.A));
                Assert.That(actual.B, Is.EqualTo(expected.B));
                Assert.That(actual.C, Is.EqualTo(expected.C));
                Assert.That(receiver.Calls, Is.EqualTo(1));
                Assert.That(receiver.LastArgument, Is.SameAs(reference));
                Assert.That(provider.Scopes.Count, Is.EqualTo(1));
            }
            finally { provider.Uninstall(ProbeContext()); }
        }

        public struct ProbeValue { public long A, B, C; }
        public sealed class ProbeReceiver
        {
            public int Calls;
            public object LastArgument;
            [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
            public ProbeValue RoundTrip(ProbeValue value, object argument)
            {
                Calls++;
                LastArgument = argument;
                return value;
            }
        }

        [Test]
        public void IndependentEventScopeDoesNotInventParentButRestoresCallingScope()
        {
            var surrounding = UPilotTraceScope.Begin("tests.resource.event-surrounding", "surrounding", "test", "api");
            try
            {
                var observed = UPilotTraceScope.Begin(UPilotResourceTracePointIds.SceneLoaded,
                    "SceneManager.sceneLoaded", typeof(SceneManager).FullName, "event");
                try
                {
                    Assert.That(observed.Parent, Is.Null);
                    Assert.That(observed.Event.parentSpanId, Is.Null.Or.Empty);
                }
                finally { observed.Complete(); }
                Assert.That(UPilotTraceScope.Current, Is.SameAs(surrounding));
            }
            finally { surrounding.Complete(); }
        }

        private static void AssertSignature(Type pointType, string name, params Type[] parameters)
        {
            var point = Activator.CreateInstance(pointType, true);
            var getTargets = pointType.GetMethod("GetTargets", BindingFlags.Instance | BindingFlags.NonPublic);
            var targets = ((IEnumerable<MethodInfo>)getTargets.Invoke(point, null)).ToArray();
            Assert.That(targets.Length, Is.EqualTo(1));
            Assert.That(targets[0].Name, Is.EqualTo(name));
            Assert.That(targets[0].IsGenericMethod, Is.False);
            Assert.That(targets[0].GetParameters().Select(parameter => parameter.ParameterType), Is.EqualTo(parameters));
        }

        private static UPilotMonoHookContext ProbeContext() =>
            new UPilotMonoHookContext(new UPilotMonoHookFactory(), new UPilotMonoHookEventSink(), Application.unityVersion);

        private static void InstallProbe(ProbePoint provider)
        {
            var context = ProbeContext();
            var support = provider.CheckSupport(context);
            Assert.That(support.IsSupported, Is.True, support.Message);
            var result = provider.Install(context);
            Assert.That(result.Success, Is.True, result.Message);
        }

        private static int ProbeCalls;
        private static Action DuringOriginal;

        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
        private static object EchoProbe(object value)
        {
            ProbeCalls++;
            if (ReferenceEquals(value, null)) return null;
            return value;
        }

        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
        private static object OuterProbe(object value)
        {
            ProbeCalls++;
            return EchoProbe(value);
        }

        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
        private static object ThrowProbe(Exception error)
        {
            ProbeCalls++;
            throw error;
        }

        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
        private static object UninstallDuringOriginalProbe(object value)
        {
            ProbeCalls++;
            DuringOriginal?.Invoke();
            return value;
        }

        private sealed class ProbePoint : UPilotTraceMethodPointBase
        {
            private readonly string[] _methods;
            private readonly MethodInfo _targetMethod;
            private readonly string _id = "tests.resource.probe." + Guid.NewGuid().ToString("N");
            internal readonly List<UPilotTraceScope> Scopes = new List<UPilotTraceScope>();
            internal bool FailEnter;
            internal bool FailExit;
            internal int ExitCalls;
            internal Action<UPilotTraceScope> ExitObserver;
            internal ProbePoint(params string[] methods) { _methods = methods; }
            internal ProbePoint(MethodInfo method) { _targetMethod = method; _methods = Array.Empty<string>(); }
            protected override string PointId => _id;
            protected override IEnumerable<MethodInfo> GetTargets() =>
                _targetMethod != null ? new[] { _targetMethod } :
                _methods.Select(name => typeof(UPilotResourceTracingTests).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic));
            protected override UPilotTraceScope OnEnter(UPilotTraceInvocation invocation)
            {
                var scope = UPilotTraceScope.Begin(invocation);
                Scopes.Add(scope);
                if (FailEnter) throw new InvalidOperationException("isolated enter observer");
                return scope;
            }
            protected override void OnExit(UPilotTraceScope scope, UPilotTraceInvocation invocation, object result, Exception error)
            {
                ExitCalls++;
                if (FailExit) throw new InvalidOperationException("isolated exit observer");
                ExitObserver?.Invoke(scope);
                base.OnExit(scope, invocation, result, error);
            }
        }

        private static class FallbackProbe
        {
            public static object Load(string value) => value;
            public static object Load(string value, int argument) => value;
        }

        private sealed class PoisonToString
        {
            public override string ToString() => throw new InvalidOperationException("must not inspect user values");
        }

        private sealed class PoisonResourceRequest : ResourceRequest
        {
            internal int ResultReads;
            protected override UnityEngine.Object GetResult()
            {
                ResultReads++;
                throw new InvalidOperationException("must not read asynchronous result");
            }
        }

        private sealed class PoisonStream : Stream
        {
            internal int AccessCount;
            private T Access<T>() { AccessCount++; throw new InvalidOperationException("must not consume stream"); }
            public override bool CanRead => Access<bool>();
            public override bool CanSeek => Access<bool>();
            public override bool CanWrite => Access<bool>();
            public override long Length => Access<long>();
            public override long Position { get => Access<long>(); set => Access<long>(); }
            public override void Flush() => Access<bool>();
            public override int Read(byte[] buffer, int offset, int count) => Access<int>();
            public override long Seek(long offset, SeekOrigin origin) => Access<long>();
            public override void SetLength(long value) => Access<bool>();
            public override void Write(byte[] buffer, int offset, int count) => Access<bool>();
            public override string ToString() => Access<string>();
        }
    }
}

