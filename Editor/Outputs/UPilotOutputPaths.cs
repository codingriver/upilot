using System.IO;

namespace CodingRiver.UPilot
{
    /// <summary>All output/state paths and file names. Current layout and named legacy locations.
    /// Keep the shared layout in sync with upilot_mcp/output_paths.py.</summary>
    public static class UPilotOutputPaths
    {
        public const string Root = "Logs/UPilot";
        public const string UnityLog = Root + "/upilot.log";
        public const string ServerLog = Root + "/mcp-server.log";
        public const string FlowRoot = Root + "/Flow";
        public const string FlowLog = FlowRoot + "/flow.log";
        public const string FlowJournalLock = FlowRoot + "/.flow-journal.lock";
        public const string FlowRunnerCache = FlowRoot + "/Cache";
        public const string FlowReports = FlowRoot + "/Runs";
        public const string FlowState = FlowRoot + "/State";
        public const string LegacyFlowReports = Root + "/Reports/Flow";
        public const string McpCalls = Root + "/McpCalls";
        public const string AcceptanceReports = Root + "/Reports/Acceptance";
        public const string TestReports = Root + "/Reports/Tests";
        public const string AssetProbeReports = Root + "/Reports/AssetProbe";
        public const string MemoryExplorerReports = Root + "/Reports/MemoryExplorer";
        public const string UGUILayoutReports = Root + "/Reports/UGUILayout";
        public const string RenderingDiagnosticsReports = Root + "/Reports/RenderingDiagnostics";
        public const string SmokeReports = Root + "/Reports/Smoke";
        public const string QualityReports = Root + "/Reports/Quality";
        public const string FlowExports = Root + "/Reports/Exports/Flow";
        public const string ConsoleCaptures = Root + "/Console";
        public const string QuickDebugChecks = Root + "/Diagnostics/QuickDebug/ToolChecks";
        public const string QuickDebugObjectDump = Root + "/Diagnostics/QuickDebug/csharp_object_dump.log";
        public const string Profiler = Root + "/Diagnostics/Profiler";
        public const string Snapshots = Root + "/Diagnostics/Snapshots";
        public const string SnapshotComparisons = Root + "/Diagnostics/SnapshotComparisons";
        public const string Dumps = Root + "/Diagnostics/Dumps";
        public const string Tracer = Root + "/Diagnostics/Tracer";
        public const string ServiceDiagnostics = Root + "/Diagnostics/Service";
        public const string DownloadBenchmarks = Root + "/Diagnostics/DownloadBenchmark";
        public const string AcceptanceObservations = AcceptanceReports + "/Observations";
        public const string AcceptanceLocks = ".upilot/temp/locks";
        public const string OutputRecords = Root + "/.retention";

        // These are state, credentials or authored data and are never time-expired by the output sweep.
        public const string Cache = ".upilot/cache";
        public const string LegacyState = "Library/UPilot";
        public const string State = ".upilot/temp/state";
        public const string Workspaces = Root + "/Workspaces";
        public const string FlowWorkspaces = Workspaces + "/Flow";
        public const string LegacyFlowWorkspaces = LegacyState + "/FlowWorkspaces";
        public const string ImportedWorkspaces = "Assets/__UPilotFlowWorkspaces";
        public const string TestWorkspaces = Workspaces + "/Tests";
        public const string CompileState = State + "/CompileErrors.json";
        public const string EditorState = ".upilot/temp/EditorExecutionState.json";
        public const string TestState = State + "/TestRuns";
        public const string SnapshotState = State + "/SnapshotJobs";
        public const string LegacyFlowState = LegacyState + "/Flow";
        public const string ServerState = State + "/ServerState";
        public const string ServerDatabase = ServerState + "/state-v4.sqlite3";
        public const string QueueBackups = ".upilot/backups/queue";
        public const string QueueCleanup = State + "/QueueCleanup";
        public const string TracerState = State + "/Tracer";
        public const string MaintenanceState = State + "/service-maintenance.json";
        public const string StartupState = State + "/startup.json";
        public const string RestartState = State + "/server-restart-v6.json";
        public const string RestartHistoryState = State + "/server-restart-history-v6.json";
        public const string PlayModeState = State + "/playmode-transitions.json";
        public const string UpdateState = State + "/Updates";
        public const string AssetTransfers = State + "/AssetTransfers";
        public const string FlowAssetTransfers = Workspaces + "/AssetTransfers";
        public const string PrefabBackups = ".upilot/backups/prefab-patches";
        public const string SnapshotBaselines = ".upilot/snapshots/baselines";
        public const string AgentBackups = ".upilot/backups/agent-integrations";

        public const int DefaultRetentionDays = 3;
        public const int MaximumRetentionDays = 365;
        public const int RecordVersion = 1;
        public const int MaximumRecordBytes = 64 * 1024;
        public const double SweepIntervalSeconds = 60;
        public const double SweepBudgetSeconds = 5;
        public static readonly string[] ExpirableRoots = {
            AcceptanceReports, FlowReports, LegacyFlowReports, TestReports, AssetProbeReports, MemoryExplorerReports,
            UGUILayoutReports, RenderingDiagnosticsReports, SmokeReports, QualityReports, FlowExports,
            ConsoleCaptures, QuickDebugChecks, Root + "/Diagnostics/QuickDebug", Profiler, Snapshots,
            SnapshotComparisons, Dumps, Tracer, ServiceDiagnostics, DownloadBenchmarks,
        };
        public static int NormalizeRetention(int days) => days >= 1 && days <= MaximumRetentionDays ? days : DefaultRetentionDays;

        public static class Files
        {
            public const string Summary = "summary.json";
            public const string SuiteSummary = "suite-summary.json";
            public const string FixtureSummary = "fixture-summary.json";
            public const string Events = "events.jsonl";
            public const string ExecutionCheckpoint = "execution-checkpoint.json";
            public const string Report = "report.txt";
            public const string Timing = "timing.csv";
            public const string JUnit = "junit.xml";
            public const string SingleReport = "single_reports.md";
            public const string FullReport = "full_reports.md";
            public const string ConsolePolicy = "console-policy.json";
            public const string ConsoleLog = "console.jsonl";
            public const string ConsoleSession = "session.json";
            public const string ConsoleIndex = "console.index.json";
            public const string ConsoleSessionIndex = "session-index.json";
            public const string SnapshotManifest = "manifest.json";
            public const string AutomationEvidence = "automation-evidence.json";
            public const string TestResult = "result.json";
            public const string ActiveRun = "active-run.txt";
            public const string LastRun = "last-run.txt";
            public const string FlowCheckpoint = "flow-run.json";
            public const string TraceReceipt = "applied.json";
        }

        public static string Resolve(string relativePath, string projectRoot)
        {
            if (string.IsNullOrWhiteSpace(projectRoot) || !Path.IsPathRooted(projectRoot))
                throw new System.ArgumentException("An absolute owning project root is required.", nameof(projectRoot));
            return Path.GetFullPath(Path.Combine(projectRoot, relativePath));
        }
    }
}
