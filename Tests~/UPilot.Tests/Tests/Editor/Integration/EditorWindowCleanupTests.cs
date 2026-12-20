using System;
using System.Collections;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests
{
    [Parallelizable(ParallelScope.None)]
    public sealed class EditorWindowCleanupTests
    {
        [UnityTest] public IEnumerator SuccessfulTestClosesOnlyItsOwnedFloatingWindows() => Exercise(false);
        [UnityTest] public IEnumerator FailingTestStillClosesItsOwnedFloatingWindows() => Exercise(true);

        [Test]
        public void NeverShownWindowsAreDestroyedWithoutCreatingAHost()
        {
            foreach (var type in new[] { typeof(FlowManagementWindow), typeof(UPilotInputProbeWindow) })
            {
                var window = (EditorWindow)ScriptableObject.CreateInstance(type);
                try
                {
                    EditorWindowTestCleanup.Close(window);
                    Assert.That(window == null, Is.True);
                    EditorWindowTestCleanup.Close(window); // Cleanup remains safe after an explicit early close.
                }
                finally { if (window != null) UnityEngine.Object.DestroyImmediate(window); }
            }
        }

        private static IEnumerator Exercise(bool fail)
        {
            EditorWindow preserved = null, owned = null;
            try
            {
                preserved = ScriptableObject.CreateInstance<UPilotInputProbeWindow>();
                preserved.titleContent = new GUIContent("Preserved test window");
                preserved.ShowUtility();
                yield return null;
                foreach (var type in new[] { typeof(FlowManagementWindow), typeof(UPilotInputProbeWindow) })
                {
                    // Repeat to catch accumulation, with another window already open.
                    for (int attempt = 0; attempt < 2; attempt++)
                    {
                        owned = (EditorWindow)ScriptableObject.CreateInstance(type);
                        if (owned is FlowManagementWindow flow)
                        {
                            flow.RestoreCatalogOnOpen = false;
                            flow.WriteSourceCache = _ => Task.CompletedTask;
                            flow.ReadScanOptions = () => new UPilotFlowRunnerConfig();
                            flow.ReadCurrent = () => new FlowExecutionService.CurrentSnapshot { initialized = true };
                        }
                        owned.ShowUtility();
                        yield return null;
                        Assert.That(owned.rootVisualElement.panel, Is.Not.Null);
                        bool failedAsExpected = false;
                        try
                        {
                            try
                            {
                                if (fail) throw new AssertionException("Simulated test-body assertion failure");
                            }
                            finally { EditorWindowTestCleanup.Close(owned); }
                        }
                        catch (AssertionException error) when (fail && error.Message == "Simulated test-body assertion failure")
                        { failedAsExpected = true; }
                        Assert.That(failedAsExpected, Is.EqualTo(fail));
                        yield return null;
                        Assert.That(owned == null, Is.True);
                        Assert.That(preserved != null && preserved.rootVisualElement.panel != null, Is.True,
                            "Cleaning up one test must preserve an already-open window.");
                    }
                }
            }
            finally
            {
                try { EditorWindowTestCleanup.Close(owned); }
                finally { EditorWindowTestCleanup.Close(preserved); }
            }
        }
    }
}
