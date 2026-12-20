// SPDX-License-Identifier: MIT
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests
{
    public sealed class UPilotAgentConfigurationInspectionTests
    {
        private string _root, _package;
        private Task _deadline;
        private readonly List<Task> _work = new();
        private static readonly string[] Skills = {
            "upilot-mcp", "upilot-flow", "upilot-diagnostics", "upilot-tracer", "upilot-setup"
        };

        [SetUp]
        public void SetUp()
        {
            _deadline = Task.Delay(TimeSpan.FromSeconds(20));
            _root = Path.Combine(Path.GetTempPath(), "upilot-agent-inspection-" + Guid.NewGuid().ToString("N"));
            _package = Path.Combine(_root, "package");
            Write("package/package.json", "{\"version\":\"1.2.3\"}");
            Write("package/skills/upilot-mcp/AGENTS.md.template", "rulesVersion: {{rulesVersion}}\nproject: {{projectPath}}\n");
            foreach (var name in Skills)
            {
                Write("package/skills/" + name + "/SKILL.md.template", "---\nname: " + name + "\n---\nunity_mcp_status\n{{mcpUrl}}\n");
                Write("package/skills/" + name + "/agents/openai.yaml.template", "display_name: " + name + "\n");
            }
            Write("package/skills/upilot-mcp/template-manifest.json",
                "{\"schemaVersion\":2,\"agentRulesVersion\":1,\"skillPackVersion\":1,\"defaultHttpPort\":8011," +
                "\"templates\":{\"agentRules\":\"AGENTS.md.template\",\"skill\":\"SKILL.md.template\",\"openai\":\"agents/openai.yaml.template\"}," +
                "\"skills\":[" + string.Join(",", Skills.Select(name =>
                    "{\"name\":\"" + name + "\",\"directory\":\"" + name + "\",\"sharedFiles\":[]}")) +
                "],\"legacySkillNames\":[\"upilot-unity-mcp\"]}");
            var install = UPilotAgentSetup.SyncAgentIntegrationsAt(_root, _package, 18011, true, trigger: "inspection-test");
            Assert.That(install.ok, Is.True, install.error);
            Assert.That(install.targets.Count, Is.EqualTo(13));
            Write(".codex/config.toml", "[mcp_servers.upilot]\nurl = \"http://127.0.0.1:18011/mcp\"\n");
        }

        [UnityTearDown]
        public IEnumerator TearDown()
        {
            while (_work.Any(task => !task.IsCompleted) && !_deadline.IsCompleted) yield return null;
            if (_work.Any(task => !task.IsCompleted))
            {
                foreach (var task in _work.Where(task => !task.IsCompleted))
                    _ = task.ContinueWith(done => { var observed = done.Exception; }, TaskScheduler.Default);
                Assert.Fail("Inspection work termination is unverified; retaining fixture: " + _root);
            }
            _work.Clear();
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        public void StagingCleanupFailureLogsWithoutReplacingTransactionResult(bool failCommit, bool ioFailure)
        {
            const string relative = ".agents/skills/upilot-mcp";
            var target = Path.Combine(_root, relative);
            var original = File.ReadAllText(Path.Combine(target, "SKILL.md"));
            File.AppendAllText(Path.Combine(_package, "skills/upilot-mcp/SKILL.md.template"), "updated\n");
            Exception cleanupError = ioFailure ? new IOException("cleanup-probe") :
                new UnauthorizedAccessException("cleanup-probe");
            LogAssert.Expect(LogType.Error, new Regex("Agent integration staging cleanup failed[\\s\\S]*" +
                Regex.Escape(target) + "[\\s\\S]*recoveryPath=[\\s\\S]*" +
                cleanupError.GetType().Name + ": cleanup-probe"));
            if (failCommit)
                LogAssert.Expect(LogType.Exception, new Regex("IOException: original-sync-failure"));

            var report = UPilotAgentSetup.SyncAgentIntegrationsAt(_root, _package, 18011, true,
                trigger: "cleanup-test", testCheckpoint: (checkpoint, path) =>
                {
                    if (path != target) return;
                    if (failCommit && checkpoint == "afterCommit")
                        throw new IOException("original-sync-failure");
                    if (checkpoint == "beforeCleanup") throw cleanupError;
                });

            var item = report.targets.Single(result => result.relativePath == relative);
            Assert.That(report.ok, Is.EqualTo(!failCommit));
            Assert.That(item.status, Is.EqualTo(failCommit ? "failed" : "synced"));
            Assert.That(item.error, Is.EqualTo(failCommit ? "original-sync-failure" : ""));
            Assert.That(item.exceptionType, Is.EqualTo(failCommit ? typeof(IOException).FullName : ""));
            Assert.That(item.rollbackVerification, Is.EqualTo(failCommit ? "verified" : "not_needed"));
            Assert.That(Directory.Exists(item.recoveryPath), Is.True, "Failed cleanup retains its recovery path.");
            Assert.That(File.ReadAllText(Path.Combine(target, "SKILL.md")),
                Is.EqualTo(failCommit ? original : original + "updated\n"));
            Assert.That(report.targets.Where(result => result != item).All(result =>
                result.status == "current" || result.status == "synced"), Is.True,
                "Cleanup failure must not prevent independent targets from completing.");
            var check = UPilotAgentSetup.SyncAgentIntegrationsAt(_root, _package, 18011, false);
            Assert.That(check.ok, Is.True);
            Assert.That(check.status, Is.EqualTo(failCommit ? "needs_sync" : "current"));
        }

        [Test]
        public async Task WorkerChecksCapturedContextAndLeavesFilesUnchanged()
        {
            var deadline = _deadline;
            var input = Input();
            var before = Inventory();
            var result = await Observe(Track(UPilotAgentSetup.InspectConfigurationsAsync(input)), deadline);
            Assert.That(result.Mcp.Length, Is.EqualTo(4));
            Assert.That(result.Rules.Length, Is.EqualTo(4));
            Assert.That(result.Skills.Length, Is.EqualTo(4));
            var codex = result.Mcp.Single(status => status.ClientName == "Codex");
            Assert.That(codex.UsesCurrentUrl, Is.True, "The worker must use the captured port, not the live Bridge port.");
            Assert.That(result.Mcp.All(status => status.IsEnabled), Is.True);
            Assert.That(codex.StateText, Is.EqualTo("已配置"));
            Assert.That(result.Mcp.Count(status => status.StateText == "待更新"), Is.EqualTo(3));
            Assert.That(result.Rules.All(status => status.State == AgentRuleConfigState.Current), Is.True);
            Assert.That(result.Skills.All(status => status.State == AgentSkillConfigState.Current), Is.True);
            Assert.That(Inventory(), Is.EqualTo(before), "Read-only inspection must preserve bytes and timestamps.");
        }

        [Test]
        public async Task NewInspectionDetectsSharedSkillConflictAfterPreviousSuccess()
        {
            var deadline = _deadline;
            var input = Input();
            var first = await Observe(Track(UPilotAgentSetup.InspectConfigurationsAsync(input)), deadline);
            Assert.That(first.Skills.All(status => status.State == AgentSkillConfigState.Current), Is.True);
            File.AppendAllText(Path.Combine(_root, ".claude/skills/upilot-mcp/SKILL.md"), "customized\n");
            var second = await Observe(Track(UPilotAgentSetup.InspectConfigurationsAsync(input)), deadline);
            Assert.That(second.Skills.Single(status => status.ClientName == "Codex").State, Is.EqualTo(AgentSkillConfigState.Current));
            Assert.That(second.Skills.Single(status => status.ClientName == "Claude Code").State, Is.EqualTo(AgentSkillConfigState.Customized));
            Assert.That(second.Skills.Single(status => status.ClientName == "Cursor").State, Is.EqualTo(AgentSkillConfigState.Conflict));
            Assert.That(second.Skills.Single(status => status.ClientName == "OpenCode").State, Is.EqualTo(AgentSkillConfigState.Conflict));
        }

        [Test]
        public async Task MissingSourceRemainsFailureAfterPreviousSuccess()
        {
            var deadline = _deadline;
            var input = Input();
            await Observe(Track(UPilotAgentSetup.InspectConfigurationsAsync(input)), deadline);
            File.Delete(Path.Combine(_package, "skills/upilot-mcp/template-manifest.json"));
            var before = Inventory();
            FileNotFoundException failure = null;
            try { await Observe(Track(UPilotAgentSetup.InspectConfigurationsAsync(input)), deadline); }
            catch (FileNotFoundException ex) { failure = ex; }
            Assert.That(failure, Is.Not.Null);
            Assert.That(Inventory(), Is.EqualTo(before));
        }

        [UnityTest]
        public IEnumerator ClosingWindowWhileInspectionIsSuspendedDiscardsLateResult()
        {
            var deadline = _deadline;
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<UPilotAgentSetup.ConfigurationInspectionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            UPilotMainWindow window = null;
            Task<bool> pending = null;
            try
            {
                window = ScriptableObject.CreateInstance<UPilotMainWindow>();
                var initial = (Task<bool>)typeof(UPilotMainWindow).GetField("_agentConfigurationRefresh", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(window);
                Track(initial);
                while (!initial.IsCompleted && !deadline.IsCompleted) yield return null;
                Assert.That(initial.IsCompleted, Is.True, "Initial inspection did not terminate within the original deadline.");
                Assert.That(initial.IsFaulted || initial.IsCanceled, Is.False);
                Assert.That(initial.Result, Is.True);
                Assert.That(window.AgentConfigurationInspectionCount, Is.EqualTo(1));
                window.AgentConfigurationInspector = input => { started.TrySetResult(true); return release.Task; };
                pending = Track((Task<bool>)typeof(UPilotMainWindow).GetMethod("RefreshAgentConfigsAsync", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(window, null));
                while (!started.Task.IsCompleted && !deadline.IsCompleted) yield return null;
                Assert.That(started.Task.IsCompleted, Is.True);
                Assert.That(pending.IsCompleted, Is.False, "The actual production refresh must be suspended at its inspection await.");
                yield return null;
                yield return null;
                Assert.That(pending.IsCompleted, Is.False, "Editor frames must advance while inspection is pending.");
                var field = typeof(UPilotMainWindow).GetField("_agentConfigs", BindingFlags.Instance | BindingFlags.NonPublic);
                var previous = field.GetValue(window);
                UnityEngine.Object.DestroyImmediate(window);
                release.TrySetResult(new UPilotAgentSetup.ConfigurationInspectionResult(
                    Array.Empty<AgentMcpConfigStatus>(), Array.Empty<AgentRuleConfigStatus>(), Array.Empty<AgentSkillConfigStatus>()));
                while (!pending.IsCompleted && !deadline.IsCompleted) yield return null;
                Assert.That(pending.IsCompleted, Is.True, "Closed-window refresh did not terminate within the original deadline.");
                Assert.That(pending.IsFaulted || pending.IsCanceled, Is.False);
                Assert.That(pending.Result, Is.False);
                Assert.That(field.GetValue(window), Is.SameAs(previous), "An old inspection cannot replace a closed window's snapshot.");
            }
            finally
            {
                release.TrySetResult(new UPilotAgentSetup.ConfigurationInspectionResult(
                    Array.Empty<AgentMcpConfigStatus>(), Array.Empty<AgentRuleConfigStatus>(), Array.Empty<AgentSkillConfigStatus>()));
                EditorWindowTestCleanup.Close(window);
                // UnityTearDown observes all tracked work frame by frame under this same deadline.
            }
        }

        [UnityTest]
        public IEnumerator ReopeningWindowReusesPendingWorkAndCommitsAllResultsTogether()
        {
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<UPilotAgentSetup.ConfigurationInspectionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            UPilotMainWindow first = null, second = null, third = null;
            var calls = 0;
            try
            {
                first = ScriptableObject.CreateInstance<UPilotMainWindow>();
                var initial = Track(WindowRefresh(first));
                yield return AwaitFrames(initial);
                Assert.That(initial.Result, Is.True);
                var previous = WindowResult(first);
                first.AgentConfigurationInspector = input => { calls++; started.TrySetResult(true); return release.Task; };
                var oldRefresh = Track(RefreshWindow(first));
                yield return AwaitFrames(started.Task);
                Assert.That(oldRefresh.IsCompleted, Is.False);
                Assert.That(first.AgentConfigurationResultsAvailable, Is.False);
                Assert.That(first.AgentConfigurationStatusText, Is.EqualTo("检查中"));
                foreach (var status in previous.Mcp)
                    Assert.That(first.GetAgentConfigurationDisplayText(status, default, default), Is.EqualTo("检查中"));
                var shared = WindowWork(first);
                Track(shared);
                // Exercise ordinary Close as well as DestroyImmediate in the separate late-result test.
                first.Show();
                first.Close();
                second = ScriptableObject.CreateInstance<UPilotMainWindow>();
                var reopened = Track(WindowRefresh(second));
                Assert.That(WindowWork(second), Is.SameAs(shared));
                Assert.That(calls, Is.EqualTo(1));
                Assert.That(reopened.IsCompleted, Is.False);
                Assert.That(second.AgentConfigurationStatusText, Is.EqualTo("检查中"));
                Assert.That(second.AgentConfigurationResultsAvailable, Is.False);
                yield return null;
                Assert.That(reopened.IsCompleted, Is.False, "Editor frames must advance without a second scan.");
                release.TrySetResult(previous);
                yield return AwaitFrames(Task.WhenAll(oldRefresh, reopened));
                Assert.That(oldRefresh.Result, Is.False);
                Assert.That(reopened.Result, Is.True);
                Assert.That(second.AgentConfigurationResultsAvailable, Is.True);
                var applied = WindowResult(second);
                Assert.That(applied.Mcp, Is.SameAs(previous.Mcp));
                Assert.That(applied.Rules, Is.SameAs(previous.Rules));
                Assert.That(applied.Skills, Is.SameAs(previous.Skills));
                Assert.That(calls, Is.EqualTo(1));
                UnityEngine.Object.DestroyImmediate(second);
                third = ScriptableObject.CreateInstance<UPilotMainWindow>();
                var fresh = Track(WindowRefresh(third));
                Assert.That(WindowWork(third), Is.Not.SameAs(shared), "Completed tasks must not become a cross-open result cache.");
                yield return AwaitFrames(fresh);
                Assert.That(fresh.Result, Is.True);
            }
            finally
            {
                release.TrySetResult(EmptyResult());
                EditorWindowTestCleanup.Close(first);
                EditorWindowTestCleanup.Close(second);
                EditorWindowTestCleanup.Close(third);
            }
        }

        [UnityTest]
        public IEnumerator ChangedInputsCoalesceToOneLatestScanWithoutOverlap()
        {
            var owner = new UPilotAgentSetup.ConfigurationInspectionTasks();
            var firstStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var lastStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstRelease = new TaskCompletionSource<UPilotAgentSetup.ConfigurationInspectionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var lastRelease = new TaskCompletionSource<UPilotAgentSetup.ConfigurationInspectionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var inputs = new List<UPilotAgentSetup.ConfigurationInspectionInput>();
            var active = 0;
            var maxActive = 0;
            async Task<UPilotAgentSetup.ConfigurationInspectionResult> Inspect(UPilotAgentSetup.ConfigurationInspectionInput input)
            {
                inputs.Add(input);
                active++;
                maxActive = Math.Max(maxActive, active);
                var first = inputs.Count == 1;
                (first ? firstStarted : lastStarted).TrySetResult(true);
                try { return await (first ? firstRelease : lastRelease).Task; }
                finally { active--; }
            }
            try
            {
                var first = Track(owner.Request(Input(), Inspect));
                yield return AwaitFrames(firstStarted.Task);
                Assert.That(first.IsCompleted, Is.False);
                var middle = new UPilotAgentSetup.ConfigurationInspectionInput(_root, _package, "1.2.3", 18012);
                var latest = new UPilotAgentSetup.ConfigurationInspectionInput(_root, _package, "1.2.3", 18013);
                Assert.That(owner.Request(middle, Inspect), Is.SameAs(first));
                Assert.That(owner.Request(latest, Inspect), Is.SameAs(first));
                Assert.That(inputs.Count, Is.EqualTo(1));
                firstRelease.TrySetResult(EmptyResult());
                yield return AwaitFrames(lastStarted.Task);
                Assert.That(first.IsCompleted, Is.False);
                Assert.That(inputs.Count, Is.EqualTo(2));
                Assert.That(inputs[1], Is.SameAs(latest));
                Assert.That(owner.Request(latest, Inspect), Is.SameAs(first));
                lastRelease.TrySetResult(EmptyResult());
                yield return AwaitFrames(first);
                Assert.That(first.Result.Input, Is.SameAs(latest));
                Assert.That(inputs.Count, Is.EqualTo(2));
                Assert.That(maxActive, Is.EqualTo(1));
                Assert.That(active, Is.Zero);
            }
            finally
            {
                firstRelease.TrySetResult(EmptyResult());
                lastRelease.TrySetResult(EmptyResult());
            }
        }

        [UnityTest]
        public IEnumerator FailedRefreshHidesOldSuccessAndFailureIsObservedAfterWindowCloses()
        {
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<UPilotAgentSetup.ConfigurationInspectionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var closedStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var closedRelease = new TaskCompletionSource<UPilotAgentSetup.ConfigurationInspectionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            UPilotMainWindow window = null;
            try
            {
                window = ScriptableObject.CreateInstance<UPilotMainWindow>();
                var initial = Track(WindowRefresh(window));
                yield return AwaitFrames(initial);
                Assert.That(initial.Result, Is.True);
                var previous = WindowResult(window);
                window.AgentConfigurationInspector = input => { started.TrySetResult(true); return release.Task; };
                var refresh = Track(RefreshWindow(window));
                yield return AwaitFrames(started.Task);
                Assert.That(refresh.IsCompleted, Is.False);
                Assert.That(window.AgentConfigurationStatusText, Is.EqualTo("检查中"));
                LogAssert.Expect(LogType.Error, new Regex("Agent 配置后台检查失败[\\s\\S]*inspection-visible-failure"));
                release.TrySetException(new IOException("inspection-visible-failure"));
                yield return AwaitFrames(refresh);
                Assert.That(refresh.Result, Is.False);
                Assert.That(window.AgentConfigurationResultsAvailable, Is.False);
                Assert.That(window.AgentConfigurationStatusText, Is.EqualTo("配置失败"));
                foreach (var status in previous.Mcp)
                    Assert.That(window.GetAgentConfigurationDisplayText(status, default, default), Is.EqualTo("配置失败"));
                window.AgentConfigurationInspector = input => { closedStarted.TrySetResult(true); return closedRelease.Task; };
                var closedRefresh = Track(RefreshWindow(window));
                var shared = WindowWork(window);
                Track(shared);
                yield return AwaitFrames(closedStarted.Task);
                Assert.That(closedRefresh.IsCompleted, Is.False);
                UnityEngine.Object.DestroyImmediate(window);
                LogAssert.Expect(LogType.Error, new Regex("Agent 配置后台检查失败[\\s\\S]*inspection-closed-failure"));
                closedRelease.TrySetException(new IOException("inspection-closed-failure"));
                yield return AwaitFrames(closedRefresh);
                Assert.That(closedRefresh.Result, Is.False);
                Assert.That(shared.IsFaulted, Is.True, "The owner retains and observes the original fault without a live window.");
                window = ScriptableObject.CreateInstance<UPilotMainWindow>();
                var retry = Track(WindowRefresh(window));
                Assert.That(WindowWork(window), Is.Not.SameAs(shared));
                yield return AwaitFrames(retry);
                Assert.That(retry.Result, Is.True);
                Assert.That(window.AgentConfigurationResultsAvailable, Is.True);
            }
            finally
            {
                release.TrySetResult(EmptyResult());
                closedRelease.TrySetResult(EmptyResult());
                EditorWindowTestCleanup.Close(window);
            }
        }

        private IEnumerator AwaitFrames(Task task)
        {
            while (!task.IsCompleted && !_deadline.IsCompleted) yield return null;
            Assert.That(task.IsCompleted, Is.True, "Original observation deadline expired; work termination is unverified.");
            Assert.That(task.IsFaulted || task.IsCanceled, Is.False, "Unexpected task failure or cancellation.");
        }

        private static readonly BindingFlags WindowFlags = BindingFlags.Instance | BindingFlags.NonPublic;
        private static Task<bool> WindowRefresh(UPilotMainWindow window) =>
            (Task<bool>)typeof(UPilotMainWindow).GetField("_agentConfigurationRefresh", WindowFlags).GetValue(window);
        private static Task<UPilotAgentSetup.ConfigurationInspectionSnapshot> WindowWork(UPilotMainWindow window) =>
            (Task<UPilotAgentSetup.ConfigurationInspectionSnapshot>)typeof(UPilotMainWindow).GetField("_agentConfigurationWork", WindowFlags).GetValue(window);
        private static Task<bool> RefreshWindow(UPilotMainWindow window) =>
            (Task<bool>)typeof(UPilotMainWindow).GetMethod("RefreshAgentConfigsAsync", WindowFlags).Invoke(window, null);
        private static UPilotAgentSetup.ConfigurationInspectionResult WindowResult(UPilotMainWindow window) => new(
            (AgentMcpConfigStatus[])typeof(UPilotMainWindow).GetField("_agentConfigs", WindowFlags).GetValue(window),
            (AgentRuleConfigStatus[])typeof(UPilotMainWindow).GetField("_ruleConfigs", WindowFlags).GetValue(window),
            (AgentSkillConfigStatus[])typeof(UPilotMainWindow).GetField("_skillConfigs", WindowFlags).GetValue(window));
        private static UPilotAgentSetup.ConfigurationInspectionResult EmptyResult() => new(
            Array.Empty<AgentMcpConfigStatus>(), Array.Empty<AgentRuleConfigStatus>(), Array.Empty<AgentSkillConfigStatus>());

        private UPilotAgentSetup.ConfigurationInspectionInput Input()
            => new(_root, _package, "1.2.3", 18011);

        private Task<T> Track<T>(Task<T> task) { _work.Add(task); return task; }

        private static async Task<T> Observe<T>(Task<T> task, Task deadline)
        {
            await Task.WhenAny(task, deadline);
            Assert.That(task.IsCompleted, Is.True, "Observation expired; original work termination is unverified.");
            try { return await task; }
            catch (OperationCanceledException) { Assert.Fail("Unexpected inspection cancellation."); throw; }
        }

        private string[] Inventory() => Directory.GetFiles(_root, "*", SearchOption.AllDirectories)
            .OrderBy(path => path, StringComparer.Ordinal).Select(path => path + "|" + File.GetLastWriteTimeUtc(path).Ticks + "|" +
                Convert.ToBase64String(File.ReadAllBytes(path))).ToArray();

        private void Write(string relative, string text)
        {
            var path = Path.Combine(_root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, text);
        }
    }
}
