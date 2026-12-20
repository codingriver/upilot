// SPDX-License-Identifier: MIT
#if UNITY_EDITOR && UPILOT
using System;
using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using CodingRiver.UPilot.Flow;

namespace CodingRiver.UPilot.Acceptance
{
    [FlowStep("acceptance.maintenance_diagnostics_contract", Subtitle = "验证维护诊断契约", Description = "使用隔离夹具验证维护身份诊断和实际操作派发回执。")]
    public sealed class MaintenanceDiagnosticsContractStep : FlowJsonStepBase
    {
        private const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
        private static readonly Assembly Product = typeof(UPilotMcpServerManager).Assembly;
        private string _root;
        private int _checks;
        protected override FlowArgumentSchema Arguments => new FlowArgumentSchema().String("scenario", required: true,
            allowed: new[] { "command_line", "prevalidation", "execution_rejected", "dispatch_receipts", "deadline" });
        protected override FlowArgumentSchema Outputs => new FlowArgumentSchema().Integer("checks", min: 1);
        protected override string[] AllowedModes => new[] { "edit" };
        protected override bool OwnsTransientResource => true;

        protected override void Begin(FlowCommittedPhase phase, FlowArgumentReader arguments)
        {
            _root = Path.Combine(Path.GetTempPath(), "upilot-maintenance-contract-" + Guid.NewGuid().ToString("N"));
            var scenario = arguments.String("scenario");
            if (scenario == "command_line") CommandLine();
            else Journal(scenario);
            Output(phase, "checks", (long)_checks);
            Succeed();
        }

        protected override void Release(FlowCommittedPhase phase)
        {
            if (string.IsNullOrEmpty(_root) || !Directory.Exists(_root)) return;
            // The isolated journal owns this one record; unexpected files fail cleanup.
            File.Delete(Path.Combine(_root, "record.json"));
            Directory.Delete(_root, false);
            Check(!Directory.Exists(_root), "owned journal directory removed");
        }

        private void Check(bool condition, string message)
        {
            if (!condition) throw new FlowStepException("MAINTENANCE_CONTRACT_FAILED", message);
            ++_checks;
        }

        private static Type Type(string name) => Product.GetType("CodingRiver.UPilot." + name, true);
        private static object New(string name, params object[] args) => Activator.CreateInstance(Type(name), Flags, null, args, null);
        private static object Get(object value, string name) => value.GetType().GetField(name, Flags).GetValue(value);
        private static void Set(object value, string name, object data) => value.GetType().GetField(name, Flags).SetValue(value, data);
        private static object Call(object target, string method, params object[] args)
        {
            var type = target as Type ?? target.GetType();
            try { return type.GetMethod(method, Flags).Invoke(target is Type ? null : target, args); }
            catch (TargetInvocationException error) when (error.InnerException != null)
            { ExceptionDispatchInfo.Capture(error.InnerException).Throw(); throw; }
        }

        private Exception ExpectFailure(Action action)
        {
            try { action(); }
            catch (Exception error) { return error; }
            throw new FlowStepException("MAINTENANCE_EXPECTED_FAILURE_MISSING", "The inspected operation should reject the fixture.");
        }

        private void CommandLine()
        {
            var manager = typeof(UPilotMcpServerManager);
            var executable = Path.Combine(_root, "python.exe");
            var entry = Path.Combine(_root, "server.py");
            var scope = New("UPilotMcpServerManager+ServerStopScope", _root, entry, "", 18011, 18765,
                Enum.Parse(Type("UPilotMcpServerManager+ServerStopDiscoveryPolicy"), "Strict"));
            var outcomeType = Type("UPilotMcpServerManager+ProcessCommandLineOutcome");
            foreach (var outcome in Enum.GetValues(outcomeType))
            {
                if (outcome.ToString() == "Succeeded") continue;
                var original = new TimeoutException("isolated-query-failure");
                var query = New("UPilotMcpServerManager+ProcessCommandLineReadResult");
                Set(query, "Outcome", outcome); Set(query, "Exception", original); Set(query, "Stage", "process_exit");
                var error = ExpectFailure(() => Call(manager, "MatchesMaintenanceCommandLine", scope, executable, query));
                Check((string)Get(error, "Code") == "SERVICE_MAINTENANCE_IDENTITY_UNVERIFIED", "unavailable evidence keeps its machine code");
                Check(ReferenceEquals(error.InnerException, original), "original query exception retained");
                Check(error.Message.Contains("outcome=" + outcome) && error.Message.Contains("stage=process_exit"), "bounded query diagnostics retained");
            }
            var missing = ExpectFailure(() => Call(manager, "MatchesMaintenanceCommandLine", scope, executable, null));
            Check((string)Get(missing, "Code") == "SERVICE_MAINTENANCE_IDENTITY_UNVERIFIED", "missing evidence rejects safely");
            var success = New("UPilotMcpServerManager+ProcessCommandLineReadResult");
            Set(success, "Outcome", Enum.Parse(outcomeType, "Succeeded"));
            Set(success, "CommandLine", $"\"{executable}\" \"{entry}\" --http-port 18011 --port 18765");
            Check((bool)Call(manager, "MatchesMaintenanceCommandLine", scope, executable, success), "matching frozen entry and ports pass");
            Set(success, "CommandLine", $"\"{executable}\" \"{entry}\" --http-port 18012 --port 18765");
            Check(!(bool)Call(manager, "MatchesMaintenanceCommandLine", scope, executable, success), "actual identity mismatch still rejects");
            var cleanup = new IOException("isolated-cleanup-failure");
            Set(success, "Outcome", Enum.Parse(outcomeType, "HelperCleanupFailed"));
            Set(success, "Exception", new TimeoutException("query")); Set(success, "CleanupException", cleanup);
            var aggregate = ExpectFailure(() => Call(manager, "MatchesMaintenanceCommandLine", scope, executable, success));
            Check(aggregate.InnerException is AggregateException both && both.InnerExceptions.Count == 2 &&
                ReferenceEquals(both.InnerExceptions[1], cleanup), "query and cleanup exceptions both retained");
        }

        private void Journal(string scenario)
        {
            long now = 1000000;
            var path = Path.Combine(_root, "record.json");
            var journal = New("ServiceMaintenanceJournal", path, (Func<long>)(() => now));
            var request = New("ServiceRestartRequest");
            Set(request, "maintenanceId", "contract-maintenance"); Set(request, "target", "server");
            Set(request, "reason", "isolated contract"); Set(request, "expectedProjectPath", _root);
            Set(request, "expectedServerProcessId", 42); Set(request, "expectedBridgeSessionId", "fixture-session");
            var record = Call(journal, "Accept", request, 30, 17, Array.Empty<string>(), false);
            var deadline = (long)Get(record, "deadlineAtUtcMs");
            var dispatched = false;
            Action validate = () => { };
            Action<object> execute = _ => { dispatched = true; };
            var marker = new InvalidOperationException("isolated pre-dispatch failure");
            if (scenario == "prevalidation") validate = () => throw marker;
            if (scenario == "execution_rejected") execute = _ => throw marker;
            if (scenario == "deadline")
            {
                now = deadline;
                Check((bool)Call(journal, "Expire", false), "original deadline expires");
                Check(!(bool)Call(journal, "Dispatch", validate, execute), "expired owner cannot dispatch");
            }
            else if (scenario == "dispatch_receipts")
            {
                Check((bool)Call(journal, "Dispatch", validate, execute) && dispatched, "accepted callback runs once");
                Check(!(bool)Get(record, "stopAttempted"), "callback admission is not a stop receipt");
                Check(!(bool)Call(journal, "Dispatch", validate, execute), "running journal cannot dispatch twice");
                Set(record, "serverRestartId", "manager-operation");
                var operation = New("ServiceOperationSnapshot");
                Set(operation, "id", "manager-operation"); Set(operation, "projectPath", _root);
                Set(operation, "kind", "restart");
                Set(operation, "status", "running"); Set(operation, "hasExecutionFacts", true);
                Call(Type("UPilotServiceMaintenance"), "ApplyOperation", record, operation);
                Check(!(bool)Get(record, "stopAttempted"), "accepted Manager with no dispatch remains false");
                Set(operation, "stopDispatched", true); Set(operation, "launchDispatched", true);
                Set(operation, "activityInvalidated", true);
                Call(Type("UPilotServiceMaintenance"), "ApplyOperation", record, operation);
                Check((bool)Get(record, "stopAttempted") && (bool)Get(record, "startAttempted") && (bool)Get(record, "queueReset"), "actual Manager receipts are projected");
                Call(journal, "Save");
            }
            else
            {
                var error = ExpectFailure(() => Call(journal, "Dispatch", validate, execute));
                Check(ReferenceEquals(error, marker), "original failure preserved");
            }
            if (scenario != "dispatch_receipts")
                Check(!dispatched && !(bool)Get(record, "stopAttempted") && !(bool)Get(record, "startAttempted") && !(bool)Get(record, "queueReset"), "pre-dispatch failure claims no effects");
            Check((long)Get(record, "deadlineAtUtcMs") == deadline, "original deadline unchanged");
            var restored = New("ServiceMaintenanceJournal", path, (Func<long>)(() => now));
            var saved = restored.GetType().GetProperty("Current", Flags).GetValue(restored);
            Check((bool)Get(saved, "stopAttempted") == (bool)Get(record, "stopAttempted"), "persisted stop evidence agrees");
        }
    }
}
#endif
