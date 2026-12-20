// Isolated settings and scene fixtures; never change actual user preferences.
using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using CodingRiver.UPilot.Flow;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests
{
    public sealed class UPilotSettingsMemoryTests
    {
        private UPilotTemporaryUserSettings _settings;
        [SetUp] public void SetUp() { _settings = new UPilotTemporaryUserSettings(); }
        [TearDown] public void TearDown() { _settings.Dispose(); }
        private void Write(string json)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_settings.SettingsPath));
            File.WriteAllText(_settings.SettingsPath, json);
        }
        private void Save(string policy, int concurrency = 3)
        {
            var values = UPilotUserPreferences.Current.ToData();
            values.unsavedScenePolicy = policy;
            values.maxConcurrentSegmentRequests = concurrency;
            Assert.That(UPilotUserSettings.TrySaveGeneralSettings(values, "",
                UPilotGeneralSettingsFields.UnsavedScenePolicy | UPilotGeneralSettingsFields.ConcurrentDownloads,
                out var error), Is.True, error);
        }
        [Test] public void RuntimeReadsUseMemoryUntilExplicitRefresh()
        {
            Write("{\"unsavedScenePolicy\":\"ignore\",\"githubApiToken\":\"test-memory\",\"maxConcurrentSegmentRequests\":3}");
            UPilotUserPreferences.Refresh();
            var captured = UPilotGitHubConfiguration.Capture();
            Write("{\"unsavedScenePolicy\":\"block\",\"githubApiToken\":\"test-new\",\"maxConcurrentSegmentRequests\":5}");
            using (new FileStream(_settings.SettingsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.That(UPilotUserPreferences.Current.UnsavedScenePolicy, Is.EqualTo("ignore"));
                Assert.That(UPilotGitHubConfiguration.Capture().Token, Is.EqualTo("test-memory"));
                Assert.That(captured.DownloadOptions.MaxConcurrentSegmentRequests, Is.EqualTo(3));
            }
            UPilotUserPreferences.Refresh();
            Assert.That(UPilotUserPreferences.Current.UnsavedScenePolicy, Is.EqualTo("block"));
            Assert.That(UPilotGitHubConfiguration.Capture().Token, Is.EqualTo("test-new"));
            Assert.That(captured.Token, Is.EqualTo("test-memory"));
            Assert.That(captured.DownloadOptions.MaxConcurrentSegmentRequests, Is.EqualTo(3));
            Assert.That(captured.IsCurrent, Is.False);
        }
        [Test] public void VerifiedMaskedSaveUpdatesOnlySubmittedMemoryFields()
        {
            Write("{\"unknown\":17,\"unsavedScenePolicy\":\"ignore\",\"maxConcurrentSegmentRequests\":7}");
            UPilotUserPreferences.Refresh();
            var before = UPilotUserPreferences.Current;
            var candidate = before.ToData(); candidate.unsavedScenePolicy = "autoSave"; candidate.maxConcurrentSegmentRequests = 2;
            Assert.That(UPilotUserSettings.TrySaveGeneralSettings(candidate, "", UPilotGeneralSettingsFields.UnsavedScenePolicy, out var error), Is.True, error);
            Assert.That(UPilotUserPreferences.Current.UnsavedScenePolicy, Is.EqualTo("autoSave"));
            Assert.That(UPilotUserPreferences.Current.MaxConcurrentSegmentRequests, Is.EqualTo(7));
            Assert.That(before.UnsavedScenePolicy, Is.EqualTo("ignore"));
            StringAssert.Contains("unknown", File.ReadAllText(_settings.SettingsPath));
        }
        [Test] public void TokenFailureAndRecoveryInvalidateOnceAndCapturesDoNotRead()
        {
            int reads = 0; bool failed = false;
            using (UPilotGitHubConfiguration.OverrideTokenReaderForTests(() => {
                reads++; if (failed) throw new IOException("sensitive fixture detail"); return "";
            }, _settings.SettingsPath))
            {
                var healthy = UPilotGitHubConfiguration.Refresh();
                failed = true;
                LogAssert.Expect(LogType.Error, new Regex("operation=capture-github-token"));
                var fallback = UPilotGitHubConfiguration.Refresh();
                Assert.That(healthy.IsCurrent, Is.False);
                var count = reads;
                for (int i = 0; i < 4; i++) Assert.That(UPilotGitHubConfiguration.Capture().Token, Is.Empty);
                Assert.That(reads, Is.EqualTo(count));
                var repeated = UPilotGitHubConfiguration.Refresh();
                Assert.That(repeated.Generation, Is.EqualTo(fallback.Generation));
                failed = false;
                LogAssert.Expect(LogType.Error, new Regex("operation=capture-github-token"));
                var recovered = UPilotGitHubConfiguration.Refresh();
                Assert.That(recovered.Generation, Is.Not.EqualTo(fallback.Generation));
            }
        }
        [Test] public void TemporarySettingsNeverEscapeThroughBridgeExecutionSnapshots()
        {
            var method = typeof(UPilotBridge).GetMethod("BuildExecutionStatePayload",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var state = (EditorExecutionStatePayload)method.Invoke(UPilotBridge.Instance, new object[] { "settings-fixture" });
            Assert.That(state.runtimeSettings, Is.Null);
        }
        [Test] public void SnapshotAuthorizationIsDetachedAndProtocolNeverContainsToken()
        {
            Write("{\"githubApiToken\":\"test-private-token\",\"agentAuthorization\":{\"automationAuthorizationScopes\":[]}}");
            UPilotUserPreferences.Refresh();
            var auth = UPilotUserPreferences.Current.AgentAuthorization;
            auth.automationAuthorizationScopes = new[] { "scenePolicyExecution" };
            Assert.That(UPilotUserPreferences.Current.AgentAuthorization.automationAuthorizationScopes, Is.Empty);
            var wire = JsonUtility.ToJson(UPilotUserPreferences.Current.ToData());
            Assert.That(wire, Does.Not.Contain("test-private-token").And.Not.Contain("githubApiToken"));
        }
        [TestCase("ignore")]
        [TestCase("autoSave")]
        public void ScenePolicySurvivesCheckpointAndLaterSettingsChange(string policy)
        {
            Save(policy);
            var host = new FlowUnityExecutorHost(new FlowStepDiscovery(), null);
            var context = "{\"executionSettings\":" + host.CaptureExecutionSettingsJson() + "}";
            var state = new EditorModePhaseState();
            EditorStepOperations.FreezeScenePolicy(state, context, true);
            Save("block");
            var restored = JsonUtility.FromJson<EditorModePhaseState>(JsonUtility.ToJson(state));
            Assert.That(restored.unsavedScenePolicy, Is.EqualTo(policy));
            Assert.That(UPilotAutomationAuthorizationCatalog.Has(restored.scenePolicyAuthorization, "scenePolicyExecution"), Is.True);
        }
        [Test] public void HistoricalAcceptanceRetainsBlockAndNoNewGrant()
        {
            Save("ignore"); var state = new EditorModePhaseState();
            EditorStepOperations.FreezeScenePolicy(state, "{}", true);
            Assert.That(state.unsavedScenePolicy, Is.EqualTo("block"));
            Assert.That(state.scenePolicyAuthorization.automationAuthorizationScopes, Is.Empty);
        }
        [TestCase("block", true)]
        [TestCase("ignore", true)]
        [TestCase("autoSave", true)]
        [TestCase("ignore", false)]
        public void OpenSceneOnlyAppliesCapturedPolicyInCommittedPhase(string policy, bool authorized)
        {
            var original = EditorSceneManager.GetSceneManagerSetup();
            Assert.That(Enumerable.Range(0, SceneManager.sceneCount).All(i => !SceneManager.GetSceneAt(i).isDirty), Is.True,
                "This isolated fixture requires clean original scenes.");
            var folder = "Assets/UPilotSettingsMemory_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets", Path.GetFileName(folder));
            var dirtyPath = folder + "/dirty.unity"; var targetPath = folder + "/target.unity";
            Exception primary = null;
            try
            {
                // All original scenes were checked clean; preserve named scenes through their saved setup.
                var target = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                Assert.That(EditorSceneManager.SaveScene(target, targetPath), Is.True);
                var dirty = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                Assert.That(EditorSceneManager.SaveScene(dirty, dirtyPath), Is.True);
                var originalBytes = File.ReadAllBytes(dirtyPath);
                var marker = new GameObject("OwnedUnsavedMarker"); SceneManager.MoveGameObjectToScene(marker, dirty);
                EditorSceneManager.MarkSceneDirty(dirty);
                var auth = new UPilotAutomationAuthorizationConfig { automationAuthorizationScopes = authorized ? new[] { "scenePolicyExecution" } : Array.Empty<string>() };
                var context = "{\"executionSettings\":{\"unsavedScenePolicy\":\"" + policy + "\",\"agentAuthorization\":" + JsonUtility.ToJson(auth) + "}}";
                var port = new Port(); var step = new OpenSceneStep();
                using (FlowExecutionService.EnterCoreCallback(port, true))
                {
                    Assert.That(step.Validate("", "", "{}", "{\"scenePath\":\"" + targetPath + "\"}"), Does.Contain("true"));
                    step.Execute("r", "i", context, "{\"scenePath\":\"" + targetPath + "\"}");
                    Assert.That(dirty.isDirty, Is.True); Assert.That(port.Requests.Count, Is.EqualTo(1));
                    Assert.That(File.ReadAllBytes(dirtyPath), Is.EqualTo(originalBytes));
                    Save("block"); // Must not change the frozen phase's policy.
                    var request = port.Requests[0];
                    var phase = new FlowCommittedPhase("r", "op", "i", "o", "ticket", request.PhaseKey,
                        request.Purpose, request.Operation, request.PayloadJson, context, "{}", long.MaxValue);
                    if (policy == "block") Assert.Throws<FlowStepException>(() => step.ExecuteCommittedPhase(phase));
                    else if (!authorized) Assert.That(Assert.Catch(() => step.ExecuteCommittedPhase(phase)).GetType().Name, Is.EqualTo("ScenePolicyAuthorizationException"));
                    else
                    {
                        step.ExecuteCommittedPhase(phase);
                        Assert.That(SceneManager.GetActiveScene().path, Is.EqualTo(targetPath));
                        if (policy == "ignore") Assert.That(File.ReadAllBytes(dirtyPath), Is.EqualTo(originalBytes));
                        else StringAssert.Contains("OwnedUnsavedMarker", File.ReadAllText(dirtyPath));
                    }
                }
            }
            catch (Exception error) { primary = error; throw; }
            finally
            {
                try
                {
                for (int i = SceneManager.sceneCount - 1; i >= 0; i--)
                {
                    var scene = SceneManager.GetSceneAt(i);
                    if (scene.path.StartsWith(folder + "/", StringComparison.Ordinal)) EditorSceneManager.CloseScene(scene, true);
                }
                if (original.Any(item => item.isLoaded) && original.Count(item => item.isActive) == 1)
                    EditorSceneManager.RestoreSceneManagerSetup(original);
                else
                    EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                }
                catch (Exception cleanup)
                {
                    if (primary == null) throw;
                    TestContext.WriteLine("Original test failure preserved; scene cleanup unverified: " + cleanup);
                }
                finally { AssetDatabase.DeleteAsset(folder); }
            }
        }
        private sealed class Port : IFlowExecutor, IFlowV2Executor
        {
            internal readonly List<FlowPhaseRequest> Requests = new();
            internal string Checkpoint;
            internal readonly Dictionary<string, string> Outputs = new();
            public bool IsV2Execution => true;
            public FlowPhaseRequestReceipt RequestPhase(string runId, string instanceId, FlowPhaseRequest request)
            { Requests.Add(request); return new FlowPhaseRequestReceipt("proposal", true); }
            public void PublishOutput(string runId, string instanceId, string key, string valueJson) => Outputs.Add(key, valueJson);
            public string OperationId => "op";
            public FlowStepRun State => null;
            public FlowStepSuiteRun SuiteState => null;
            public bool Busy => false;
            public bool InitialRecoveryPending => false;
            public string InitialRecoveryError => "";
            public bool ReleasingTerminalResources => false;
            public bool ReleasingImmediateStopResources => false;
            public long ExecutionDeadlineUtcMs => 100;
            public FlowStartReceipt StartReceipt => null;
            public FlowStepValidation Validate(FlowStepPlan plan) => throw new NotSupportedException();
            public FlowStepRun Historical(string runId, string operationId = null) => throw new NotSupportedException();
            public FlowStepSuiteRun HistoricalSuite(string suiteRunId, string operationId) => throw new NotSupportedException();
            public void RequestCancel() => throw new NotSupportedException();
            public void RequestSuiteCancel() => throw new NotSupportedException();
            public void SaveCheckpoint(string runId, string instanceId, string checkpointJson) { Checkpoint = checkpointJson; }
            public void SaveSharedValue(string runId, string instanceId, string key, string valueJson) => throw new NotSupportedException();
            public void StartRunCapture(string runId, string instanceId) => throw new NotSupportedException();
            public void ObserveRunCapture(string runId, string instanceId) => throw new NotSupportedException();
            public string Snapshot(string runId, string instanceId, string evidenceKey, string arguments, bool cancel) => throw new NotSupportedException();
            public string SnapshotError(string runId, string instanceId, string evidenceKey) => throw new NotSupportedException();
            public void RegisterArtifact(string runId, string instanceId, string kind, string path) => throw new NotSupportedException();
            public string WriteTextArtifact(string runId, string instanceId, string kind, string fileName, string content) => throw new NotSupportedException();
            public string WriteJsonArtifact(string runId, string instanceId, string kind, string fileName, string rawJson) => throw new NotSupportedException();
            public FlowStartReceipt StartAccepted(FlowAcceptedPlanCheckpoint acceptedPlan, string operationId) => throw new NotSupportedException();
            public FlowControlReceipt RequestControl(string commandId, FlowControlCommandKind command) => throw new NotSupportedException();
            public FlowResourceRequestReceipt RequestResource(string runId, string instanceId, FlowNativeResourceKind kind, string key, string payloadJson) => throw new NotSupportedException();
            public FlowResourceRequestReceipt RequestResourceOperation(string runId, string instanceId, string resourceId, FlowNativeResourceOperation operation) => throw new NotSupportedException();
            public FlowNativeResourceObservation ObserveResource(string runId, string instanceId, string resourceId) => throw new NotSupportedException();
            public void SaveFixtureSharedValue(string runId, string instanceId, string activationId, long expectedRevision, string key, string valueJson) => throw new NotSupportedException();
        }
    }
}
