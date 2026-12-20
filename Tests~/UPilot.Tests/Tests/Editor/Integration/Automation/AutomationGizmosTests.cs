using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CodingRiver.UPilot.Flow;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using static CodingRiver.UPilot.Tests.Automation.AutomationStepRegistryTests;

namespace CodingRiver.UPilot.Tests.Automation
{
    public sealed class AutomationGizmosTests
    {
        private sealed class Access : IFlowUnityGizmosAccess
        {
            internal readonly Dictionary<string, bool> values = new();
            internal readonly List<FlowGizmosWindow> windows = new();
            internal int finds, reads, writes;
            internal string failure;
            internal void Add(string id, string view, bool enabled = true)
            { windows.Add(new FlowGizmosWindow { id = id, view = view }); values[id] = enabled; }
            public FlowGizmosWindow[] Find(bool scene, bool game)
            {
                finds++;
                if (failure == "ENUMERATION") throw new InvalidOperationException("unsupported enumeration");
                return windows.Where(w => w.view == "scene" ? scene : game).ToArray();
            }
            public bool Read(FlowGizmosWindow window)
            {
                reads++;
                if (failure == "READ" || (failure == "VERIFY_READ" && writes > 0)) throw new InvalidOperationException("unavailable getter");
                return values[window.id];
            }
            public void Set(FlowGizmosWindow window, bool enabled)
            {
                writes++;
                if (failure == "SET") throw new InvalidOperationException("unavailable setter");
                if (failure != "VERIFY") values[window.id] = enabled;
            }
        }

        // Independent pre-feature wire fixture: it must retain JsonUtility's original escaping and field order.
        [Serializable] private sealed class OldItem
        {
            public string instanceId, stepId, arguments, phase;
            public double timeoutSeconds, pollIntervalSeconds, cleanupTimeoutSeconds;
            public bool allowSkipped;
        }
        [Serializable] private sealed class OldPlan
        {
            public int version = 1;
            public OldItem[] steps;
            public FlowLogRule[] logPolicy = Array.Empty<FlowLogRule>();
        }

        public sealed class Probe : FlowStepBase
        {
            internal static bool done, cleaned;
            internal static int executions;
            public override void Execute(string runId, string instanceId, string contextJson, string arguments)
            {
                executions++;
                if (arguments == "fail") Fail("BUSINESS_FAILED", "Original business failure.");
                else if (arguments != "hold" && arguments != "cleanup_hold") Succeed();
                else if (arguments == "cleanup_hold") Succeed();
            }
            public override string Poll(string runId, string instanceId, string contextJson, string arguments)
            { if (arguments == "hold" && done) Succeed(); return base.Poll(runId, instanceId, contextJson, arguments); }
            public override string Cleanup(string runId, string instanceId, string contextJson, string arguments) =>
                ResultJson(arguments == "cleanup_hold" && !cleaned ? "Running" : "Succeeded");
            public override string Restore(string runId, string instanceId, string contextJson, string arguments) => "{\"status\":\"Restored\"}";
        }

        private Access _access;
        private FlowExecutorHostBinding _executor;
        private FlowStepDiscovery _registry;
        private string _directory, _store;
        private long _now;
        private readonly List<string> _reports = new();

        [SetUp]
        public void SetUp()
        {
            _directory = Path.Combine(Application.dataPath, "..", UPilotOutputPaths.TestWorkspaces, "GizmosTests/" + Guid.NewGuid().ToString("N"));
            _store = Path.Combine(_directory, "run.json");
            _now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _access = new Access(); _access.Add("scene-1", "scene"); _access.Add("game-1", "game");
            _registry = Registry(Entry<Probe>("gizmo-probe"));
            Probe.done = Probe.cleaned = false; Probe.executions = 0;
            CreateExecutor();
        }

        private void CreateExecutor() => _executor = new FlowExecutorHostBinding(_registry, _store, () => _now, gizmosAccess: _access, failureDiagnostic: message => TestContext.WriteLine(message));

        private static FlowStepItem Step(string arguments = "", string phase = "Normal", bool scene = false, bool game = false)
        {
            var item = Item("gizmo-probe", arguments, phase);
            if (scene || game) item.gizmos = new FlowStepGizmos { scene = scene, game = game };
            return item;
        }
        private void Pump(int count = 30) { for (int i = 0; i < count; i++) _executor.Tick(); }

        [TearDown]
        public void TearDown()
        {
            _executor.Dispose();
            if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
            foreach (var report in _reports) if (Directory.Exists(report)) Directory.Delete(report, true);
            _reports.Clear();
        }



        [Test]
        public void ValidOptionalFieldsAndPureValidation()
        {
            var result = FlowPlanValidation.Parse("{\"steps\":[{\"instanceId\":\"a\",\"stepId\":\"gizmo-probe\",\"gizmos\":{\"scene\":true}},{\"instanceId\":\"b\",\"stepId\":\"gizmo-probe\"}]}", out var plan);
            Assert.That(result.ok, Is.True); Assert.That(_executor.Validate(plan).ok, Is.True);
            Assert.That(plan.steps[0].gizmos.scene, Is.True); Assert.That(plan.steps[0].gizmos.game, Is.False);
            Assert.That(_access.finds, Is.Zero);
        }

    }
}
