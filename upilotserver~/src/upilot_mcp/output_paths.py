"""All UPilot output/state locations. Current layout and named legacy locations.

Keep the public layout in sync with Editor/Outputs/UPilotOutputPaths.cs.
Only OUTPUT_RECORDS entries created by current writers are eligible for expiry.
"""
from __future__ import annotations

from pathlib import Path

ROOT = Path("Logs") / "UPilot"
UNITY_LOG = ROOT / "upilot.log"
SERVER_LOG = ROOT / "mcp-server.log"
FLOW_ROOT = ROOT / "Flow"
FLOW_LOG = FLOW_ROOT / "flow.log"
FLOW_JOURNAL_LOCK = FLOW_ROOT / ".flow-journal.lock"
FLOW_REPORTS = FLOW_ROOT / "Runs"
FLOW_STATE = FLOW_ROOT / "State"
LEGACY_FLOW_REPORTS = ROOT / "Reports" / "Flow"
MCP_CALLS = ROOT / "McpCalls"
ACCEPTANCE_REPORTS = ROOT / "Reports" / "Acceptance"
TEST_REPORTS = ROOT / "Reports" / "Tests"
SMOKE_REPORTS = ROOT / "Reports" / "Smoke"
QUALITY_REPORTS = ROOT / "Reports" / "Quality"
ASSETPROBE_REPORTS = ROOT / "Reports" / "AssetProbe"
MEMORY_EXPLORER_REPORTS = ROOT / "Reports" / "MemoryExplorer"
UGUI_LAYOUT_REPORTS = ROOT / "Reports" / "UGUILayout"
RENDERING_DIAGNOSTICS_REPORTS = ROOT / "Reports" / "RenderingDiagnostics"
FLOW_EXPORTS = ROOT / "Reports" / "Exports" / "Flow"
CONSOLE_CAPTURES = ROOT / "Console"
QUICK_DEBUG_CHECKS = ROOT / "Diagnostics" / "QuickDebug" / "ToolChecks"
QUICK_DEBUG_OBJECT_DUMP = ROOT / "Diagnostics" / "QuickDebug" / "csharp_object_dump.log"
PROFILER = ROOT / "Diagnostics" / "Profiler"
SNAPSHOTS = ROOT / "Diagnostics" / "Snapshots"
SNAPSHOT_COMPARISONS = ROOT / "Diagnostics" / "SnapshotComparisons"
DUMPS = ROOT / "Diagnostics" / "Dumps"
TRACER = ROOT / "Diagnostics" / "Tracer"
SERVICE_DIAGNOSTICS = ROOT / "Diagnostics" / "Service"
DOWNLOAD_BENCHMARKS = ROOT / "Diagnostics" / "DownloadBenchmark"
ACCEPTANCE_OBSERVATIONS = ACCEPTANCE_REPORTS / "Observations"
OUTPUT_RECORDS = ROOT / ".retention"
CACHE = Path(".upilot") / "cache"
LEGACY_STATE = Path("Library") / "UPilot"
STATE = Path(".upilot/temp/state")
WORKSPACES = ROOT / "Workspaces"
FLOW_WORKSPACES = WORKSPACES / "Flow"
TEST_WORKSPACES = WORKSPACES / "Tests"
ACCEPTANCE_LOCKS = Path(".upilot/temp/locks")
SERVER_BOOTSTRAP = Path(".upilot/temp/server/bootstrap.json")
QUEUE_BACKUPS = Path(".upilot/backups/queue")
QUEUE_CLEANUP = STATE / "QueueCleanup"
TEST_STATE = STATE / "TestRuns"
SNAPSHOT_STATE = STATE / "SnapshotJobs"
LEGACY_FLOW_STATE = LEGACY_STATE / "Flow"
COMPILE_STATE = STATE / "CompileErrors.json"
EDITOR_STATE = Path(".upilot/temp/EditorExecutionState.json")
TRACER_STATE = STATE / "Tracer"
MAINTENANCE_STATE = STATE / "service-maintenance.json"
STARTUP_STATE = STATE / "startup.json"
RESTART_STATE = STATE / "server-restart-v6.json"
RESTART_HISTORY_STATE = STATE / "server-restart-history-v6.json"
PLAY_MODE_STATE = STATE / "playmode-transitions.json"
UPDATE_STATE = STATE / "Updates"
ASSET_TRANSFERS = STATE / "AssetTransfers"
FLOW_ASSET_TRANSFERS = WORKSPACES / "AssetTransfers"
PREFAB_BACKUPS = Path(".upilot/backups/prefab-patches")
SNAPSHOT_BASELINES = Path(".upilot") / "snapshots" / "baselines"
AGENT_BACKUPS = Path(".upilot") / "backups" / "agent-integrations"
RECORD_VERSION = 1
DEFAULT_RETENTION_DAYS = 3
MAX_RETENTION_DAYS = 365
MAX_RECORD_BYTES = 64 * 1024
SWEEP_INTERVAL_SECONDS = 60
SWEEP_BUDGET_SECONDS = 5


class Files:
    SUMMARY = "summary.json"
    SUITE_SUMMARY = "suite-summary.json"
    FIXTURE_SUMMARY = "fixture-summary.json"
    EVENTS = "events.jsonl"
    EXECUTION_CHECKPOINT = "execution-checkpoint.json"
    REPORT = "report.txt"
    TIMING = "timing.csv"
    JUNIT = "junit.xml"
    SINGLE_REPORT = "single_reports.md"
    FULL_REPORT = "full_reports.md"
    CONSOLE_POLICY = "console-policy.json"
    CONSOLE_LOG = "console.jsonl"
    CONSOLE_SESSION = "session.json"
    CONSOLE_INDEX = "console.index.json"
    CONSOLE_SESSION_INDEX = "session-index.json"
    SNAPSHOT_MANIFEST = "manifest.json"
    AUTOMATION_EVIDENCE = "automation-evidence.json"
    TEST_RESULT = "result.json"
    ACTIVE_RUN = "active-run.txt"
    LAST_RUN = "last-run.txt"
    FLOW_CHECKPOINT = "flow-run.json"
    TRACE_RECEIPT = "applied.json"

def state_read_path(project_root: Path, relative: Path) -> Path:
    """Read a Unity-owned record during endpoint upgrades without moving it."""
    current = project_root / relative
    legacy = project_root / LEGACY_STATE / relative.relative_to(STATE)
    if legacy.is_file():
        if current.exists():
            raise ValueError(f"UPilot state locations conflict: {current} and {legacy}")
        return legacy
    return current


# Engine state, credentials, backups and user-authored baselines are excluded.
EXPIRABLE_ROOTS = (
    ACCEPTANCE_REPORTS, FLOW_REPORTS, LEGACY_FLOW_REPORTS, TEST_REPORTS, SMOKE_REPORTS, QUALITY_REPORTS, ASSETPROBE_REPORTS,
    MEMORY_EXPLORER_REPORTS, UGUI_LAYOUT_REPORTS, RENDERING_DIAGNOSTICS_REPORTS,
    FLOW_EXPORTS, CONSOLE_CAPTURES, QUICK_DEBUG_CHECKS, ROOT / "Diagnostics" / "QuickDebug",
    PROFILER, SNAPSHOTS, SNAPSHOT_COMPARISONS, DUMPS, TRACER, SERVICE_DIAGNOSTICS, DOWNLOAD_BENCHMARKS,
)


def output_path(project_root: str | Path, relative_path: str | Path) -> Path:
    root = Path(project_root).expanduser()
    if not root.is_absolute():
        raise ValueError("UPilot output requires an absolute Unity project path")
    return root.resolve() / relative_path
