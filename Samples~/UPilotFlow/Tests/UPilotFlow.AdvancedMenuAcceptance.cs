using System;
using System.Collections;
using System.Threading;
using CodingRiver.UPilot.Flow.Providers.UIToolkitTestFramework;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEditor;
using UnityEditor.TestTools.TestRunner.Api;

namespace CodingRiver.UPilot.Flow
{
    public sealed class UPilotFlowAdvancedMenuAcceptance
    {
        private static FlowRunnerNativeRequest _pending;
        private static TestRunnerApi _api;
        private const string Source = "Assets/Examples/Yaml/35-menu-advanced.flow.yaml";

        [InitializeOnLoadMethod]
        private static void RegisterRunnerHost() => FlowRunnerNativeLaunchers.Register(Source, LaunchFromRunner);

        private static string LaunchFromRunner(FlowRunnerNativeRequest request)
        {
            if (_pending != null || _api != null) throw new InvalidOperationException("FLOW_RUNNER_NATIVE_HOST_OCCUPIED");
            if (EditorApplication.isCompiling || EditorApplication.isUpdating || EditorApplication.isPlayingOrWillChangePlaymode)
                throw new InvalidOperationException("FLOW_RUNNER_NATIVE_HOST_REQUIRES_STABLE_EDITMODE");
            (UPilotTestService.Instance ?? throw new InvalidOperationException("Test service unavailable.")).RequireIdleNativeRunnerForFlow();
            for (int index = 0; index < UnityEngine.SceneManagement.SceneManager.sceneCount; index++)
                if (UnityEngine.SceneManagement.SceneManager.GetSceneAt(index).isDirty)
                    throw new InvalidOperationException("FLOW_RUNNER_NATIVE_HOST_DIRTY_SCENE");
            var api = ScriptableObject.CreateInstance<TestRunnerApi>();
            api.hideFlags = HideFlags.HideAndDontSave;
            var callback = new HostCallbacks(api);
            _pending = request; _api = api;
            api.RegisterCallbacks(callback);
            try
            {
                return api.Execute(new ExecutionSettings(new Filter {
                    testMode = UnityEditor.TestTools.TestRunner.Api.TestMode.EditMode,
                    testNames = new[] { typeof(UPilotFlowAdvancedMenuAcceptance).FullName + "." + nameof(OriginalAdvancedMenuYaml) },
                    assemblyNames = new[] { typeof(UPilotFlowAdvancedMenuAcceptance).Assembly.GetName().Name }
                }));
            }
            catch
            {
                // Execute may already have scheduled the job. Keep the frozen request and
                // callback until the native terminal receipt; never substitute/replay it.
                throw;
            }
        }

        private sealed class HostCallbacks : ICallbacks, IDisposable
        {
            private TestRunnerApi _owned;
            internal HostCallbacks(TestRunnerApi api) { _owned = api; }
            public void RunStarted(ITestAdaptor test) { }
            public void TestStarted(ITestAdaptor test) { }
            public void TestFinished(ITestResultAdaptor result) { }
            public void RunFinished(ITestResultAdaptor result)
            {
                try
                {
                    if (_pending != null || result.FailCount > 0 || result.PassCount != 1)
                        Debug.LogError("[UPilot Flow] Runner native host failed: " + result.ResultState + "; " + result.Message);
                }
                finally { Dispose(); }
            }
            public void Dispose()
            {
                var api = _owned; _owned = null;
                if (ReferenceEquals(api, null)) return;
                TestRunnerApi.UnregisterTestCallback(this);
                if (ReferenceEquals(_api, api)) { _api = null; _pending = null; }
                if (api != null) UnityEngine.Object.DestroyImmediate(api);
            }
        }

        // Thin official caller: the original Flow executor owns all actions and cleanup.
        [UnityTest, Explicit("Runs the advanced-menu YAML through its required real UnityTest continuation.")]
        public IEnumerator OriginalAdvancedMenuYaml()
        {
            var submitted = _pending;
            _pending = null; // Consume once before dispatch; never replay an uncertain Start.
            if (submitted != null)
            {
                yield return FlowNUnit.Run(submitted.CreateClient());
                yield break;
            }
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var validationTask = FlowExecutionService.ValidateFlowSourceAsync(new FlowSourceValidationRequest {
                sourceFormat = "yaml", sourcePath = "Assets/Examples/Yaml/35-menu-advanced.flow.yaml"
            }, cancellation.Token);
            while (!validationTask.IsCompleted && !cancellation.IsCancellationRequested) yield return null;
            Assert.That(validationTask.IsCompleted, Is.True, "Original source validation did not finish within its fixed budget.");
            Assert.That(validationTask.IsCanceled, Is.False, "Source validation was canceled before execution.");
            if (validationTask.IsFaulted) throw validationTask.Exception;
            var validation = validationTask.Result; // Completion was proved above.
            Assert.That(validation.ok && validation.executionSupported, Is.True, JsonUtility.ToJson(validation.diagnostics));
            var client = FlowExecutionService.CreateFlowContinuationClient(
                "menu-acceptance-" + Guid.NewGuid().ToString("N"), validation.authoredPlanJson,
                validation.planHash, validation.hashFormat);
            yield return FlowNUnit.Run(client);
        }
    }
}
