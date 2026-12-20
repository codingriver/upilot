// SPDX-License-Identifier: MIT
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Lifecycle;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Tests
{
    public sealed class UPilotSetupWindowRecoveryTests
    {
        private UPilotMainWindow _window;

        private static FieldInfo Field(string name) => typeof(UPilotMainWindow).GetField(name,
            BindingFlags.Instance | BindingFlags.NonPublic);

        [SetUp]
        public void CreateWindow()
        {
            _window = ScriptableObject.CreateInstance<UPilotMainWindow>();
            Field("_mainView").SetValue(_window, UPilotMainWindow.UPilotMainView.Setup);
        }

        [TearDown]
        public void CloseWindow() => UnityEngine.Object.DestroyImmediate(_window);

        private void RestoreBinding(string request, string operation)
        {
            var binding = UPilotMainWindow.SetupStart.From(request, operation,
                new[] { new AgentMcpConfigStatus("Codex", "", true, false, false, "fixture") });
            Field("_pendingSetupStart").SetValue(_window,
                JsonUtility.FromJson<UPilotMainWindow.SetupStart>(JsonUtility.ToJson(binding)));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ReloadDuringStartReturnsToDashboardOnceForOriginalReadyReceipt(bool readyBeforeEnable)
        {
            ServiceLifecycleMachine Machine() => new ServiceLifecycleMachine(() => 1000, "editor", "project");
            var before = Machine();
            Assert.That(before.Restore(null).Accepted, Is.True);
            var request = new LifecycleRequest { RequestId = "configured-start-test", Kind = LifecycleOperationKind.Start,
                Scope = "project", Origin = LifecycleOrigin.User, TimeoutMs = 120000 };
            var start = before.Admit(request);
            Assert.That(start.Accepted, Is.True);
            before.ObserveEditorAvailability(true, reason: "compilation");
            before.ObserveEditorAvailability(true, true, "domain_reload");
            var saved = before.Snapshot();
            Assert.That(saved.State, Is.EqualTo(LifecycleState.WaitingForEditor));

            var after = Machine();
            Assert.That(after.Restore(saved).Accepted, Is.True);
            RestoreBinding(request.RequestId, start.OperationId);
            if (!readyBeforeEnable)
            {
                _window.ResumeSetupStart(new LifecycleSnapshot { State = LifecycleState.Restoring });
                _window.RecoverSetupStart(after.Snapshot());
                Assert.That(Field("_setupCompletionRunning").GetValue(_window), Is.True);
                Assert.That(Field("_mainView").GetValue(_window), Is.EqualTo(UPilotMainWindow.UPilotMainView.Setup));
            }

            after.ObserveEditorAvailability(false);
            foreach (var signal in new[] { LifecycleSignal.PreparedForAttach, LifecycleSignal.SocketConnected,
                LifecycleSignal.AuthenticationSucceeded })
                Assert.That(after.Signal(after.CaptureLease(), signal), Is.True);
            Assert.That(after.SetProcessReceipt(after.CaptureLease(), new LifecycleProcessReceipt {
                ProcessId = 42, ProcessCreatedAtTicks = 1234, ConnectionId = "connection",
                ServerInstanceId = "server", BootstrapVerified = true }), Is.True);
            Assert.That(after.SetServiceLifetime(after.CaptureLease(), "lifetime"), Is.True);
            Assert.That(after.Signal(after.CaptureLease(), LifecycleSignal.BootstrapSucceeded), Is.True);
            var ready = after.Snapshot();
            Assert.That(ready.IsReady, Is.True);
            Assert.That(ready.Requests.Single().OperationId, Is.EqualTo(start.OperationId));
            if (readyBeforeEnable) _window.ResumeSetupStart(ready);
            else _window.RecoverSetupStart(ready);
            Assert.That(Field("_mainView").GetValue(_window), Is.EqualTo(UPilotMainWindow.UPilotMainView.Dashboard));
            Assert.That(Field("_setupCompletionRunning").GetValue(_window), Is.False);
            Assert.That(Field("_notice").GetValue(_window), Does.Contain("已就绪").And.Contain("Codex"));
            Assert.That(Field("_noticeType").GetValue(_window), Is.EqualTo(MessageType.Warning));

            Field("_mainView").SetValue(_window, UPilotMainWindow.UPilotMainView.Setup);
            _window.RecoverSetupStart(ready);
            _window.ResumeSetupStart(ready);
            Assert.That(Field("_mainView").GetValue(_window), Is.EqualTo(UPilotMainWindow.UPilotMainView.Setup));
        }

        [Test]
        public void SavedSuccessWithoutCurrentReadyCannotDismissSetup()
        {
            RestoreBinding("request", "operation");
            _window.ResumeSetupStart(new LifecycleSnapshot {
                State = LifecycleState.Offline,
                Requests = new[] { new LifecycleRequestReceipt { Request = new LifecycleRequest { RequestId = "request" },
                    OperationId = "operation", Outcome = LifecycleOutcome.Succeeded } }
            });
            Assert.That(Field("_mainView").GetValue(_window), Is.EqualTo(UPilotMainWindow.UPilotMainView.Setup));
            Assert.That(Field("_setupCompletionRunning").GetValue(_window), Is.False);
            Assert.That(Field("_setupCompletionMessage").GetValue(_window), Does.Contain("状态已变化"));
        }

        [TestCase(LifecycleOutcome.Failed, "request", "operation", "未完成")]
        [TestCase(LifecycleOutcome.Canceled, "request", "operation", "已取消")]
        [TestCase(LifecycleOutcome.TimedOut, "request", "operation", "未完成")]
        [TestCase(LifecycleOutcome.Succeeded, "other", "operation", "未找到原启动回执")]
        [TestCase(LifecycleOutcome.Succeeded, "request", "other", "未找到原启动回执")]
        public void UnsuccessfulOrUnrelatedStartKeepsSetup(LifecycleOutcome outcome, string request,
            string operation, string message)
        {
            RestoreBinding("request", "operation");
            _window.ResumeSetupStart(new LifecycleSnapshot {
                State = outcome == LifecycleOutcome.Succeeded ? LifecycleState.Ready : LifecycleState.Offline,
                Operation = new LifecycleOperationSnapshot { Id = operation, Outcome = outcome },
                Requests = new[] { new LifecycleRequestReceipt { Request = new LifecycleRequest { RequestId = request },
                    OperationId = operation, Outcome = outcome, Reason = "fixture" } }
            });
            Assert.That(Field("_mainView").GetValue(_window), Is.EqualTo(UPilotMainWindow.UPilotMainView.Setup));
            Assert.That(Field("_setupCompletionRunning").GetValue(_window), Is.False);
            Assert.That(Field("_setupCompletionMessage").GetValue(_window), Does.Contain(message));
        }
    }

    public sealed class UPilotSetupConfigurationTests
    {
        private string _root, _packageRoot;
        private static readonly string[] DeclaredSkills = {
            "upilot-mcp", "upilot-flow", "upilot-diagnostics", "upilot-tracer", "upilot-setup"
        };
        private IDisposable _projectScope;
        private UPilotSetupConfigurationAssessment _savedAssessment;
        private string ConfigPath => Path.Combine(_root, ".upilot", "config.json");

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(Path.GetTempPath(), "upilot-setup-configuration-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
            _packageRoot = Path.Combine(_root, "package");
            foreach (var name in DeclaredSkills)
            {
                Write("package/skills/" + name + "/SKILL.md.template", "fixture skill template\n");
                Write("package/skills/" + name + "/agents/openai.yaml.template", "fixture metadata template\n");
            }
            Write("package/skills/upilot-mcp/AGENTS.md.template", "fixture Agent template\n");
            Write("package/package.json", "{\"version\":\"1.2.3\"}");
            WritePackageManifest(DeclaredSkills);
            _projectScope = UPilotPreferences.UseTestProjectSuffix("setup-configuration-" + Guid.NewGuid().ToString("N"));
            _savedAssessment = UPilotSetupState.CurrentConfigurationAssessment;
        }

        private void WritePackageManifest(string[] skills)
        {
            Write("package/skills/upilot-mcp/template-manifest.json",
                "{\"schemaVersion\":2,\"agentRulesVersion\":1,\"skillPackVersion\":1,\"defaultHttpPort\":8011," +
                "\"templates\":{\"agentRules\":\"AGENTS.md.template\",\"skill\":\"SKILL.md.template\",\"openai\":\"agents/openai.yaml.template\"}," +
                "\"skills\":[" + string.Join(",", skills.Select(name =>
                    "{\"name\":\"" + name + "\",\"directory\":\"" + name + "\",\"sharedFiles\":[]}")) +
                "],\"legacySkillNames\":[\"upilot-unity-mcp\"]}");
        }

        [TearDown]
        public void TearDown()
        {
            EditorPrefs.DeleteKey(UPilotPreferences.SetupCompletedKey);
            EditorPrefs.DeleteKey(UPilotPythonRuntimeSettings.BindingKey);
            foreach (var key in new[] { UPilotPreferences.McpPythonEntryKey, UPilotPreferences.McpLogLevelKey,
                UPilotPreferences.McpAutoStartKey, UPilotPreferences.McpPythonEntryKey + ".Managed" }) EditorPrefs.DeleteKey(key);
            _projectScope.Dispose();
            typeof(UPilotSetupState).GetProperty("CurrentConfigurationAssessment", BindingFlags.NonPublic | BindingFlags.Static)
                .SetValue(null, _savedAssessment);
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
        }



        [TestCase(false, false, true)]
        [TestCase(false, true, false)]
        [TestCase(true, false, false)]
        [TestCase(true, true, false)]
        public void ReadyDashboardDoesNotRequireASetupCompletionMarker(bool ready, bool setupCompleted, bool expectPrompt)
        {
            if (setupCompleted) EditorPrefs.SetBool(UPilotPreferences.SetupCompletedKey, true);
            var state = ready ? UPilotMainState.Ready : UPilotMainState.Stopped;
            Assert.That(UPilotMainWindow.NeedsSetupPrompt(state, UPilotSetupState.IsCompleted), Is.EqualTo(expectPrompt));
            Assert.That(EditorPrefs.HasKey(UPilotPreferences.SetupCompletedKey), Is.EqualTo(setupCompleted));
        }

        [Test]
        public void MissingMarkerAndExplicitResetHaveDifferentStartupMeaning()
        {
            Assert.That(UPilotSetupState.HasCompletionMarker, Is.False);
            Assert.That(UPilotSetupState.WasReset, Is.False);
            EditorPrefs.SetBool(UPilotPreferences.SetupCompletedKey, false);
            Assert.That(UPilotSetupState.HasCompletionMarker, Is.True);
            Assert.That(UPilotSetupState.WasReset, Is.True);
            EditorPrefs.SetBool(UPilotPreferences.SetupCompletedKey, true);
            Assert.That(UPilotSetupState.WasReset, Is.False);
        }

        [TestCase((int)UPilotMainState.Starting)]
        [TestCase((int)UPilotMainState.CheckingStatus)]
        [TestCase((int)UPilotMainState.NeedsRepair)]
        public void ServiceProgressAndFaultsTakePrecedenceOverSetup(int state)
        {
            Assert.That(UPilotMainWindow.NeedsSetupPrompt((UPilotMainState)state, setupCompleted: false), Is.False);
        }

        [Test]
        public void PythonBindingIsLocalAndLegacyFieldsSurviveUntilVerifiedMigration()
        {
            Write("runtime/python", "fixture interpreter");
            var python = Path.Combine(_root, "runtime", "python");
            var legacy = UPilotProjectConfig.Parse(
                "{\"runtime\":{\"mode\":\"python\",\"pythonPath\":\"/foreign/python\",\"pythonLockSha256\":\"old\"}}");
            Assert.That(UPilotProjectConfig.Parse(UPilotProjectConfig.Serialize(legacy)).runtime.pythonPath, Is.EqualTo("/foreign/python"));
            var document = UPilotUserSettings.ParseDocument(legacy.flowSourceDocument);
            UPilotPythonRuntimeSettings.CommitBinding(python, "verified-lock", () =>
            {
                Assert.That(UPilotPythonRuntimeSettings.ReadBinding()?.interpreterPath, Is.EqualTo(python));
                UPilotProjectConfig.RemoveLegacyPythonFields(document);
            });
            var portable = UPilotProjectConfig.Parse(UPilotUserSettings.SerializeDocument(document));
            portable.runtime = UPilotPythonRuntimeSettings.ApplyBinding(portable.runtime, UPilotPythonRuntimeSettings.Binding);
            Assert.That(portable.runtime.pythonPath, Is.EqualTo(python));
            Assert.That(portable.runtime.pythonLockSha256, Is.EqualTo("verified-lock"));
            var serialized = UPilotProjectConfig.Serialize(portable);
            Assert.That(serialized, Does.Not.Contain("pythonPath").And.Not.Contain("pythonLockSha256"));
            Assert.Throws<IOException>(() => UPilotPythonRuntimeSettings.CommitBinding(python, "unsaved-lock",
                () => throw new IOException("fixture project write failure")));
            Assert.That(UPilotPythonRuntimeSettings.ReadBinding()?.lockSha256, Is.EqualTo("verified-lock"));

            using (UPilotPreferences.UseTestProjectSuffix("second-project-" + Guid.NewGuid().ToString("N")))
                Assert.That(UPilotPythonRuntimeSettings.Binding, Is.Null);
            Assert.That(UPilotPythonRuntimeSettings.Binding?.interpreterPath, Is.EqualTo(python));
        }

        [Test]
        public void UserDefaultIsPreservedUntilExplicitChangeOrMissingBaseInterpreter()
        {
            Write("first/python", "fixture interpreter");
            Write("second/python", "fixture interpreter");
            Write("settings.json", "{\"otherSetting\":true}");
            var path = Path.Combine(_root, "settings.json");
            UPilotDefaultPython Record(string directory) => new UPilotDefaultPython {
                basePythonPath = Path.Combine(_root, directory, "python"), version = "3.13.13",
                platform = UPilotPythonRuntimeSettings.Platform, architecture = UPilotPythonRuntimeSettings.Architecture
            };
            var first = Record("first");
            var second = Record("second");
            UPilotUserSettings.SaveDefaultPython(path, first, false);
            UPilotUserSettings.SaveDefaultPython(path, second, false);
            Assert.That(UPilotUserSettings.ReadDefaultPython(path)?.basePythonPath, Is.EqualTo(first.basePythonPath));
            UPilotUserSettings.SaveDefaultPython(path, second, true);
            Assert.That(UPilotUserSettings.ReadDefaultPython(path)?.basePythonPath, Is.EqualTo(second.basePythonPath));
            File.Delete(second.basePythonPath);
            UPilotUserSettings.SaveDefaultPython(path, first, false);
            Assert.That(UPilotUserSettings.ReadDefaultPython(path)?.basePythonPath, Is.EqualTo(first.basePythonPath));
            Assert.That(File.ReadAllText(path), Does.Contain("otherSetting"));
        }

        [Test]
        public void EmptyProjectAndUnrelatedAgentFilesRemainFirstSetupWithoutWrites()
        {
            Write("AGENTS.md", "Project business rules only.");
            Write(".codex/config.toml", "[mcp_servers.other]\nurl = \"http://localhost:9999/mcp\"\n");
            Write(".mcp.json", "{\"mcpServers\":{\"other\":{\"url\":\"http://localhost:9999\"}}}");
            var before = Directory.GetFiles(_root, "*", SearchOption.AllDirectories).OrderBy(x => x).ToArray();
            var times = before.Select(File.GetLastWriteTimeUtc).ToArray();
            var result = UPilotSetupConfiguration.InspectAt(_root, false, _packageRoot);
            var repeated = UPilotSetupConfiguration.InspectAt(_root, false, _packageRoot);
            Assert.That(result.Kind, Is.EqualTo(UPilotSetupConfigurationKind.FirstSetup));
            Assert.That(repeated.Kind, Is.EqualTo(result.Kind));
            Assert.That(result.EvidencePaths, Is.Empty);
            Assert.That(result.SuggestedClients, Is.EqualTo(new[] { "codex", "claude-code", "cursor", "opencode" }));
            Assert.That(Directory.GetFiles(_root, "*", SearchOption.AllDirectories).OrderBy(x => x), Is.EqualTo(before));
            Assert.That(before.Select(File.GetLastWriteTimeUtc), Is.EqualTo(times));
        }

        [Test]
        public void SetupRecommendationAvoidsRegisteredAndOccupiedPortsAndRechecks()
        {
            var occupied = new System.Collections.Generic.HashSet<int> { 8765 };
            var registry = new UPilotPortRegistry(Path.Combine(_root, "settings.json"),
                port => !occupied.Contains(port), readRegistration: _ =>
                    new System.Collections.Generic.Dictionary<string, int[]> { ["elsewhere"] = new[] { 8011, 8766 } });
            (int ws, int http) Pick(int ws, int http, bool initial) =>
                UPilotSetupWorkflow.SelectPorts("127.0.0.1", ws, http, true, initial,
                    port => !occupied.Contains(port), registry, _root);

            var pair = Pick(8765, 8011, true);
            Assert.That(pair, Is.EqualTo((8767, 8012)));
            Assert.That(Pick(9100, 9101, false), Is.EqualTo((9100, 9101)));
            occupied.Add(pair.http);
            Assert.That(Pick(pair.ws, pair.http, false), Is.EqualTo((8767, 8013)));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void RepairPreservesTheUnoccupiedCustomPort(bool wsOccupied)
        {
            bool Available(int port) => port != (wsOccupied ? 9200 : 9201);
            var registry = new UPilotPortRegistry(Path.Combine(_root, "settings.json"), Available,
                readRegistration: _ => new System.Collections.Generic.Dictionary<string, int[]> {
                    [_root] = new[] { 9200, 9201 }, ["elsewhere"] = new[] { 8765, 8011 }
                });
            var repaired = UPilotSetupWorkflow.SelectPorts("127.0.0.1", 9200, 9201, true, false,
                Available, registry, _root);
            Assert.That(repaired, Is.EqualTo(wsOccupied ? (8766, 9201) : (9200, 8012)));
        }

        [Test]
        public async Task CancelAndReentryReleaseTheSetupSlotOnlyWhenTheOriginalWorkEnds()
        {
            UPilotSetupWorkflow NewWork() => new UPilotSetupWorkflow("127.0.0.1", 8765, 8011,
                true, false, null, false, false, false);
            var first = NewWork();
            var next = NewWork();
            int calls = 0;
            Task Configure(CancellationToken token) { calls++; return Task.CompletedTask; }
            try
            {
                await first.RunExclusiveAsync(async token =>
                {
                    Assert.That(first.CanCancel, Is.True);
                    first.Cancel();
                    Assert.That(token.IsCancellationRequested, Is.True);
                    Assert.That(first.CanCancel, Is.False);
                    try
                    {
                        await next.RunExclusiveAsync(Configure);
                        Assert.Fail("A second window must not enter during cancellation.");
                    }
                    catch (InvalidOperationException) { Assert.That(calls, Is.Zero); }
                    token.ThrowIfCancellationRequested();
                });
                Assert.Fail("Expected cancellation.");
            }
            catch (OperationCanceledException) { Assert.That(UPilotSetupWorkflow.IsRunning, Is.False); }
            try { await next.RunExclusiveAsync(Configure); }
            catch (OperationCanceledException) { Assert.Fail("The retry inherited a cancelled token."); }
            Assert.That(calls, Is.EqualTo(1));
            Assert.That(UPilotSetupWorkflow.IsRunning, Is.False);
        }

        [Test]
        public async Task MissingManualInterpreterStopsBeforeSavingPortsAndAllowsRetry()
        {
            var work = new UPilotSetupWorkflow("127.0.0.1", 8765, 8011, true, false,
                Path.Combine(_root, "missing-python"), false, false, false);
            try
            {
                await work.RunAsync(false);
                Assert.Fail("An absent manual interpreter must not fall back to automatic preparation.");
            }
            catch (InvalidDataException ex) { Assert.That(ex.Message, Does.Contain("Python")); }
            catch (OperationCanceledException) { Assert.Fail("Unexpected cancellation."); }
            Assert.That(work.Current, Is.EqualTo(UPilotSetupWorkflow.Step.Environment));
            Assert.That(work.PortsCommitted, Is.False);
            Assert.That(UPilotSetupWorkflow.IsRunning, Is.False);
        }

        [TestCase("not a host", 8765, 8011)]
        [TestCase("", 8765, 8011)]
        [TestCase("127.0.0.1", 0, 8011)]
        [TestCase("127.0.0.1", 8765, 8765)]
        [TestCase("127.0.0.1", 8765, 8011)]
        public void InvalidManualPortsNeverSwitchToAutomatic(string host, int ws, int http)
        {
            void Pick() => UPilotSetupWorkflow.SelectPorts(host, ws, http, false, false,
                port => port != 8011, null, null);
            if (host == "127.0.0.1" && ws == 8765 && http == 8011) Assert.Throws<IOException>(Pick);
            else Assert.Throws<InvalidDataException>(Pick);
        }

        [TestCase(true, true)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(false, false)]
        public void IndependentPortAndRuntimeChoicesKeepSubmittedInputs(bool automaticPorts, bool automaticRuntime)
        {
            var manualPath = Path.Combine(_root, "python");
            var work = new UPilotSetupWorkflow("127.0.0.1", 9200, 9201, automaticPorts, false,
                automaticRuntime ? null : manualPath, false, false, true);
            var registry = new UPilotPortRegistry(Path.Combine(_root, "settings.json"), _ => true);
            var ports = UPilotSetupWorkflow.SelectPorts(work.Host, work.WsPort, work.HttpPort, automaticPorts,
                true, _ => true, registry, _root);
            Assert.That(ports, Is.EqualTo(automaticPorts ? (8765, 8011) : (9200, 9201)));
            Assert.That(work.Interpreter, Is.EqualTo(automaticRuntime ? null : manualPath));
            Assert.That(work.Clients, Is.EqualTo(UPilotAgentSetup.DefaultSetupClients()));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void FirstEndpointCommitHonorsAuthorizationEvenWhenDefaultWasSerialized(bool approved)
        {
            var doc = UPilotUserSettings.ParseDocument(JsonUtility.ToJson(new UPilotProjectConfigData()));
            var submitted = new System.Collections.Generic.List<string>();
            Assert.That(UPilotProjectConfig.SubmitWriteAccess(doc, approved, submitted, true), Is.True);
            var actual = UPilotProjectConfig.Parse(UPilotUserSettings.SerializeDocument(doc));
            Assert.That(actual.safety.writeAccessApproved, Is.EqualTo(approved));
            Assert.That(string.IsNullOrEmpty(actual.safety.writeAccessApprovedAtUtc), Is.EqualTo(!approved));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void WriteAccessSubmissionPreservesOtherFieldsAndSkipsUnchanged(bool approve)
        {
            var doc = UPilotUserSettings.ParseDocument("{\"safety\":{\"extra\":42}}");
            var submitted = new System.Collections.Generic.List<string>();
            Assert.That(UPilotProjectConfig.SubmitWriteAccess(doc, approve, submitted, false), Is.True);
            Assert.That(submitted, Is.EquivalentTo(new[] { "safety.writeAccessApproved", "safety.writeAccessApprovedAtUtc" }));
            var first = UPilotUserSettings.SerializeDocument(doc);
            submitted.Clear();
            Assert.That(UPilotProjectConfig.SubmitWriteAccess(doc, approve, submitted, false), Is.False);
            Assert.That(UPilotUserSettings.SerializeDocument(doc), Is.EqualTo(first));
            Assert.That(submitted, Is.Empty);
            Assert.That(UPilotProjectConfig.SubmitWriteAccess(doc, !approve, submitted, false), Is.True);
            var safety = UPilotUserSettings.FindProperty(doc, "safety");
            Assert.That(UPilotUserSettings.FindProperty(safety, "extra").Value, Is.EqualTo("42"));
            Assert.That(UPilotUserSettings.FindProperty(safety, "writeAccessApproved").Value, Is.EqualTo(approve ? "false" : "true"));
            Assert.That(UPilotUserSettings.FindProperty(safety, "writeAccessApprovedAtUtc").Value.Length > 0, Is.EqualTo(!approve));
            Assert.That(UPilotProjectConfig.WriteAccessNotice(approve, _root), Does.Contain(_root));
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task FreshAgentConfigurationVerifiesRulesSkillsAndTheSubmittedPermission(bool approved)
        {
            try
            {
                var initial = await Task.Run(() => UPilotSetupConfiguration.InspectAt(_root, false, _packageRoot));
                Assert.That(initial.Kind, Is.EqualTo(UPilotSetupConfigurationKind.FirstSetup));
                Write("package/upilotserver~/run_upilot_mcp.py", "# fixture entry\n");
                var config = new UPilotProjectConfigData();
                config.runtime.mode = "python";
                config.runtime.pythonPath = Path.Combine(_root, "python-fixture");
                File.WriteAllText(config.runtime.pythonPath, "do not execute");
                config.mcp.httpPort = UPilotBridge.Instance.HttpPort;
                if (config.mcp.wsPort == config.mcp.httpPort) config.mcp.wsPort++;
                config.agents.selectionInitialized = true;
                config.agents.enabledClients = initial.SuggestedClients;
                var document = UPilotUserSettings.ParseDocument(JsonUtility.ToJson(config));
                UPilotProjectConfig.SubmitWriteAccess(document, approved, new System.Collections.Generic.List<string>(), true);
                Write(".upilot/config.json", UPilotUserSettings.SerializeDocument(document));
                var draft = await Task.Run(() => UPilotSetupConfiguration.InspectAt(_root, false, _packageRoot));
                Assert.That(draft.Saved.ProjectWriteAccessApproved, Is.EqualTo(approved));
                Assert.That(draft.SuggestedClients.Length, Is.EqualTo(4));
                await Task.Run(() => UPilotAgentSetup.SyncSetupRules(draft.Saved));
                UPilotAgentSetup.SyncSetupClients(draft.Saved);
                int completed = 0;
                await UPilotSetupState.VerifyAndMarkCompletedAsync(draft.Saved, () => completed++);
                Assert.That(completed, Is.EqualTo(1));
                var after = await Task.Run(() => UPilotSetupConfiguration.InspectAt(_root, true, _packageRoot));
                Assert.That(after.Kind, Is.EqualTo(UPilotSetupConfigurationKind.Completed), after.Message);
                Assert.That(after.Saved.ProjectWriteAccessApproved, Is.EqualTo(approved));
                Assert.That(after.SuggestedClients, Is.EquivalentTo(initial.SuggestedClients));
            }
            catch (OperationCanceledException) { Assert.Fail("Unexpected setup cancellation."); }
        }

        [Test]
        public void SetupWritesAllFourRegistrationsWithoutReplacingOtherServices()
        {
            var selection = ValidConfiguration();
            selection.EnabledAgentClients = UPilotAgentSetup.DefaultSetupClients();
            selection.HttpPort = UPilotBridge.Instance.HttpPort;
            Write(".mcp.json", "{\"mcpServers\":{\"other\":{\"url\":\"http://localhost:9999\"}}}");
            UPilotAgentSetup.SyncSetupClients(selection);
            foreach (var path in new[] { ".codex/config.toml", ".mcp.json", ".cursor/mcp.json", "opencode.json" })
                Assert.That(File.ReadAllText(Path.Combine(_root, path)), Does.Contain(UPilotAgentSetup.GetMcpUrl(selection.HttpPort)));
            Assert.That(File.ReadAllText(Path.Combine(_root, ".mcp.json")), Does.Contain("http://localhost:9999"));
            var statuses = UPilotAgentSetup.InspectRegistrations(_root, selection.HttpPort);
            Assert.That(statuses.All(status => status.IsConfigured), Is.True);
            Assert.That(UPilotAgentSetup.RegistrationSummary(statuses), Is.EqualTo("全部 Agent 配置已完成"));
        }

        [Test]
        public void OpenCodeOnlyProjectFillsFourOnceAndPreservesOtherServicesAndJsoncComments()
        {
            var selection = ValidConfiguration();
            selection.HttpPort = UPilotBridge.Instance.HttpPort;
            selection.EnabledAgentClients = new[] { "opencode" };
            EditConfig(text => text.Replace("\"codex\"", "\"opencode\""));
            File.Delete(UPilotSetupConfiguration.ClientPath(_root, "codex"));
            Write("opencode.jsonc", "{\n// keep me\n\"mcp\":{\"other\":{\"type\":\"local\"},\"upilot\":{\"url\":\"http://localhost:9/mcp\",\"enabled\":false}}}");
            var before = File.ReadAllText(ConfigPath);
            var first = UPilotAgentSetup.SyncSetupClients(selection);
            Assert.That(first.Count(status => status.IsConfigured), Is.EqualTo(4));
            Assert.That(File.ReadAllText(ConfigPath), Is.EqualTo(before));
            Assert.That(File.Exists(Path.Combine(_root, "opencode.json")), Is.False);
            Assert.That(File.ReadAllText(Path.Combine(_root, "opencode.jsonc")), Does.Contain("// keep me").And.Contain("\"other\""));
            var paths = first.Select(status => status.ConfigPath).ToArray();
            foreach (var path in paths) File.SetLastWriteTimeUtc(path, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            var times = paths.Select(File.GetLastWriteTimeUtc).ToArray();
            var contents = paths.Select(File.ReadAllText).ToArray();
            var repeated = UPilotAgentSetup.SyncSetupClients(selection);
            Assert.That(repeated.All(status => status.IsConfigured), Is.True);
            Assert.That(paths.Select(File.GetLastWriteTimeUtc), Is.EqualTo(times));
            Assert.That(paths.Select(File.ReadAllText), Is.EqualTo(contents));
        }

        [TestCase("[mcp_servers.upilot]\nurl = \"http://broken\n")]
        [TestCase("[mcp_servers.upilot\nurl = \"http://localhost:1\"\n")]
        [TestCase("[mcp_servers.upilot]\n[mcp_servers.upilot]\n")]
        public void MalformedCodexRegistrationIsNeverReplaced(string contents)
        {
            var selection = ValidConfiguration();
            selection.HttpPort = UPilotBridge.Instance.HttpPort;
            Write(".codex/config.toml", contents);
            UnityEngine.TestTools.LogAssert.Expect(LogType.Error,
                new System.Text.RegularExpressions.Regex(@"Codex MCP 配置失败：.*config\.toml"));
            var statuses = UPilotAgentSetup.SyncSetupClients(selection);
            Assert.That(statuses.Count(x => x.IsConfigured), Is.EqualTo(3));
            Assert.That(statuses.Single(x => x.ClientName == "Codex").StateText, Is.EqualTo("配置失败"));
            Assert.That(File.ReadAllText(UPilotSetupConfiguration.ClientPath(_root, "codex")), Is.EqualTo(contents));
        }

        [Test]
        public void LockedCursorFileIsPreservedAndRemainingClientsAreConfigured()
        {
            var selection = ValidConfiguration();
            selection.HttpPort = UPilotBridge.Instance.HttpPort;
            Write(".cursor/mcp.json", "{}");
            var path = Path.Combine(_root, ".cursor", "mcp.json");
            using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                UnityEngine.TestTools.LogAssert.Expect(LogType.Error,
                    new System.Text.RegularExpressions.Regex(@"Cursor MCP 配置失败：.*\.cursor[/\\]mcp\.json"));
                var statuses = UPilotAgentSetup.SyncSetupClients(selection);
                Assert.That(statuses.Count(status => status.IsConfigured), Is.EqualTo(3));
                Assert.That(statuses.Single(status => status.ClientName == "Cursor").StateText, Is.EqualTo("配置失败"));
            }
            Assert.That(File.ReadAllText(path), Is.EqualTo("{}"));
        }

        [Test]
        public void OldPortIsReplacedInEveryRegistrationAndOtherCodexServersArePreserved()
        {
            var selection = ValidConfiguration();
            selection.HttpPort = UPilotBridge.Instance.HttpPort;
            var first = UPilotAgentSetup.SyncSetupClients(selection);
            var expected = UPilotAgentSetup.GetMcpUrl(selection.HttpPort);
            foreach (var status in first)
                File.WriteAllText(status.ConfigPath, File.ReadAllText(status.ConfigPath).Replace(expected, "http://localhost:9/mcp"));
            var codex = UPilotSetupConfiguration.ClientPath(_root, "codex");
            const string other = "  [mcp_servers.other]\nurl = \"http://localhost:9/mcp\"\n";
            File.AppendAllText(codex, other);
            Assert.That(UPilotAgentSetup.InspectRegistrations(_root, selection.HttpPort).All(x => !x.IsConfigured), Is.True);
            Assert.That(UPilotAgentSetup.SyncSetupClients(selection).Count(x => x.IsConfigured), Is.EqualTo(4));
            Assert.That(File.ReadAllText(codex), Does.EndWith(other));
        }

        [Test]
        public void CorrectAddressWithWrongTransportStillNeedsUpdate()
        {
            var selection = ValidConfiguration();
            selection.HttpPort = UPilotBridge.Instance.HttpPort;
            Write(".mcp.json", "{\"mcpServers\":{\"upilot\":{\"type\":\"sse\",\"url\":\"" +
                UPilotAgentSetup.GetMcpUrl(selection.HttpPort) + "\"}}}");
            var before = UPilotAgentSetup.InspectRegistrations(_root, selection.HttpPort);
            Assert.That(before.Single(status => status.ClientName == "Claude Code").StateText, Is.EqualTo("待更新"));
            Assert.That(UPilotAgentSetup.SyncSetupClients(selection).All(status => status.IsConfigured), Is.True);
            Assert.That(File.ReadAllText(Path.Combine(_root, ".mcp.json")), Does.Contain("\"http\""));
        }

        [Test]
        public async Task DamagedRegistrationDoesNotBlockOtherClientsOrCoreCompletion()
        {
            try
            {
                var selection = await SynchronizeFixtureAsync(false);
                var path = Path.Combine(_root, ".mcp.json");
                Write(".mcp.json", "{\"mcpServers\":{broken}}");
                var before = File.ReadAllBytes(path);
                UnityEngine.TestTools.LogAssert.Expect(LogType.Error,
                    new System.Text.RegularExpressions.Regex(@"Claude Code MCP 配置失败：.*\.mcp\.json"));
                var result = UPilotAgentSetup.SyncSetupClients(selection);
                Assert.That(UPilotAgentSetup.RegistrationSummary(result), Is.EqualTo("Agent 配置完成 3/4，配置失败：Claude Code"));
                Assert.That(result.Single(x => x.ClientName == "Claude Code").StateText, Is.EqualTo("配置失败"));
                Assert.That(File.ReadAllBytes(path), Is.EqualTo(before));
                var completed = 0;
                await UPilotSetupState.VerifyAndMarkCompletedAsync(selection, () => completed++);
                Assert.That(completed, Is.EqualTo(1));
                Write(".mcp.json", "{}");
                var other = result.Where(x => x.IsConfigured).Select(x => x.ConfigPath).ToArray();
                var times = other.Select(File.GetLastWriteTimeUtc).ToArray();
                UPilotAgentSetup.WriteRegistration(_root, "Claude Code");
                Assert.That(UPilotAgentSetup.InspectRegistrations(_root, selection.HttpPort).All(x => x.IsConfigured), Is.True);
                Assert.That(other.Select(File.GetLastWriteTimeUtc), Is.EqualTo(times));
            }
            catch (OperationCanceledException) { Assert.Fail("Unexpected setup cancellation."); }
        }

        [Test]
        public void AutomaticSetupRoutesFreshAndIncompleteOfflineProjectsToWizard()
        {
            var fresh = UPilotSetupConfigurationKind.FirstSetup;
            var existing = UPilotSetupConfigurationKind.ExistingConfiguration;
            var automatic = UPilotMainWindow.UPilotMainView.AutomaticFirstSetup;
            var dashboard = UPilotMainWindow.UPilotMainView.Dashboard;
            Assert.That(UPilotMainWindow.InitialSetupView(fresh, false), Is.EqualTo(automatic));
            Assert.That(UPilotMainWindow.InitialSetupView(UPilotSetupConfigurationKind.IncompleteConfiguration, false), Is.EqualTo(automatic));
            Assert.That(UPilotMainWindow.InitialSetupView(UPilotSetupConfigurationKind.IncompleteConfiguration, true), Is.Null);
            Assert.That(UPilotMainWindow.InitialSetupView(fresh, true), Is.Null);
            Assert.That(UPilotMainWindow.InitialSetupView(existing, false), Is.EqualTo(dashboard));
            Assert.That(UPilotMainWindow.InitialSetupView(existing, true), Is.Null);

            Assert.That(UPilotMainWindow.ResolveAutomaticFirstSetup(EventType.Layout, false), Is.EqualTo(automatic));
            Assert.That(UPilotMainWindow.ResolveAutomaticFirstSetup(EventType.Layout, true), Is.EqualTo(dashboard));
            Assert.That(UPilotMainWindow.ResolveAutomaticFirstSetup(EventType.MouseDown, false),
                Is.EqualTo(UPilotMainWindow.UPilotMainView.Setup));
            Assert.That(UPilotMainWindow.ResolveAutomaticFirstSetup(EventType.KeyDown, true),
                Is.EqualTo(UPilotMainWindow.UPilotMainView.Setup));
        }

        [Test]
        public void ManualExistingSetupCanBeEditedWhenReadyWithoutWritingCompletionMarker()
        {
            var existing = UPilotSetupConfigurationKind.ExistingConfiguration;
            Assert.That(UPilotMainWindow.RequiresExistingSetupConfirmation(existing, false, false), Is.True);
            Assert.That(UPilotMainWindow.RequiresExistingSetupConfirmation(existing, false, true), Is.False);
            Assert.That(UPilotMainWindow.RequiresExistingSetupConfirmation(existing, true, false), Is.False);
            Assert.That(EditorPrefs.HasKey(UPilotPreferences.SetupCompletedKey), Is.False);
        }

        [TestCase(false, false, false, false, false, "自动配置并启动")]
        [TestCase(false, false, true,  false, false, "配置并启动")]
        [TestCase(false, false, false, true,  false, "配置并启动")]
        [TestCase(false, false, true,  true,  false, "配置并启动")]
        [TestCase(false, false, false, false, true,  "自动修复并启动")]
        [TestCase(false, false, false, true,  true,  "配置并启动")]
        [TestCase(false, false, true,  false, true,  "配置并启动")]
        [TestCase(false, true,  false, false, true,  "重新配置并启动")]
        [TestCase(false, true,  true,  true,  false, "重新配置并启动")]
        [TestCase(true,  false, false, false, true,  "保存配置")]
        [TestCase(true,  true,  true,  true,  true,  "保存配置")]
        public void SetupActionLabelMatchesThePendingAction(bool ready, bool retry, bool manualPorts,
            bool manualRuntime, bool hasSavedEndpoints, string expected)
        {
            Assert.That(UPilotMainWindow.SetupActionLabel(ready, retry, manualPorts, manualRuntime, hasSavedEndpoints),
                Is.EqualTo(expected));
        }

        [TestCase(true, true, false, false)]
        [TestCase(true, true, true, false)]
        [TestCase(true, false, true, false)]
        [TestCase(true, false, false, true)]
        [TestCase(false, false, false, false)]
        public void SetupSaveStartsOnlyWhenTheButtonRequestedItAndServiceStillNeedsIt(
            bool startSelected, bool readyAtClick, bool readyAfterVerification, bool shouldStart)
        {
            var requested = UPilotMainWindow.ShouldStartAfterSetup(startSelected, readyAtClick);
            Assert.That(UPilotMainWindow.ShouldStartAfterSetup(requested, readyAfterVerification), Is.EqualTo(shouldStart));
        }

        [TestCase(".agents")]
        [TestCase(".claude")]
        public async Task InspectionFindsDeclaredAndLegacySkillsOnWorkerWithoutWrites(string clientRoot)
        {
            var expected = DeclaredSkills.Concat(new[] { "upilot-unity-mcp" })
                .Select(name => clientRoot + "/skills/" + name + "/SKILL.md").ToArray();
            foreach (var path in expected) Write(path, "existing installed Skill\n");
            var before = Directory.GetFiles(_root, "*", SearchOption.AllDirectories).OrderBy(path => path).ToArray();
            var contents = before.Select(File.ReadAllText).ToArray();
            var times = before.Select(File.GetLastWriteTimeUtc).ToArray();
            int mainThread = Thread.CurrentThread.ManagedThreadId, workerThread = 0;

            var result = await Task.Run(() => {
                workerThread = Thread.CurrentThread.ManagedThreadId;
                return UPilotSetupConfiguration.InspectAt(_root, false, _packageRoot);
            });

            Assert.That(workerThread, Is.Not.EqualTo(mainThread), "The inspection must actually run off the Unity thread.");
            Assert.That(result.Kind, Is.EqualTo(UPilotSetupConfigurationKind.IncompleteConfiguration));
            Assert.That(result.FirstIncompleteStep, Is.Zero);
            Assert.That(result.EvidencePaths, Is.EquivalentTo(expected.Select(path => Path.GetFullPath(Path.Combine(_root, path)))));
            Assert.That(Directory.GetFiles(_root, "*", SearchOption.AllDirectories).OrderBy(path => path), Is.EqualTo(before));
            Assert.That(before.Select(File.ReadAllText), Is.EqualTo(contents));
            Assert.That(before.Select(File.GetLastWriteTimeUtc), Is.EqualTo(times));
        }

        [Test]
        public async Task MissingPackageManifestOnWorkerPreservesFailureWithoutWritingConfiguration()
        {
            File.Delete(Path.Combine(_packageRoot, "skills", "upilot-mcp", "template-manifest.json"));
            var before = Directory.GetFiles(_root, "*", SearchOption.AllDirectories).OrderBy(path => path).ToArray();
            UPilotSetupConfigurationException failure = null;
            try { await Task.Run(() => UPilotSetupConfiguration.InspectAt(_root, false, _packageRoot)); }
            catch (UPilotSetupConfigurationException error) { failure = error; }

            Assert.That(failure, Is.Not.Null, "Missing source must remain an unknown configuration, not a successful empty inspection.");
            Assert.That(failure.InnerException, Is.TypeOf<FileNotFoundException>());
            Assert.That(File.Exists(ConfigPath), Is.False);
            Assert.That(Directory.GetFiles(_root, "*", SearchOption.AllDirectories).OrderBy(path => path), Is.EqualTo(before));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task SetupCompletionVerifiesAllManifestSkillsWithoutFixedTargetCount(bool additionalSkill)
        {
            try
            {
                var selection = await SynchronizeFixtureAsync(additionalSkill);
                int completed = 0;
                await UPilotSetupState.VerifyAndMarkCompletedAsync(selection, () => completed++);
                Assert.That(completed, Is.EqualTo(1));
            }
            catch (OperationCanceledException) { Assert.Fail("Setup verification unexpectedly cancelled."); }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void UninitializedSelectionTargetsAllClientsAndPreservesDeniedWrites(bool completed)
        {
            ValidConfiguration();
            var config = JsonUtility.FromJson<UPilotProjectConfigData>(File.ReadAllText(ConfigPath));
            config.agents.selectionInitialized = false;
            config.agents.enabledClients = Array.Empty<string>();
            config.safety.writeAccessApproved = false;
            File.WriteAllText(ConfigPath, JsonUtility.ToJson(config, true));
            var before = File.ReadAllText(ConfigPath);
            var result = UPilotSetupConfiguration.InspectAt(_root, completed, _packageRoot, sourcePackage: true);
            Assert.That(result.Kind, Is.EqualTo(UPilotSetupConfigurationKind.IncompleteConfiguration));
            Assert.That(result.FirstIncompleteStep, Is.EqualTo(2));
            Assert.That(result.Saved.ProjectWriteAccessApproved, Is.False);
            Assert.That(result.SuggestedClients, Is.EqualTo(UPilotAgentSetup.DefaultSetupClients()));
            Assert.That(UPilotMainWindow.RequiresExistingSetupConfirmation(result.Kind, false, false), Is.False);
            Assert.That(File.ReadAllText(ConfigPath), Is.EqualTo(before));
        }

        [Test]
        public async Task ExplicitEmptyClientSelectionTargetsAllWithoutChangingCoreSettings()
        {
            try
            {
                await SynchronizeFixtureAsync(false);
                EditConfig(text => text.Replace("\"codex\"", ""));
                var result = await Task.Run(() => UPilotSetupConfiguration.InspectAt(_root, false, _packageRoot));
                Assert.That(result.Kind, Is.EqualTo(UPilotSetupConfigurationKind.ExistingConfiguration), result.Message);
                Assert.That(result.Saved.EnabledAgentClients, Is.EqualTo(UPilotAgentSetup.DefaultSetupClients()));
                Assert.That(result.SuggestedClients, Is.EqualTo(UPilotAgentSetup.DefaultSetupClients()));
                var before = File.ReadAllText(ConfigPath);
                var registrations = UPilotAgentSetup.SyncSetupClients(result.Saved);
                Assert.That(registrations.Count(status => status.IsConfigured), Is.EqualTo(4));
                Assert.That(File.ReadAllText(ConfigPath), Is.EqualTo(before));
                int completed = 0;
                await UPilotSetupState.VerifyAndMarkCompletedAsync(result.Saved, () => completed++);
                Assert.That(completed, Is.EqualTo(1));
            }
            catch (OperationCanceledException) { Assert.Fail("Setup verification unexpectedly cancelled."); }
        }

        [Test]
        public void MissingPortPrecedesMissingInterpreterAndMissingClients()
        {
            var selection = ValidConfiguration();
            File.Delete(selection.RuntimePath);
            File.Delete(UPilotSetupConfiguration.ClientPath(_root, "codex"));
            Assert.That(UPilotSetupConfiguration.InspectAt(_root, false, _packageRoot).FirstIncompleteStep, Is.EqualTo(1));
            EditConfig(text => text.Replace("\"wsPort\"", "\"previousWsPort\""));
            Assert.That(UPilotSetupConfiguration.InspectAt(_root, false, _packageRoot).FirstIncompleteStep, Is.Zero);
        }

        [Test]
        public void ForeignInterpreterPathRoutesToRuntime()
        {
            ValidConfiguration();
            var config = JsonUtility.FromJson<UPilotProjectConfigData>(File.ReadAllText(ConfigPath));
            config.runtime.pythonPath = Path.DirectorySeparatorChar == '\\' ? "/Users/example/bin/python" : @"C:\other\python.exe";
            File.WriteAllText(ConfigPath, JsonUtility.ToJson(config));
            var assessment = UPilotSetupConfiguration.InspectAt(_root, false, _packageRoot);
            Assert.That(assessment.FirstIncompleteStep, Is.EqualTo(1));
            Assert.That(assessment.Message, Does.Contain("自动准备").And.Contain(config.runtime.pythonPath));
        }

        [Test]
        public void MismatchedClientEndpointIsReportedWithoutRepair()
        {
            ValidConfiguration();
            var path = UPilotSetupConfiguration.ClientPath(_root, "codex");
            string text = File.ReadAllText(path).Replace(":8011", ":8088");
            File.WriteAllText(path, text);
            var result = UPilotSetupConfiguration.InspectAt(_root, false, _packageRoot);
            Assert.That(result.FirstIncompleteStep, Is.EqualTo(2));
            var status = UPilotAgentSetup.InspectRegistrations(_root, result.Saved.HttpPort).Single(x => x.ClientName == "Codex");
            Assert.That(status.StateText, Is.EqualTo("待更新"));
            Assert.That(status.ConfiguredUrl, Is.EqualTo(UPilotAgentSetup.GetMcpUrl(8088)));
            Assert.That(File.ReadAllText(path), Is.EqualTo(text));
        }

        [Test]
        public void MalformedProjectDocumentRemainsAnInspectionFailure()
        {
            Write(".upilot/config.json", "{");
            var error = Assert.Throws<UPilotSetupConfigurationException>(() =>
                UPilotSetupConfiguration.InspectAt(_root, false, _packageRoot));
            Assert.That(error.EvidencePaths, Does.Contain(ConfigPath));
            Assert.That(File.ReadAllText(ConfigPath), Is.EqualTo("{"));
        }

        [Test]
        public void MissingServerEntryPrecedesAgentSelection()
        {
            ValidConfiguration();
            File.Delete(Path.Combine(_packageRoot, "upilotserver~", "run_upilot_mcp.py"));
            var result = UPilotSetupConfiguration.InspectAt(_root, false, _packageRoot, sourcePackage: true);
            Assert.That(result.FirstIncompleteStep, Is.EqualTo(1));
            Assert.That(result.Message, Does.Contain("run_upilot_mcp.py"));
        }

        [TestCase("windows", "x64", true)]
        [TestCase("windows", "arm64", false)]
        [TestCase("macos", "x64", true)]
        [TestCase("macos", "arm64", true)]
        [TestCase("linux", "x64", false)]
        public void StandaloneChoiceMatchesPublishedTargets(string platform, string arch, bool expected)
        {
            Assert.That(UPilotServerRuntimeService.SupportsStandalone(platform, arch), Is.EqualTo(expected));
        }

        [Test]
        public async Task RemovedRuntimeDuringVerificationPreventsCompletion()
        {
            try
            {
                var selection = await SynchronizeFixtureAsync(false);
                int completed = 0;
                UPilotSetupConfiguration.IncompleteSetup failure = null;
                try
                {
                    await UPilotSetupState.VerifyAndMarkCompletedAsync(selection, () => completed++,
                        () => { File.Delete(selection.RuntimePath); return Task.CompletedTask; });
                }
                catch (UPilotSetupConfiguration.IncompleteSetup ex) { failure = ex; }
                Assert.That(failure?.Step, Is.EqualTo(1));
                Assert.That(completed, Is.Zero);
            }
            catch (OperationCanceledException) { Assert.Fail("Setup verification unexpectedly cancelled."); }
        }

        [TestCase("AGENTS.md")]
        [TestCase(".agents/skills/upilot-flow/SKILL.md")]
        [TestCase(".claude/skills/upilot-flow/SKILL.md")]
        public async Task SetupCompletionRejectsMissingManifestTargetWithoutRepair(string relativePath)
        {
            try
            {
                var selection = await SynchronizeFixtureAsync(true);
                string path = Path.Combine(_root, relativePath);
                File.Delete(path);
                int completed = 0;
                UPilotSetupConfiguration.IncompleteSetup failure = null;
                try { await UPilotSetupState.VerifyAndMarkCompletedAsync(selection, () => completed++); }
                catch (UPilotSetupConfiguration.IncompleteSetup error) { failure = error; }
                Assert.That(failure, Is.Not.Null);
                Assert.That(failure.Message, Does.Contain("needs_sync"));
                Assert.That(completed, Is.Zero);
                Assert.That(File.Exists(path), Is.False, "Verification must not repair a missing target.");
            }
            catch (OperationCanceledException) { Assert.Fail("Setup verification unexpectedly cancelled."); }
        }

        [Test]
        public async Task SetupCompletionRejectsPendingLegacyMigrationEvenWhenAllTargetsAreCurrent()
        {
            try
            {
                var selection = await SynchronizeFixtureAsync(true);
                string legacy = ".agents/skills/upilot-unity-mcp/SKILL.md";
                Write(legacy, "legacy Skill must remain untouched during verification\n");
                int completed = 0;
                UPilotSetupConfiguration.IncompleteSetup failure = null;
                try { await UPilotSetupState.VerifyAndMarkCompletedAsync(selection, () => completed++); }
                catch (UPilotSetupConfiguration.IncompleteSetup error) { failure = error; }
                Assert.That(failure, Is.Not.Null);
                Assert.That(failure.Message, Does.Contain("needs_sync"));
                Assert.That(completed, Is.Zero);
                Assert.That(File.Exists(Path.Combine(_root, legacy)), Is.True);
            }
            catch (OperationCanceledException) { Assert.Fail("Setup verification unexpectedly cancelled."); }
        }

        private async Task<UPilotSetupConfigurationSelection> SynchronizeFixtureAsync(bool additionalSkill)
        {
            var selection = ValidConfiguration();
            selection.PackageRoot = _packageRoot;
            var config = JsonUtility.FromJson<UPilotProjectConfigData>(File.ReadAllText(ConfigPath));
            config.mcp.httpPort = selection.HttpPort = UPilotBridge.Instance.HttpPort;
            if (config.mcp.wsPort == config.mcp.httpPort) config.mcp.wsPort = ++selection.WsPort;
            File.WriteAllText(ConfigPath, JsonUtility.ToJson(config, true));
            if (additionalSkill)
            {
                Write("package/skills/upilot-assetprobe/SKILL.md.template", "additional fixture skill\n");
                Write("package/skills/upilot-assetprobe/agents/openai.yaml.template", "additional fixture metadata\n");
                WritePackageManifest(DeclaredSkills.Concat(new[] { "upilot-assetprobe" }).ToArray());
            }
            var installed = await Task.Run(() => UPilotAgentSetup.SyncAgentIntegrationsAt(_root, _packageRoot,
                selection.HttpPort, apply: true, trigger: "setup-completion-test"));
            Assert.That(installed.ok, Is.True, installed.error);
            Assert.That(installed.targets.Count, Is.EqualTo(3 + 2 * (DeclaredSkills.Length + (additionalSkill ? 1 : 0))));
            return selection;
        }





































        private UPilotSetupConfigurationSelection ValidConfiguration()
        {
            Write("package/upilotserver~/run_upilot_mcp.py", "# fixture entry\n");
            var runtime = Path.Combine(_root, "本地 Python fixture");
            File.WriteAllText(runtime, "fixture must never execute");
            var config = new UPilotProjectConfigData();
            config.runtime.mode = "python"; config.runtime.pythonPath = runtime;
            config.agents.selectionInitialized = true; config.agents.enabledClients = new[] { "codex" };
            config.safety.writeAccessApproved = true;
            Write(".upilot/config.json", JsonUtility.ToJson(config, true));
            Write(".codex/config.toml", "[mcp_servers.upilot]\nurl = \"http://127.0.0.1:8011/mcp\"\nstartup_timeout_sec = 10\ntool_timeout_sec = 300\n");
            return new UPilotSetupConfigurationSelection { ProjectRoot = _root, PackageRoot = _packageRoot,
                WsHost = "127.0.0.1", WsPort = 8765, HttpPort = 8011, RuntimeMode = "python", RuntimePath = runtime,
                EnabledAgentClients = new[] { "codex" }, ProjectWriteAccessApproved = true };
        }

        private void EditConfig(Func<string, string> edit)
        {
            var before = File.ReadAllText(ConfigPath);
            var after = edit(before);
            Assert.That(after, Is.Not.EqualTo(before), "The fixture must actually change the persisted document.");
            File.WriteAllText(ConfigPath, after);
        }

        private void Write(string relative, string text)
        {
            var path = Path.Combine(_root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, text);
        }
    }
}
