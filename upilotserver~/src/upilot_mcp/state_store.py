from __future__ import annotations

from .unity_status import execution_block, read_unity_status, parse_unity_status, status_name, is_older, RELOAD_STATUSES
from .editor_diagnostics import EDITOR_CONTEXT_STALE_MS
from .output_paths import QUEUE_BACKUPS
from .bootstrap_receipt import load_bootstrap, save_bootstrap
from .flow_deadline import FlowDeadlineObservation

from dataclasses import dataclass, field
from copy import deepcopy
import hashlib
import json
import os
from pathlib import Path
import logging
from threading import RLock
from functools import wraps
from typing import Any, Callable
import uuid


EDITOR_STATE_CONTRACT_VERSION = 3


logger = logging.getLogger(__name__)
FINISHED = {"verified", "failed", "canceled", "aborted", "timed_out"}


def serialized(method):
    """Keep a read/compare/commit sequence under the owning store's lock."""
    @wraps(method)
    def call(self, *args, **kwargs):
        with self._lock:
            return method(self, *args, **kwargs)
    return call


def normalize_compile_startup_observation(value: Any) -> dict[str, Any] | None:
    # JsonUtility can encode a missing inline DTO as an all-default object.
    # A timestamped Unity observation is required; false flags alone prove nothing.
    if not isinstance(value, dict):
        return None
    observed_at = value.get("observedAt")
    if type(observed_at) is not int or observed_at <= 0:
        return None
    if any(type(value.get(key)) is not bool for key in (
        "isCompiling", "isUpdating", "scriptCompilationFailed",
    )):
        return None
    return dict(value)


@dataclass(slots=True)
class CommandRecord:
    command_id: str
    request_id: str
    name: str
    payload: dict[str, Any]
    status: str = "pending"
    result: dict[str, Any] | None = None
    error: dict[str, Any] | None = None
    created_at: int = 0
    sent_at: int = 0
    completed_at: int = 0
    # Response wait only: sending, inner awaitables and outer operations have
    # separate lifetimes. Zero/None means that no fact was recorded.
    response_wait_started_at: int = 0
    response_wait_deadline_at: int = 0
    response_wait_timeout_ms: int | None = None
    send_attempts: int | None = None
    # Fixed observation budget for ready + send + response, not a Unity execution deadline.
    call_started_at: int = 0
    call_deadline_at: int = 0
    call_timeout_ms: int | None = None
    # Same live-process monotonic budget as Dispatcher; never serialized as a wall-clock fact.
    call_deadline_monotonic: float = 0.0


@dataclass(slots=True)
class CompileSnapshot:
    status: str = "idle"
    phase: str = "idle"
    compile_request_id: str = ""
    initial_session_id: str = ""
    error_count: int = 0
    warning_count: int = 0
    started_at: int = 0
    finished_at: int = 0
    last_duration_ms: int = 0
    pipeline_phase: str = ""  # started | finished when last compile.pipeline.* received
    command_queued_at: int = 0
    unity_accepted_at: int = 0
    last_progress_at: int = 0
    suspected_stuck: bool = False
    errors: list[dict[str, Any]] = field(default_factory=list)
    compile_operation_id: str = ""
    originating_command_request_id: str = ""
    write_batch_id: str = ""
    write_batch_created_at: int = 0
    compile_origin: str = ""
    terminal: bool = False
    verification_pending: bool = False
    errors_verified: bool = False
    last_compile_requested_at: int = 0
    last_compile_started_at: int = 0
    last_compiler_finished_at: int = 0
    last_compile_verified_at: int = 0
    last_terminal_compile_at: int = 0
    reload_id: str = ""
    domain_reload_observed: bool = False
    compile_evidence: dict[str, Any] | None = None
    evidence_unavailable_reason: str = ""
    startup_observation: dict[str, Any] | None = None


@dataclass(slots=True)
class EditorSnapshot:
    unity_state: dict[str, Any] | None = None
    unity_status_diagnostic: dict[str, Any] | None = None
    connected: bool = False
    is_compiling: bool = False
    is_updating: bool | None = None
    maintenance_initialization: dict | None = None
    play_mode_state: str = "unknown"
    active_scene: str = ""
    updated_at: int = 0
    authoritative: bool = False
    source: str = "cache"
    session_id: str = ""
    last_main_thread_pump_at: int = 0
    main_thread_queue_depth: int = 0
    last_dequeued_command_id: str = ""
    process_id: int = 0


class StateStore:
    def __init__(self) -> None:
        self.commands: dict[str, CommandRecord] = {}
        self.lifecycle_id = uuid.uuid4().hex
        self._batches: dict[str, dict] = {}
        self._write_batch_deadlines: dict[str, int] = {}
        self.write_batch_deadline_changed: Callable[[], None] | None = None
        self._rounds: dict[str, dict] = {}
        self._terminal_association_key: tuple | None = None
        self.compile = CompileSnapshot()
        self.editor = EditorSnapshot()
        self.wire_log_session_id = ""
        self.project_id = ""
        self.producer_epoch = ""
        self.sequence = 0
        self.snapshot_id = ""
        self.transition = ""
        self.playmode_transition: dict[str, Any] = {}
        self.flow_reset: dict[str, Any] = {}
        self.flow_deadline = FlowDeadlineObservation()
        self.observed_at = 0
        self.received_at = 0
        self.pending_write_batch_id = ""
        self.compile_deferred_reason = ""
        self.correlation_verified = False
        self.accepted_snapshot_count = 0
        self.rejected_out_of_order_count = 0
        self.persist_failure_count = 0
        self.pre_reload_publish_failure_count = 0
        self._project_path = ""
        self._lock = RLock()
        self._jobs = {"taskId": {}, "operationId": {}}
        self._attachments = {}
        self._hang_captures = {}
        self._capture_starts = {}
        self._console_evidence = {}
        self._bootstrap_identity = {}
        # Installed by the live transport. Standalone stores retain their existing API.
        self.live_update_allowed: Callable[[], bool] | None = None
        self.active_producer_epoch = ""
        self._bootstrap_commit = False

    def _live_updates_allowed(self) -> bool:
        return self._bootstrap_commit or self.live_update_allowed is None or self.live_update_allowed()

    @serialized
    def commit_bridge_bootstrap(self, payload: dict[str, Any], diagnostics: dict[str, Any], identity=None) -> bool:
        """Persist the current ordered snapshot together with its full diagnostics."""
        self._bootstrap_identity = identity or {}
        self._bootstrap_commit = True
        try:
            snapshot = {**payload, "bootstrapCompileDiagnostics": diagnostics}
            return self.update_editor_execution_state(snapshot)
        finally:
            self._bootstrap_identity = {}
            self._bootstrap_commit = False

    @serialized
    def configure_project(self, project_path: str) -> None:
        resolved = str(Path(project_path).resolve())
        if self._project_path == resolved:
            return
        self._terminal_association_key = None
        if self._project_path and self._project_path != resolved:
            self.compile = CompileSnapshot()
            self.editor = EditorSnapshot()
            self.wire_log_session_id = ""
            self.project_id = ""
            self.producer_epoch = ""
            self.sequence = 0
            self.snapshot_id = ""
            self.transition = ""
            self.playmode_transition = {}
            self.flow_reset = {}
            self.flow_deadline.close()
            self.flow_deadline = FlowDeadlineObservation()
            self.observed_at = 0
            self.received_at = 0
            self.pending_write_batch_id = ""
            self.compile_deferred_reason = ""
            self.correlation_verified = False
        self.accepted_snapshot_count = 0
        self.active_producer_epoch = ""
        self._project_path = resolved
        self.commands.clear()
        self._jobs = {"taskId": {}, "operationId": {}}
        self._attachments.clear()
        self._capture_starts.clear()
        self._hang_captures.clear()
        self._console_evidence.clear()
        self._batches.clear()
        self._rounds.clear()
        self._remove_write_batch_deadlines(set(self._write_batch_deadlines))
        try:
            snapshot = load_bootstrap(Path(resolved))
        except (ValueError, OSError):
            logger.exception("Could not read the last Bridge handshake for %s", resolved)
            snapshot = None
        if snapshot:
            self.update_editor_execution_state(snapshot, restored=True)
            self.editor.authoritative = False
            self.editor.connected = False
            self.editor.source = "server-persisted"
        self.pending_write_batch_id = ""

    @property
    def project_path(self) -> str:
        return self._project_path

    @serialized
    def register_write_batch(
        self,
        paths: list[str],
        *,
        created_at: int,
        files_sha256: str,
        compile_when_edit_mode: bool,
        changes: list[dict[str, str]] | None = None,
    ) -> dict[str, Any]:
        self._terminal_association_key = None
        if not self._project_path:
            raise RuntimeError("StateStore project is not configured")
        now = _now_ms()
        if changes is not None:
            created_at = max(now, created_at)
        normalized_paths = sorted(dict.fromkeys(paths))
        candidates = (self._batches[key] for key in self._write_batch_deadlines)
        candidates = (row for row in candidates if row["status"] in {"pending", "deferred"} and not row.get("roundId"))
        previous = max(candidates, key=lambda row: row["updatedAt"], default=None)
        coalesced = bool(previous and now - previous["updatedAt"] <= 500
                         and (previous.get("changes") is None) == (changes is None)
                         and previous["compileWhenEditMode"] == compile_when_edit_mode)
        if changes is not None:
            prior = previous["changes"] if coalesced else []
            merged = {os.path.normcase(item["path"]): item for item in [*prior, *changes]}
            changes = [merged[key] for key in sorted(merged)]
            normalized_paths = [item["path"] for item in changes if item["kind"] == "write"]
            files_sha256 = hashlib.sha256(
                json.dumps(changes, sort_keys=True, separators=(",", ":"), ensure_ascii=False).encode("utf-8")
            ).hexdigest()
        if coalesced:
            batch_id = previous["writeBatchId"]
            operation_id = previous["operationId"]
            created_at = previous["writeBatchCreatedAt"]
            if changes is None:
                normalized_paths = sorted(set(previous["paths"] + normalized_paths))
        else:
            batch_id = f"wb-{uuid.uuid4()}"
            operation_id = f"op-{uuid.uuid4()}"
        self._batches[batch_id] = {
            **(previous if coalesced else {}),
            "writeBatchId": batch_id, "operationId": operation_id, "writeBatchCreatedAt": created_at,
            "updatedAt": now, "status": previous["status"] if coalesced else "pending",
            "paths": list(normalized_paths), "changes": deepcopy(changes), "filesSha256": files_sha256,
            "compileWhenEditMode": compile_when_edit_mode,
        }
        self.pending_write_batch_id = batch_id
        self.compile_deferred_reason = ("PlayMode" if self.editor.play_mode_state in ("play", "pause") else
            "EditorPaused" if (self.editor.unity_state or {}).get("isPaused") else "")
        self.correlation_verified = False
        result = {
            "writeBatchId": batch_id,
            "operationId": operation_id,
            "writeBatchCreatedAt": created_at,
            "paths": normalized_paths,
            "filesSha256": files_sha256,
            "compileWhenEditMode": compile_when_edit_mode,
            "coalesced": coalesced,
            **self._write_batch_change_fields(changes),
        }

        self._write_batch_deadlines[batch_id] = created_at + 600000
        if self.write_batch_deadline_changed:
            self.write_batch_deadline_changed()
        return result

    @staticmethod
    def _write_batch_change_fields(changes: list | None) -> dict[str, Any]:
        code_extensions = {".cs", ".asmdef", ".asmref", ".rsp"}
        asset_changes = [
            item for item in changes or []
            if Path(str(item.get("path") or "")).suffix.lower() not in code_extensions
        ]
        return {
            "changes": changes,
            "deletedPaths": [item["path"] for item in changes or [] if item["kind"] == "delete"],
            "assetChanges": asset_changes,
            "filesHashScope": "changes-v1" if changes is not None else "legacy",
        }

    def _require_project(self, state):
        if not self._project_path or state.get("projectPath") != self._project_path:
            raise RuntimeError("StateStore is not configured for this project")

    @serialized
    def _save_job(self, key, state):
        self._require_project(state)
        if state.get("lifecycleId") != self.lifecycle_id:
            return
        previous = self._jobs[key].get(state[key], {})
        if previous.get("terminal") or previous.get("endedAt"):
            return
        disposition = previous.get("disposition")
        if disposition and (state.get("disposition") != disposition or state.get("status") != "Released"
                            or not state.get("terminal") or state.get("cleanupPending")):
            raise ValueError("QUEUE_DISPOSITION_IS_IMMUTABLE")
        self._jobs[key][state[key]] = deepcopy({k: v for k, v in state.items() if not k.startswith("_")})

    def save_test_job(self, state):
        self._save_job("taskId", state)

    @serialized
    def load_test_jobs(self):
        return deepcopy(list(self._jobs["taskId"].values()))

    def save_operation(self, state):
        self._save_job("operationId", state)

    @serialized
    def load_operations(self):
        return deepcopy(list(self._jobs["operationId"].values()))

    @serialized
    def save_capture_attachment(self, state):
        self._require_project(state)
        if state.get("serviceLifecycleId", self.lifecycle_id) == self.lifecycle_id:
            state["serviceLifecycleId"] = self.lifecycle_id
            self._attachments[state["attachmentId"]] = deepcopy(state)

    @serialized
    def create_capture_attachment(self, state):
        self._require_project(state)
        if not state.get("requestKey"):
            raise RuntimeError("Capture attachment requestKey is required")
        if state.get("serviceLifecycleId", self.lifecycle_id) != self.lifecycle_id:
            return "stale", None
        active_in_session = 0
        for previous in self._attachments.values():
            matches = previous.get("sessionId") == state.get("sessionId")
            if previous.get("requestKey") == state["requestKey"]:
                return ("existing" if matches else "conflict"), deepcopy(previous)
            if matches and not previous.get("detached"):
                active_in_session += 1
        if active_in_session >= 64:
            return "limit", None
        self.save_capture_attachment(state)
        return "created", state

    @serialized
    def load_capture_attachments(self):
        return deepcopy(list(self._attachments.values()))

    @serialized
    def reserve_capture_start(self, project, request_key, signature, owner):
        self._require_project({"projectPath": project})
        previous = self._capture_starts.get(request_key)
        if previous is None:
            self._capture_starts[request_key] = {
                "requestSignature": signature, "ownerId": owner, "startState": "intent_sent", "sessionId": "",
            }
        return deepcopy(previous)

    @serialized
    def finish_capture_start(self, project, request_key, start_state, session_id):
        if self._project_path == project and request_key in self._capture_starts:
            self._capture_starts[request_key].update(startState=start_state, sessionId=session_id)

    @serialized
    def create_hang_capture(self, state):
        self._require_project(state)
        for previous in self._hang_captures.values():
            if not previous.get("terminal"):
                return "busy", deepcopy(previous)
        self.save_hang_capture(state)
        return "created", state

    @serialized
    def save_hang_capture(self, state):
        self._require_project(state)
        self._hang_captures[state["captureId"]] = deepcopy(state)

    @serialized
    def get_hang_capture(self, capture_id):
        return deepcopy(self._hang_captures.get(capture_id))

    @serialized
    def save_console_evidence(self, identity_kind, identity_value, state):
        if not self._project_path or not identity_kind or not identity_value:
            raise RuntimeError("Console evidence requires a configured project and an identity")
        self._console_evidence[identity_kind, identity_value] = deepcopy(state)

    @serialized
    def get_console_evidence(self, identity_kind, identity_value):
        return deepcopy(self._console_evidence.get((identity_kind, identity_value)))

    @property
    @serialized
    def next_write_batch_deadline(self) -> int | None:
        return min(self._write_batch_deadlines.values(), default=None)

    def _remove_write_batch_deadlines(self, batch_ids: set[str]) -> None:
        changed = False
        for batch_id in batch_ids:
            changed = self._write_batch_deadlines.pop(batch_id, None) is not None or changed
        if changed and self.write_batch_deadline_changed:
            self.write_batch_deadline_changed()

    @serialized
    def expire_write_batches(self) -> None:
        now = _now_ms()
        for batch_id, deadline in tuple(self._write_batch_deadlines.items()):
            if now >= deadline:
                self.mark_write_batch(batch_id, "timed_out", error="Write batch exceeded 600 seconds from registration.")

    @serialized
    def pending_write_batches(self) -> list[dict[str, Any]]:
        self.expire_write_batches()
        rows = sorted((self._batches[key] for key in self._write_batch_deadlines),
                      key=lambda row: row["writeBatchCreatedAt"])
        batches = (self.get_write_batch(row["writeBatchId"]) for row in rows if not row.get("supersededBy"))
        return [batch for batch in batches if batch and batch["storedStatus"] != "verified"
                and batch["status"] in {"pending", "deferred", "recovery_required"} and not batch["disposition"]]

    @serialized
    def freeze_write_batch_round(self, excluded: set[str] | None = None) -> dict[str, Any] | None:
        """Freeze every member before the first refresh, under the store lock."""
        self._terminal_association_key = None
        self.expire_write_batches()
        excluded = excluded or set()
        for key, row in self._rounds.items():
            if (row["status"] == "deferred" and not row.get("compileRequestId") and not row.get("compileOperationId")
                    and not excluded.intersection(row["members"])
                    and any(member in self._write_batch_deadlines for member in row["members"])):
                row["status"] = "prepared"
                for member in row["members"]:
                    if self._batches[member]["status"] in {"pending", "deferred"}:
                        self._batches[member].update(status="syncing", updatedAt=_now_ms())
                return self.get_write_batch_round(key)
        eligible = [self._batches[key] for key in self._write_batch_deadlines if key not in excluded]
        eligible = [row for row in eligible if row["status"] in {"pending", "deferred"} and row["compileWhenEditMode"]
                    and not any(row.get(field) for field in ("roundId", "compileOperationId", "compileRequestId",
                                                             "terminalSnapshot", "supersededBy", "disposition"))]
        if not eligible:
            return None
        eligible.sort(key=lambda row: row["writeBatchCreatedAt"])
        owner = eligible[0]
        members = [row["writeBatchId"] for row in eligible]
        key = f"wb-round-{uuid.uuid4()}"
        record = {"owner": members[0], "ownerCreatedAt": owner["writeBatchCreatedAt"], "members": members,
                  "deadlineAt": eligible[-1]["writeBatchCreatedAt"] + 600000, "status": "prepared"}
        self._rounds[key] = record
        for batch in eligible:
            batch.update(roundId=key, status="syncing", updatedAt=_now_ms())
        return self.get_write_batch_round(key)

    @serialized
    def write_batch_round_id(self, batch_id: str) -> str:
        return self._batches.get(batch_id, {}).get("roundId", "")

    @serialized
    def get_write_batch_round(self, round_id: str) -> dict[str, Any] | None:
        if round_id:
            self._terminal_association_key = None
        row = deepcopy(self._rounds.get(round_id))
        if not row:
            return None
        members = row["members"]
        evidence = row.get("terminalSnapshot")
        request = row.get("compileRequestId", "")
        operation = row.get("compileOperationId", "")
        verified_at = int((evidence or {}).get("lastCompileVerifiedAt") or 0)
        correlation = bool(
            evidence and evidence.get("terminal") is True and evidence.get("errorsVerified") is True
            and evidence.get("compileOrigin") == "mcp" and evidence.get("authoritative", True) is True
            and evidence.get("compilePhase") in {"completed", "failed"}
            and evidence.get("writeBatchId") == row["owner"] and row["owner"] in members
            and evidence.get("writeBatchCreatedAt") == row["ownerCreatedAt"]
            and request and evidence.get("compileRequestId") == request
            and operation and evidence.get("compileOperationId") == operation
            and verified_at >= row["deadlineAt"] - 600000 > 0
            and evidence.get("compilePhase") == row["status"]
        )
        return {
            "roundId": round_id, "writeBatchId": row["owner"], "writeBatchCreatedAt": row["ownerCreatedAt"],
            "compileOwnerWriteBatchId": row["owner"], "compileMemberWriteBatchIds": members,
            "deadlineAt": row["deadlineAt"], "status": row["status"], "compileWhenEditMode": True,
            "compileRequestId": request, "compileOperationId": operation, "terminalSnapshot": evidence,
            "terminal": correlation, "errorsVerified": correlation, "correlationVerified": correlation,
            "outcome": ("passed" if evidence["compilePhase"] == "completed" else "failed") if correlation else "unknown",
        }

    @serialized
    def live_write_batch_round_members(self, round_id: str) -> list[str]:
        self.expire_write_batches()
        round_state = self.get_write_batch_round(round_id)
        if not round_state:
            return []
        return [member for member in round_state["compileMemberWriteBatchIds"]
                if member in self._write_batch_deadlines]

    @serialized
    def record_write_batch_round_dispatch(self, round_id: str, request_id: str) -> bool:
        self._terminal_association_key = None
        if not self.live_write_batch_round_members(round_id):
            return False
        row = self._rounds[round_id]
        if row["status"] != "prepared" or row.get("compileRequestId") or row.get("terminalSnapshot"):
            return False
        row.update(status="dispatched", compileRequestId=request_id)
        return True

    @serialized
    def end_write_batch_round(self, round_id: str, status: str, *, error: str = "") -> bool:
        """Defer only a known undispatched round. Member termination never cancels the engine."""
        round_state = self.get_write_batch_round(round_id)
        if not round_state or round_state["correlationVerified"]:
            return False
        if status == "deferred" and round_state["compileOperationId"]:
            return False
        row = self._rounds[round_id]
        row["status"] = status
        if status == "deferred":
            row["compileRequestId"] = ""
        for member in round_state["compileMemberWriteBatchIds"]:
            self.mark_write_batch(member, "aborted" if status == "stopped" else status, error=error)
        return True

    def _associate_round_evidence(self, payload: dict[str, Any]) -> bool:
        self._terminal_association_key = None
        round_id = self.write_batch_round_id(str(payload.get("writeBatchId") or ""))
        if not round_id:
            return False
        round_state = self.get_write_batch_round(round_id)
        operation_id = str(payload.get("compileOperationId") or "")
        if not (round_state and operation_id and payload.get("compileOrigin") == "mcp"
                and payload.get("authoritative", True) is True
                and round_state["compileRequestId"] and payload.get("compileRequestId") == round_state["compileRequestId"]
                and payload.get("writeBatchId") == round_state["compileOwnerWriteBatchId"]
                and payload.get("writeBatchCreatedAt") == round_state["writeBatchCreatedAt"]
                and (not round_state["compileOperationId"] or round_state["compileOperationId"] == operation_id)
                and not round_state["terminalSnapshot"]):
            return True
        self.expire_write_batches()
        terminal = bool(payload.get("terminal") is True and payload.get("errorsVerified") is True
                        and payload.get("compilePhase") in {"completed", "failed"}
                        and int(payload.get("lastCompileVerifiedAt") or 0) >= round_state["deadlineAt"] - 600000 > 0)
        ended_members: set[str] = set()
        row = self._rounds[round_id]
        row["compileOperationId"] = operation_id
        if terminal:
            row.update(status=payload["compilePhase"], terminalSnapshot=deepcopy(payload))
        for member in round_state["compileMemberWriteBatchIds"]:
            row = self._batches[member]
            if member not in self._write_batch_deadlines or row.get("disposition"):
                continue
            if terminal and row["status"] not in FINISHED:
                status = "verified" if payload["compilePhase"] == "completed" else "failed"
                row.update(status=status, updatedAt=_now_ms(), usesRoundEvidence=True, error="")
                ended_members.add(member)
            elif not terminal and row["status"] in {"syncing", "pending", "deferred"}:
                row["status"] = "compiling"
        self._remove_write_batch_deadlines(ended_members)
        return True

    @serialized
    def mark_write_batch(self, write_batch_id: str, status: str, *, compile_operation_id: str = "", error: str = "") -> None:
        self._terminal_association_key = None
        row = self._batches.get(write_batch_id)
        if not row:
            return
        if status == "verified":
            raise ValueError("Verified write batches require a correlated Unity terminal snapshot.")
        if row.get("disposition") or row["status"] in FINISHED or row.get("terminalSnapshot"):
            return
        update = {"status": status, "error": error}
        if compile_operation_id:
            update["compileOperationId"] = compile_operation_id
        if any(row.get(k) != v for k, v in update.items()):
            row.update(update, updatedAt=_now_ms())
        if status in FINISHED:
            self._remove_write_batch_deadlines({write_batch_id})
            if self.pending_write_batch_id == write_batch_id:
                self.pending_write_batch_id = ""
                self.compile_deferred_reason = ""

    @serialized
    def get_write_batch(self, write_batch_id: str) -> dict[str, Any] | None:
        if write_batch_id:
            self._terminal_association_key = None
        row = deepcopy(self._batches.get(write_batch_id))
        if not row:
            return None
        round_state = self.get_write_batch_round(row.get("roundId", ""))
        evidence = row.get("terminalSnapshot")
        if row.get("usesRoundEvidence") and round_state:
            evidence = round_state["terminalSnapshot"]
        operation = row.get("compileOperationId", "") or (round_state or {}).get("compileOperationId", "")
        request = row.get("compileRequestId", "") or (round_state or {}).get("compileRequestId", "")
        owner = round_state["writeBatchId"] if round_state else write_batch_id
        owner_created = round_state["writeBatchCreatedAt"] if round_state else row["writeBatchCreatedAt"]
        phase = (evidence or {}).get("compilePhase")
        verified_at = int((evidence or {}).get("lastCompileVerifiedAt") or 0)
        stored = row["status"]
        member_verified = not row.get("roundId") or bool(
            round_state and round_state["correlationVerified"] and write_batch_id in round_state["compileMemberWriteBatchIds"]
            and round_state["terminalSnapshot"] == evidence and operation == round_state["compileOperationId"]
            and request == round_state["compileRequestId"])
        correlation = bool(
            member_verified and evidence and evidence.get("terminal") is True and evidence.get("errorsVerified") is True
            and (stored == "verified" and phase == "completed" or stored == "failed" and phase == "failed")
            and evidence.get("writeBatchId") == owner and evidence.get("writeBatchCreatedAt") == owner_created
            and operation and evidence.get("compileOperationId") == operation
            and (not request or evidence.get("compileRequestId") == request)
            and verified_at >= row["writeBatchCreatedAt"] > 0)
        status = "recovery_required" if (stored == "verified" or evidence) and not correlation else stored
        result = {key: row[key] for key in ("writeBatchId", "operationId", "writeBatchCreatedAt", "updatedAt",
                                            "compileWhenEditMode", "paths", "filesSha256")}
        warning_owner = self._rounds.get(row.get("roundId"), {})
        if "warnings" not in warning_owner:
            warning_owner = row
        warnings = deepcopy(warning_owner.get("warnings"))
        result.update(
            status=status, storedStatus=stored, evidenceAvailable=evidence is not None,
            compileOperationId=operation, error=row.get("error", ""), terminalSnapshot=evidence,
            compileOwnerWriteBatchId=owner if round_state else "",
            compileMemberWriteBatchIds=(round_state or {}).get("compileMemberWriteBatchIds", []),
            terminal=correlation or status in FINISHED - {"verified"}, errorsVerified=correlation,
            correlationVerified=correlation, compileRequestId=request or (evidence or {}).get("compileRequestId", ""),
            lastCompileVerifiedAt=verified_at, outcome=("passed" if phase == "completed" else "failed") if correlation else "unknown",
            supersededBy=row.get("supersededBy", ""), disposition=row.get("disposition"),
            warningDetailsAvailable=isinstance(warnings, list), warningsTruncated=bool(warning_owner.get("warningsTruncated") and isinstance(warnings, list)),
            **self._write_batch_change_fields(row.get("changes")))
        if isinstance(warnings, list):
            result["warnings"] = warnings
        return result

    @serialized
    def dispose_write_batch(self, write_batch_id: str, expected: dict, *, reason: str, request_id: str) -> dict:
        """Back up the original record before removing its blocking effect."""
        self._terminal_association_key = None
        if not self._project_path:
            raise ValueError("QUEUE_STORAGE_UNAVAILABLE")
        if self.get_write_batch(write_batch_id) != expected:
            raise ValueError("QUEUE_TARGET_CHANGED")
        row = self._batches.get(write_batch_id)
        historical = row and row["status"] in {"recovery_required", "verified"}
        manual = (row and row["status"] == "deferred" and not row["compileWhenEditMode"]
                  and not expected["compileOperationId"] and not expected["compileRequestId"])
        if not row or not (historical or manual) or row.get("disposition") or expected["terminalSnapshot"]:
            raise ValueError("QUEUE_DISPOSITION_UNSUPPORTED")
        root = Path(self._project_path) / QUEUE_BACKUPS
        if root.resolve() != root:
            raise ValueError("QUEUE_BACKUP_PATH_UNSAFE")
        root.mkdir(parents=True, exist_ok=True)
        path = root / f"{uuid.uuid4().hex}.json"
        content = json.dumps(dict(row), ensure_ascii=False, sort_keys=True).encode("utf-8")
        with path.open("xb") as stream:
            stream.write(content)
            stream.flush()
            os.fsync(stream.fileno())
        digest = hashlib.sha256(content).hexdigest()
        if hashlib.sha256(path.read_bytes()).hexdigest() != digest:
            raise OSError("QUEUE_BACKUP_VERIFICATION_FAILED")
        disposition = dict(status="released", originalOutcome=expected["outcome"],
                           requestId=request_id, reason=reason, disposedAt=_now_ms(),
                           backupPath=str(path), backupBytes=len(content), backupSha256=digest)
        row["disposition"] = dict(disposition)
        if self.pending_write_batch_id == write_batch_id:
            pending = self.pending_write_batches()
            self.pending_write_batch_id = pending[0]["writeBatchId"] if pending else ""
            self.compile_deferred_reason = ""
        self._remove_write_batch_deadlines({write_batch_id})
        return disposition

    @serialized
    def record_write_batch_warnings(
        self,
        *,
        write_batch_id: str,
        compile_operation_id: str,
        compile_request_id: str,
        details_available: bool,
        warnings_truncated: bool,
        warnings: list[dict[str, Any]] | None,
    ) -> bool:
        """Associate bounded warning details with the exact live compile owner."""
        self._terminal_association_key = None
        if (
            not self._project_path
            or not write_batch_id
            or not compile_operation_id
            or not compile_request_id
        ):
            return False
        if details_available and not isinstance(warnings, list):
            return False
        round_id = self.write_batch_round_id(write_batch_id)
        round_state = self.get_write_batch_round(round_id)
        if round_id and (not round_state or round_state["compileOwnerWriteBatchId"] != write_batch_id):
            return False
        owner = round_state or self.get_write_batch(write_batch_id)
        if (not owner or owner.get("disposition") or owner["compileOperationId"] != compile_operation_id
                or owner["compileRequestId"] != compile_request_id):
            return False
        fields = {"warnings": warnings[:1000] if details_available else None,
                  "warningsTruncated": bool(details_available and (warnings_truncated or len(warnings) > 1000))}
        row = self._rounds[round_id] if round_id else self._batches[write_batch_id]
        row.update(deepcopy(fields))
        return True

    def _associate_batch_evidence(self, payload: dict[str, Any]) -> None:
        self._terminal_association_key = None
        if self._associate_round_evidence(payload):
            return
        batch_id = str(payload.get("writeBatchId") or "")
        if not batch_id or batch_id not in self._write_batch_deadlines:
            return
        self.expire_write_batches()
        batch = self.get_write_batch(batch_id)
        if not batch or batch.get("storedStatus") in {"verified", "failed", "canceled", "aborted", "timed_out"} or batch.get("evidenceAvailable") or batch.get("terminalSnapshot") is not None:
            return
        operation_id = str(payload.get("compileOperationId") or "")
        if not (
            payload.get("terminal") is True and payload.get("errorsVerified") is True
            and payload.get("authoritative", True) is True
            # Unity's auto compiler has no input-manifest proof for a batch
            # registered after it began.  Its timestamp/identity must never be
            # promoted into terminal write-batch evidence.
            and payload.get("compileOrigin") == "mcp"
            and operation_id
            and batch["compileOperationId"] == operation_id
            and (not batch["compileRequestId"] or payload.get("compileRequestId") == batch["compileRequestId"])
            and payload.get("writeBatchCreatedAt") == batch["writeBatchCreatedAt"]
            and int(payload.get("lastCompileVerifiedAt") or 0) >= batch["writeBatchCreatedAt"] > 0
            and payload.get("compilePhase") in {"completed", "failed"}
        ):
            return
        if batch["disposition"]:
            return
        self._batches[batch_id].update(status="verified" if payload["compilePhase"] == "completed" else "failed",
                                      updatedAt=_now_ms(), terminalSnapshot=deepcopy(payload), error="")
        superseded = self._supersede_covered(batch_id) if payload["compilePhase"] == "completed" else set()
        self._remove_write_batch_deadlines({batch_id, *superseded})
        if self.pending_write_batch_id in superseded:
            self.pending_write_batch_id = ""
            self.compile_deferred_reason = ""

    def _supersede_covered(self, successor):
        def changed_paths(batch):
            return {os.path.normcase(item["path"]) for item in batch.get("changes") or [] if item.get("path")}
        paths = changed_paths(self._batches[successor])
        if not paths:
            return set()
        superseded = set()
        for key, row in self._batches.items():
            if key == successor:
                break
            if row["status"] == "recovery_required" and not row.get("supersededBy") and not row.get("disposition"):
                previous_paths = changed_paths(row)
                if previous_paths and previous_paths <= paths:
                    row.update(supersededBy=successor, updatedAt=_now_ms())
                    superseded.add(key)
        return superseded

    def _apply_compile_identity(self, payload: dict[str, Any]) -> None:
        fields = {
            "compileRequestId": "compile_request_id", "compileOperationId": "compile_operation_id",
            "originatingCommandRequestId": "originating_command_request_id",
            "writeBatchId": "write_batch_id", "writeBatchCreatedAt": "write_batch_created_at",
            "compileOrigin": "compile_origin", "reloadId": "reload_id",
            "lastCompileRequestedAt": "last_compile_requested_at",
            "lastCompileStartedAt": "last_compile_started_at",
            "lastCompilerFinishedAt": "last_compiler_finished_at",
            "lastCompileVerifiedAt": "last_compile_verified_at",
            "lastTerminalCompileAt": "last_terminal_compile_at",
        }
        current = self.compile
        if "compileOperationId" in payload and str(payload["compileOperationId"] or "") != current.compile_operation_id:
            empty = CompileSnapshot()
            for attribute in (*fields.values(), "terminal", "verification_pending", "errors_verified",
                              "domain_reload_observed", "errors", "error_count", "warning_count",
                              "started_at", "finished_at"):
                setattr(current, attribute, getattr(empty, attribute))
            self.correlation_verified = False
        for key, attribute in fields.items():
            if key in payload:
                value = payload[key]
                setattr(current, attribute, int(value or 0) if attribute.endswith("_at") else str(value or ""))

    def _persist_bootstrap(self, payload: dict[str, Any]) -> bool:
        try:
            save_bootstrap(Path(self._project_path), self._bootstrap_identity, payload)
            return True
        except (OSError, ValueError):
            logger.exception("Failed to commit the Bridge bootstrap for %s", self._project_path)
            self.persist_failure_count += 1
            return False

    @staticmethod
    def _terminal_compile_key(payload: dict[str, Any]) -> tuple | None:
        if not (payload.get("terminal") is True and payload.get("errorsVerified") is True
                and payload.get("authoritative", True) is True and not payload.get("verificationPending")
                and payload.get("compileOrigin") == "mcp" and payload.get("compilePhase") in {"completed", "failed"}
                and payload.get("writeBatchId") and payload.get("compileRequestId") and payload.get("compileOperationId")):
            return None
        fields = ("producerEpoch", "sessionId", "writeBatchId", "writeBatchCreatedAt",
                  "compileRequestId", "compileOperationId", "originatingCommandRequestId", "compileOrigin",
                  "compileStatus", "compilePhase", "lastCompileVerifiedAt", "lastTerminalCompileAt",
                  "compileStartedAt", "compileFinishedAt", "lastCompileRequestedAt", "lastCompileStartedAt",
                  "lastCompilerFinishedAt", "reloadId", "domainReloadObserved", "errorCount", "warningCount")
        return tuple(payload.get(field) for field in fields)

    def accepts_editor_execution_state(
        self, payload: dict[str, Any], *, restored: bool = False, bootstrap: bool = False
    ) -> bool:
        """Validate order within the accepted Bridge session, never across sessions.

        Only the connection controller's validated bootstrap may replace a live
        session. Persisted history is observation evidence, not a live high-water mark.
        """
        session = payload.get("sessionId")
        epoch = payload.get("producerEpoch")
        sequence = payload.get("sequence")
        if (type(payload.get("stateContractVersion")) is not int
                or payload["stateContractVersion"] != EDITOR_STATE_CONTRACT_VERSION
                or not isinstance(session, str) or not session.strip()
                or not isinstance(epoch, str) or not epoch.strip()
                or type(sequence) is not int or sequence <= 0
                or payload.get("snapshotId") != f"{session}:{sequence}"):
            return False
        unity = read_unity_status(payload)
        if unity is not None and is_older(unity, self.editor.unity_state):
            return False
        if restored:
            return True
        if not bootstrap and self.active_producer_epoch and epoch != self.active_producer_epoch:
            return False
        if not self.accepted_snapshot_count:
            return True
        if session != self.editor.session_id:
            return bootstrap
        return epoch == self.producer_epoch and sequence > self.sequence

    @serialized
    def update_editor_execution_state(self, payload: dict[str, Any], *, restored: bool = False) -> bool:
        if not restored and not self._live_updates_allowed():
            return False
        if not self.accepts_editor_execution_state(payload, restored=restored, bootstrap=self._bootstrap_commit):
            if not restored:
                self.rejected_out_of_order_count += 1
            return False
        if not self._project_path:
            self.persist_failure_count += 1
            return False
        if self._bootstrap_commit and not self._persist_bootstrap(payload):
            self._terminal_association_key = None
            self.editor.authoritative = False
            self.editor.source = "state-persistence-failed"
            return False
        self.wire_log_session_id = ""
        if not restored and payload.get("runtimeSettings") is not None:
            from .config import apply_bridge_settings
            # Configuration owns its application result/diagnostics. Editor facts retain their
            # independent ordered-snapshot contract; this does not create another Ready state.
            settings = payload["runtimeSettings"]
            applied = apply_bridge_settings(settings, source={
                name: payload.get(name) for name in ("sessionId", "producerEpoch", "snapshotId", "sequence")})
            if applied and settings.get("debugWireLogs") is True:
                self.wire_log_session_id = payload["sessionId"]
        incoming_epoch = payload["producerEpoch"]
        incoming_sequence = payload["sequence"]

        self.project_id = str(payload.get("projectId") or self.project_id)
        transition = payload.get("playModeTransition")
        self.playmode_transition = dict(transition) if isinstance(transition, dict) else {}
        reset = payload.get("flowReset")
        self.flow_reset = dict(reset) if isinstance(reset, dict) else {}
        if not restored:
            self.flow_deadline.update(payload.get("flowDeadline"), self.flow_reset)
        self.producer_epoch = incoming_epoch
        self.sequence = incoming_sequence
        self.snapshot_id = payload["snapshotId"]
        self.transition = str(payload.get("transition") or "snapshot")
        self.observed_at = int(payload.get("observedAt") or payload.get("updatedAt") or 0)
        self.received_at = _now_ms()
        if "pendingWriteBatchId" in payload:
            incoming_pending = str(payload.get("pendingWriteBatchId") or "")
            incoming_batch = self.get_write_batch(incoming_pending)
            if not incoming_batch or incoming_batch.get("terminal"):
                incoming_pending = ""
            if incoming_pending != self.pending_write_batch_id:
                owned_batch = self.get_write_batch(self.pending_write_batch_id)
                # Bridge snapshots cannot replace this Server's active write authorization.
                if not owned_batch or owned_batch["status"] not in {
                    "pending", "deferred", "syncing", "compiling", "recovery_required"
                }:
                    self.pending_write_batch_id = incoming_pending
        incoming_deferred_reason = str(payload.get("compileDeferredReason") or "")
        if self.pending_write_batch_id and incoming_deferred_reason:
            self.compile_deferred_reason = incoming_deferred_reason
        elif not self.pending_write_batch_id:
            self.compile_deferred_reason = ""
        if bool(payload.get("preReloadPublishFailed")):
            self.pre_reload_publish_failure_count += 1

        self.editor.connected = bool(payload.get("connected", True))
        self.editor.authoritative = bool(payload.get("authoritative", True)) and not restored
        self.editor.source = "server-persisted" if restored else str(payload.get("source") or "editor.execution_state")
        self.editor.session_id = str(payload.get("sessionId") or self.editor.session_id)
        self.editor.updated_at = self.received_at if not restored else self.observed_at
        self._observe_unity_status(payload)
        if self.pending_write_batch_id and not self.compile_deferred_reason:
            self.compile_deferred_reason = ("PlayMode" if self.editor.play_mode_state in ("play", "pause") else
                "EditorPaused" if (self.editor.unity_state or {}).get("isPaused") else "")
        initialization = payload.get("maintenanceInitialization")
        self.editor.maintenance_initialization = dict(initialization) if isinstance(initialization, dict) else None
        self.editor.active_scene = str(payload.get("activeScene") or self.editor.active_scene)
        self.editor.last_main_thread_pump_at = int(payload.get("lastMainThreadPumpAt") or self.editor.last_main_thread_pump_at)
        self.editor.main_thread_queue_depth = int(payload.get("mainThreadQueueDepth") or 0)
        self.editor.last_dequeued_command_id = str(payload.get("lastDequeuedCommandId") or self.editor.last_dequeued_command_id)
        self.editor.process_id = int(payload.get("processId") or self.editor.process_id)

        self._apply_compile_identity(payload)
        compile_state = self.compile
        compile_state.status = str(payload.get("compileStatus") or payload.get("compilePhase") or compile_state.status)
        compile_state.phase = self._normalize_compile_phase(compile_state.status, str(payload.get("compilePhase") or ""))
        compile_state.compile_request_id = str(payload.get("compileRequestId") or compile_state.compile_request_id)
        compile_state.compile_operation_id = str(payload.get("compileOperationId") or compile_state.compile_operation_id)
        compile_state.originating_command_request_id = str(payload.get("originatingCommandRequestId") or compile_state.originating_command_request_id)
        compile_state.write_batch_id = str(payload.get("writeBatchId") or compile_state.write_batch_id)
        compile_state.write_batch_created_at = int(payload.get("writeBatchCreatedAt") or compile_state.write_batch_created_at)
        compile_state.compile_origin = str(payload.get("compileOrigin") or compile_state.compile_origin)
        compile_state.terminal = bool(payload.get("terminal", False))
        compile_state.verification_pending = bool(payload.get("verificationPending", False))
        compile_state.errors_verified = bool(payload.get("errorsVerified", False))
        compile_state.started_at = int(payload.get("compileStartedAt") or compile_state.started_at)
        compile_state.finished_at = int(payload.get("compileFinishedAt") or compile_state.finished_at)
        compile_state.last_compile_requested_at = int(payload.get("lastCompileRequestedAt") or compile_state.last_compile_requested_at)
        compile_state.last_compile_started_at = int(payload.get("lastCompileStartedAt") or compile_state.last_compile_started_at)
        compile_state.last_compiler_finished_at = int(payload.get("lastCompilerFinishedAt") or compile_state.last_compiler_finished_at)
        compile_state.last_compile_verified_at = int(payload.get("lastCompileVerifiedAt") or compile_state.last_compile_verified_at)
        compile_state.last_terminal_compile_at = int(payload.get("lastTerminalCompileAt") or compile_state.last_terminal_compile_at)
        compile_state.reload_id = str(payload.get("reloadId") or compile_state.reload_id)
        compile_state.domain_reload_observed = bool(payload.get("domainReloadObserved", compile_state.domain_reload_observed))
        compile_state.error_count = int(payload.get("errorCount") or 0)
        compile_state.warning_count = int(payload.get("warningCount") or 0)
        evidence = payload.get("compileEvidence")
        if "compileEvidence" in payload:
            compile_state.compile_evidence = dict(evidence) if isinstance(evidence, dict) else None
        reason = payload.get("compileEvidenceUnavailableReason")
        compile_state.evidence_unavailable_reason = reason if isinstance(reason, str) else ""
        compile_state.startup_observation = normalize_compile_startup_observation(payload.get("compileStartupObservation"))
        bootstrap_diagnostics = payload.get("bootstrapCompileDiagnostics")
        if (restored or self._bootstrap_commit) and isinstance(bootstrap_diagnostics, dict):
            compile_state.errors = list(bootstrap_diagnostics.get("errors") or [])
        compile_state.last_progress_at = max(self.observed_at, compile_state.last_compile_verified_at, compile_state.last_compiler_finished_at, compile_state.last_compile_started_at)
        association_key = self._terminal_compile_key(payload)
        reuse_terminal = bool(
            not restored and self.transition == "heartbeat" and association_key is not None
            and self._terminal_association_key == association_key and self.correlation_verified
            and not self.pending_write_batch_id and not self._write_batch_deadlines
        )
        if not reuse_terminal:
            registered_batch = self.get_write_batch(compile_state.write_batch_id)
            registered_round_id = self.write_batch_round_id(compile_state.write_batch_id)
            registered_operation_id = str((registered_batch or {}).get("compileOperationId") or "")
            operation_matches = bool(
                compile_state.compile_operation_id
                and (not registered_operation_id or registered_operation_id == compile_state.compile_operation_id)
            )
            if (not registered_round_id and compile_state.compile_origin == "mcp" and registered_batch
                    and compile_state.compile_operation_id and not registered_operation_id):
                self.mark_write_batch(
                    compile_state.write_batch_id,
                    "compiling" if not compile_state.terminal else str(registered_batch["status"]),
                    compile_operation_id=compile_state.compile_operation_id,
                )
            if (not restored and not registered_round_id and compile_state.compile_origin == "mcp" and registered_batch and operation_matches
                    and payload.get("authoritative", True) is True
                    and payload.get("writeBatchCreatedAt") == registered_batch["writeBatchCreatedAt"]
                    and payload.get("compileRequestId")):
                if (not registered_batch["compileRequestId"]
                        and not registered_batch["terminalSnapshot"] and not registered_batch["disposition"]):
                    self._batches[compile_state.write_batch_id].update(compileRequestId=str(payload["compileRequestId"]), updatedAt=_now_ms())
                registered_batch = self.get_write_batch(compile_state.write_batch_id)
            request_matches = not (registered_batch or {}).get("compileRequestId") or (
                compile_state.compile_request_id == registered_batch["compileRequestId"]
            )
            if not restored:
                self._associate_batch_evidence(payload)
            preserves_verified_terminal = bool(
                not self.pending_write_batch_id
                and (
                    self.correlation_verified
                    or str((registered_batch or {}).get("status") or "") in {"verified", "failed"}
                )
                and compile_state.terminal
                and compile_state.errors_verified
                and registered_batch is not None
                and operation_matches
                and request_matches
            )
            self.correlation_verified = bool(
                compile_state.terminal
                and compile_state.errors_verified
                and compile_state.compile_origin == "mcp"
                and compile_state.write_batch_id
                and (
                    compile_state.write_batch_id == self.pending_write_batch_id
                    or preserves_verified_terminal
                )
                and registered_batch is not None
                and int(registered_batch["writeBatchCreatedAt"]) == compile_state.write_batch_created_at
                and operation_matches
                and request_matches
                and compile_state.last_compile_verified_at >= compile_state.write_batch_created_at > 0
            )
            persisted_batch = self.get_write_batch(compile_state.write_batch_id)
            self.correlation_verified = bool(self.correlation_verified and persisted_batch
                                             and persisted_batch.get("correlationVerified"))
            if self.correlation_verified:
                self.pending_write_batch_id = ""
                self.compile_deferred_reason = ""
        self.accepted_snapshot_count += 0 if restored else 1
        self._terminal_association_key = association_key if (
            not restored and self.correlation_verified and not self.pending_write_batch_id
            and not self._write_batch_deadlines) else None
        return True

    def verify_editor_context(self, payload: dict[str, Any]) -> bool:
        """Verify a response against the current ordered snapshot without refreshing it."""
        if not self._live_updates_allowed():
            return False
        if not self.producer_epoch:
            return False
        incoming_snapshot_id = str(payload.get("snapshotId") or "")
        incoming_session_id = str(payload.get("sessionId") or "")
        if incoming_snapshot_id != self.snapshot_id or (
            incoming_session_id and incoming_session_id != self.editor.session_id
        ):
            return False
        incoming_mode = str(payload.get("playModeState") or "").strip().lower()
        if self.editor.unity_status_diagnostic:
            # A rejected status has no comparable mode. Preserve its original
            # rejection instead of manufacturing an edit-versus-unknown conflict.
            return False
        if incoming_mode and incoming_mode != self.editor.play_mode_state:
            # A current identity carrying different mode facts is not a new
            # ordered observation. Keep its facts/clock, but refuse readiness
            # until Unity publishes a newer snapshot.
            self.editor.authoritative = False
            self.editor.source = "editor-context-conflict"
            return False
        if payload.get("authoritative") is False or payload.get("isStale") is True:
            self.editor.authoritative = False
            return False
        return True

    def create_command(self, command_id: str, request_id: str, name: str, payload: dict[str, Any]) -> CommandRecord:
        record = CommandRecord(
            command_id=command_id,
            request_id=request_id,
            name=name,
            payload=payload,
            status="sent",
            created_at=_now_ms(),
            sent_at=_now_ms(),
            send_attempts=0,
        )
        self.commands[command_id] = record
        return record

    def command_observation(self, command_id: str) -> dict[str, Any]:
        """Bounded server facts; never include payloads, results or ownership secrets."""
        observation = {
            "source": "server_command_record",
            "scope": "current-service-lifetime; call-budget-ready-send-response; send-attempts-not-execution-count",
            "commandId": command_id,
            "serviceLifecycleId": self.lifecycle_id,
            "status": "unknown",
        }
        record = self.commands.get(command_id)
        if record is None:
            observation["reason"] = "command_record_not_in_current_service_lifetime"
            return observation
        observation.update(
            status="observed", requestId=record.request_id, commandName=record.name,
            recordStatus=record.status, createdAt=record.created_at,
            completedAt=record.completed_at, sendAttempts=record.send_attempts,
            responseWaitStartedAt=record.response_wait_started_at or None,
            responseWaitDeadlineAt=record.response_wait_deadline_at or None,
            responseWaitTimeoutMs=record.response_wait_timeout_ms,
            callStartedAt=record.call_started_at or None,
            callDeadlineAt=record.call_deadline_at or None,
            callTimeoutMs=record.call_timeout_ms,
        )
        return observation

    def mark_success(self, command_id: str, payload: dict[str, Any]) -> None:
        cmd = self.commands.get(command_id)
        if not cmd or cmd.status in {"success", "failed"}:
            return
        cmd.status = "success"
        cmd.result = payload
        cmd.completed_at = _now_ms()

    def mark_failed(self, command_id: str, error: dict[str, Any]) -> None:
        cmd = self.commands.get(command_id)
        if not cmd or cmd.status in {"success", "failed"}:
            return
        cmd.status = "failed"
        cmd.error = error
        cmd.completed_at = _now_ms()

    def update_compile_status(self, payload: dict[str, Any]) -> None:
        self._terminal_association_key = None
        incoming_request_id = str(payload.get("requestId") or "")
        if (
            incoming_request_id
            and incoming_request_id != self.compile.compile_request_id
        ):
            self.compile.unity_accepted_at = 0
            self.compile.started_at = 0
            self.compile.finished_at = 0
            self.compile.initial_session_id = self.editor.session_id
        if incoming_request_id:
            self.compile.compile_request_id = incoming_request_id
        status = str(payload.get("status", "")).strip().lower()
        terminal = status in ("finished", "done", "complete", "completed")
        if status in ("queued",):
            self.compile.status = "queued"
            self.compile.phase = "queued"
            self.compile.unity_accepted_at = 0
            self.compile.started_at = 0
            self.compile.finished_at = 0
        elif status in ("accepted",):
            self.compile.status = "accepted"
            self.compile.phase = "accepted"
        elif status in ("started", "in_progress", "compiling"):
            self.compile.status = "compiling"
            self.compile.phase = "compiling"
        elif terminal:
            self.compile.status = "finished"
            self.compile.phase = "failed" if int(payload.get("errorCount", 0)) > 0 else "completed"
        self.compile.error_count = int(payload.get("errorCount", self.compile.error_count))
        self.compile.warning_count = int(payload.get("warningCount", self.compile.warning_count))
        self.compile.started_at = int(payload.get("startedAt", self.compile.started_at))
        if self.compile.started_at > 0 and self.compile.finished_at < self.compile.started_at:
            self.compile.finished_at = 0
        incoming_finished_at = int(payload.get("finishedAt") or 0)
        if incoming_finished_at > 0:
            self.compile.finished_at = incoming_finished_at
        elif terminal and (
            self.compile.finished_at <= 0
            or (
                self.compile.started_at > 0
                and self.compile.finished_at < self.compile.started_at
            )
        ):
            self.compile.finished_at = _now_ms()
        self.compile.last_progress_at = _now_ms()
        sa, fa = self.compile.started_at, self.compile.finished_at
        if fa > 0 and sa > 0 and fa >= sa:
            self.compile.last_duration_ms = int(fa - sa)

    def update_compile_pipeline(self, payload: dict[str, Any]) -> None:
        self._terminal_association_key = None
        phase = str(payload.get("phase", "")).lower()
        self.compile.pipeline_phase = phase
        if phase == "started":
            self.compile.status = "compiling"
            self.compile.phase = "compiling"
            self.compile.finished_at = 0
        elif phase == "finished":
            self.compile.status = "finished"
            self.compile.phase = "failed" if self.compile.error_count > 0 else "completed"
            self.compile.last_duration_ms = int(payload.get("durationMs", self.compile.last_duration_ms))
            if self.compile.finished_at <= 0:
                self.compile.finished_at = _now_ms()
        self.compile.last_progress_at = _now_ms()

    def update_compile_lifecycle(self, payload: dict[str, Any]) -> None:
        self._terminal_association_key = None
        phase = str(payload.get("phase", "")).lower()
        if phase == "started":
            self.compile.status = "compiling"
            self.compile.phase = "compiling"
            self.compile.compile_request_id = str(payload.get("requestId", self.compile.compile_request_id))
            self.compile.started_at = int(payload.get("startedAt", self.compile.started_at))
            self.compile.finished_at = 0
        elif phase == "finished":
            self.compile.status = "finished"
            incoming_error_count = int(payload.get("errorCount", self.compile.error_count))
            self.compile.phase = "failed" if incoming_error_count > 0 else "completed"
            incoming_finished_at = int(payload.get("finishedAt") or 0)
            self.compile.finished_at = (
                incoming_finished_at
                if incoming_finished_at > 0
                else max(self.compile.started_at, _now_ms())
            )
            self.compile.error_count = incoming_error_count
            self.compile.warning_count = int(payload.get("warningCount", self.compile.warning_count))
            self.compile.last_duration_ms = int(payload.get("durationMs", self.compile.last_duration_ms))
        self.compile.last_progress_at = _now_ms()

    def matches_authoritative_compile_identity(self, payload: dict[str, Any]) -> bool:
        """Reject diagnostics that name a different v2 authoritative compile."""
        if not (self.producer_epoch and self.editor.authoritative):
            return True
        incoming = {
            "compileRequestId": str(payload.get("compileRequestId") or payload.get("requestId") or ""),
            "compileOperationId": str(payload.get("compileOperationId") or ""),
            "writeBatchId": str(payload.get("writeBatchId") or ""),
            "writeBatchCreatedAt": int(payload.get("writeBatchCreatedAt") or 0),
        }
        current = {
            "compileRequestId": self.compile.compile_request_id,
            "compileOperationId": self.compile.compile_operation_id,
            "writeBatchId": self.compile.write_batch_id,
            "writeBatchCreatedAt": self.compile.write_batch_created_at,
        }
        return all(
            not incoming[key] or not current[key] or incoming[key] == current[key]
            for key in incoming
        )

    def update_compile_errors(self, payload: dict[str, Any]) -> bool:
        if not self._live_updates_allowed():
            return False
        self._terminal_association_key = None
        if not self.matches_authoritative_compile_identity(payload):
            self.rejected_out_of_order_count += 1
            return False
        if not self.producer_epoch:
            self._apply_compile_identity(payload)
        errors = payload.get("errors") or []
        self.compile.errors = list(errors)
        self.compile.error_count = int(payload.get("total", len(self.compile.errors)))
        self.compile.warning_count = int(
            payload.get("currentCompileWarningCount", payload.get("warningCount", self.compile.warning_count))
        )
        if "evidenceUnavailableReason" in payload:
            reason = payload["evidenceUnavailableReason"]
            self.compile.evidence_unavailable_reason = reason if isinstance(reason, str) else ""
        if "startupObservation" in payload:
            self.compile.startup_observation = normalize_compile_startup_observation(payload["startupObservation"])
        if self.producer_epoch:
            return True
        self.compile.compile_operation_id = str(
            payload.get("compileOperationId") or self.compile.compile_operation_id
        )
        self.compile.write_batch_id = str(
            payload.get("writeBatchId") or self.compile.write_batch_id
        )
        self.compile.write_batch_created_at = int(
            payload.get("writeBatchCreatedAt") or self.compile.write_batch_created_at
        )
        self.compile.compile_origin = str(payload.get("compileOrigin") or self.compile.compile_origin)
        self.compile.terminal = bool(payload.get("terminal", self.compile.terminal))
        self.compile.verification_pending = bool(
            payload.get("verificationPending", self.compile.verification_pending)
        )
        self.compile.errors_verified = bool(payload.get("errorsVerified", self.compile.errors_verified))
        self.compile.last_compile_requested_at = int(
            payload.get("lastCompileRequestedAt") or self.compile.last_compile_requested_at
        )
        self.compile.last_compile_started_at = int(
            payload.get("lastCompileStartedAt") or self.compile.last_compile_started_at
        )
        self.compile.last_compiler_finished_at = int(
            payload.get("lastCompilerFinishedAt") or self.compile.last_compiler_finished_at
        )
        self.compile.last_compile_verified_at = int(
            payload.get("lastCompileVerifiedAt") or self.compile.last_compile_verified_at
        )
        self.compile.last_terminal_compile_at = int(
            payload.get("lastTerminalCompileAt") or self.compile.last_terminal_compile_at
        )
        if self.compile.status in ("finished", "completed") or self.compile.phase in (
            "verifying",
            "completed",
            "failed",
        ):
            self.compile.status = "finished"
            self.compile.phase = "failed" if self.compile.error_count > 0 else "completed"
            self.compile.finished_at = self.compile.finished_at or _now_ms()
            self.compile.last_progress_at = _now_ms()
        return True

    def update_editor_state(self, payload: dict[str, Any]) -> bool:
        if payload.get("connected") is not False and not self._live_updates_allowed():
            return False
        incoming_session_id = str(payload.get("sessionId") or "")
        if (
            incoming_session_id
            and self.editor.session_id
            and incoming_session_id != self.editor.session_id
        ):
            return False

        incoming_updated_at = int(payload.get("updatedAt") or _now_ms())
        if (
            incoming_session_id
            and incoming_session_id == self.editor.session_id
            and self.editor.updated_at
            and incoming_updated_at < self.editor.updated_at
        ):
            return False

        self.editor.connected = bool(payload.get("connected", self.editor.connected))
        self._observe_unity_status(payload)
        incoming_compile_phase = str(payload.get("compilePhase") or "").strip()
        incoming_compile_status = str(payload.get("compileStatus") or "").strip()
        if "compileEvidenceUnavailableReason" in payload:
            reason = payload["compileEvidenceUnavailableReason"]
            self.compile.evidence_unavailable_reason = reason if isinstance(reason, str) else ""
        if "compileStartupObservation" in payload:
            self.compile.startup_observation = normalize_compile_startup_observation(payload["compileStartupObservation"])
        if incoming_compile_phase or incoming_compile_status:
            normalized_phase = self._normalize_compile_phase(
                incoming_compile_status,
                incoming_compile_phase,
            )
            self.compile.phase = normalized_phase
            self.compile.status = incoming_compile_status or normalized_phase
            self.compile.compile_request_id = str(
                payload.get("compileRequestId") or self.compile.compile_request_id
            )
            self.compile.started_at = int(
                payload.get("compileStartedAt") or self.compile.started_at
            )
            self.compile.finished_at = int(
                payload.get("compileFinishedAt") or self.compile.finished_at
            )
            self.compile.last_progress_at = int(
                payload.get("lastProgressAt") or self.compile.last_progress_at
            )
        initialization = payload.get("maintenanceInitialization")
        self.editor.maintenance_initialization = dict(initialization) if isinstance(initialization, dict) else None
        self.editor.active_scene = str(payload.get("activeScene", self.editor.active_scene))
        self.editor.updated_at = incoming_updated_at
        self.editor.authoritative = bool(payload.get("authoritative", self.editor.authoritative))
        self.editor.source = str(payload.get("source") or "bridge")
        self.editor.session_id = incoming_session_id or self.editor.session_id
        self.editor.last_main_thread_pump_at = int(
            payload.get("lastMainThreadPumpAt") or self.editor.last_main_thread_pump_at
        )
        self.editor.main_thread_queue_depth = int(
            payload.get("mainThreadQueueDepth") or 0
        )
        self.editor.last_dequeued_command_id = str(
            payload.get("lastDequeuedCommandId") or self.editor.last_dequeued_command_id
        )
        self.editor.process_id = int(payload.get("processId") or self.editor.process_id)
        return True

    def _observe_unity_status(self, payload: dict[str, Any]) -> None:
        value, diagnostic = parse_unity_status(payload)
        if value is not None and is_older(value, self.editor.unity_state):
            return
        self.editor.unity_state = value
        self.editor.unity_status_diagnostic = diagnostic
        self.editor.play_mode_state = str(value.get("playModeState", "unknown")) if value else "unknown"
        self.editor.is_compiling = bool(value and (value.get("version") in (2, 3) and status_name(value).endswith("Compiling") or
            value.get("version") == 1 and (value["compilerRunning"] or value["unityIsCompiling"])))
        self.editor.is_updating = value["isUpdating"] if value else None

    def invalidate_editor_context(self) -> None:
        """Hello invalidates trust; only an admitted snapshot replaces its identity."""
        self._terminal_association_key = None
        self.editor.authoritative = False
        self.editor.source = "session.hello"
        self.editor.updated_at = 0

    @staticmethod
    def _normalize_compile_phase(status: str, phase: str) -> str:
        normalized = (phase or status or "idle").strip()
        folded = normalized.replace("-", "_").lower()
        if folded in ("accepted", "queue", "queued"):
            return "queued"
        if folded in ("started", "in_progress", "compiling"):
            return "compiling"
        if folded in ("compiler_finished", "compilerfinished"):
            return "compiler_finished"
        if folded in ("domainreload", "domain_reload", "recovering_after_reload"):
            return "domain_reload"
        if folded in ("verify", "verifying"):
            return "verifying"
        if folded in ("finish", "finished", "complete", "completed", "success"):
            return "completed"
        if folded in ("error", "failed", "failure"):
            return "failed"
        return "idle" if folded in ("", "idle", "ready") else folded

    def execution_state(self, *, stale_after_ms: int = EDITOR_CONTEXT_STALE_MS) -> dict[str, Any]:
        self.expire_write_batches()
        now = _now_ms()
        updated_at = int(self.editor.updated_at or 0)
        age_ms = max(0, now - updated_at) if updated_at else 0
        play_state = (self.editor.play_mode_state or "unknown").strip().lower()
        if play_state not in ("edit", "play", "pause"):
            play_state = "unknown"
        is_stale = (
            not updated_at
            or age_ms > max(250, int(stale_after_ms))
            or not self.editor.authoritative
        )
        live = self.live_update_allowed is None or self.live_update_allowed()
        is_stale = is_stale or not live
        if self.editor.unity_state and self.editor.unity_state.get("version") == 3:
            native_observed_at = self.editor.unity_state["observedAt"]
            is_stale = is_stale or now < native_observed_at or now - native_observed_at > max(250, int(stale_after_ms))
        authoritative = bool(live and self.editor.connected and self.editor.authoritative and not is_stale
                             and not self.editor.unity_status_diagnostic)
        compile_phase = self._normalize_compile_phase(
            self.compile.status,
            self.compile.phase,
        )
        compile_identity_pending = bool(self.editor.is_compiling and compile_phase not in (
            "queued",
            "compiling",
            "compiler_finished",
            "domain_reload",
            "verifying",
        ))
        if compile_identity_pending and not self.producer_epoch:
            compile_phase = "compiling"
        is_compiling = self.editor.is_compiling
        compile_pending = compile_phase in ("queued", "compiling", "compiler_finished", "domain_reload", "verifying")
        unity_status = status_name(self.editor.unity_state) if authoritative else "Unknown"
        unified = bool(self.editor.unity_state and self.editor.unity_state.get("version") in (2, 3))
        is_paused = self.editor.unity_state["isPaused"] if unified else play_state == "pause"

        pending_batch = self.get_write_batch(self.pending_write_batch_id) if self.pending_write_batch_id else None
        blocked_reason = ""
        next_action = ""
        status = "ready"
        if not live:
            status = "recovering_after_reload" if self.editor.connected else "disconnected"
            blocked_reason = "BridgeBootstrapPending" if self.editor.connected else "UnityDisconnected"
            next_action = "Wait for the current Bridge bootstrap; ordinary Editor calls are gated."
        elif not self.editor.connected:
            status = "disconnected"
            blocked_reason = "UnityDisconnected"
            next_action = "Reconnect the intended Unity project and call unity_mcp_status(forceFresh=true)."
        elif self.editor.unity_status_diagnostic and not is_stale:
            status = "unknown"
            blocked_reason = "UnityStatusRejected"
            next_action = "Inspect unityStatusDiagnostic and loaded Server status-parser evidence; observe a fresh valid Unity snapshot before executing."
        elif not authoritative:
            status = "recovering_after_reload" if self.editor.source == "session.hello" else "unknown"
            blocked_reason = (
                "EditorContextStale"
                if is_stale and (updated_at or self.editor.source == "session.hello")
                else "EditorContextUnknown"
            )
            next_action = "Call unity_mcp_status(forceFresh=true) and wait for a live authoritative Editor response."
        elif unity_status == "Unknown":
            status = "unknown"
            blocked_reason = "UnityStatusUnknown"
            next_action = "Wait for a fresh UStatusService observation; cached service state is not Unity state."
        elif unity_status in RELOAD_STATUSES or unity_status in ("EnteringPlayMode", "ExitingPlayMode", "UpdatingAssets", "Quitting"):
            status = "blocked"
            blocked_reason = "Unity" + unity_status
            next_action = "Observe the current Unity transition: " + unity_status
        elif unified and (reason := execution_block(self.editor.unity_state)):
            blocked_reason = reason
            status = "failed" if reason in ("CompileErrors", "CompileVerificationFailed") else "unknown" if reason == "CompileEvidenceUnknown" else "blocked"
            next_action = "Observe Unity's committed UStatus: " + unity_status + "; inspect the matching compile diagnostics."
        elif play_state in ("play", "pause"):
            status = "blocked"
            blocked_reason = "PlayMode"
            next_action = "Exit PlayMode after user confirmation, then retry the operation."
        elif is_paused:
            status = "blocked"
            blocked_reason = "EditorPaused"
            next_action = "Disable the Editor pause toggle when authorized, then observe the same operation."
        elif play_state != "edit":
            status = "unknown"
            blocked_reason = "EditorModeUnknown"
            next_action = "Wait for an authoritative EditMode response before mutating the Editor."
        elif self.pending_write_batch_id and not self.correlation_verified:
            if str((pending_batch or {}).get("status") or "") == "recovery_required":
                status = "recovery_required"
                blocked_reason = "WriteBatchRecoveryRequired"
                next_action = "Observe the original compile identity; do not trigger a replacement compile for this batch."
            else:
                status = "pending_code_sync"
                blocked_reason = "PendingCodeSync"
                next_action = "Wait for the registered write batch to synchronize and reach a correlated compile terminal state."
        elif not unified and compile_identity_pending and self.producer_epoch:
            status = "unknown"
            blocked_reason = "CompilationStatePending"
            next_action = "Unity reports compiler activity without a matching lifecycle snapshot; observe the original batch and wait for its compile identity."
        elif not unified and compile_phase == "unknown":
            status = "unknown"
            blocked_reason = "CompileEvidenceUnknown"
            next_action = "Compilation outcome is unknown; a newly authorized write batch may request compilation."
            if self.compile.evidence_unavailable_reason:
                next_action += " Unity evidence reason: " + self.compile.evidence_unavailable_reason
        elif not unified and compile_phase == "failed":
            status = "failed"
            blocked_reason = "CompileErrors"
            next_action = "Read unity_compile_errors and fix the reported compiler errors."
        elif not unified and (is_compiling or compile_pending):
            status = compile_phase
            blocked_reason = "CompilationInProgress" if is_compiling else "CompilationQueued" if compile_phase == "queued" else "CompileVerificationPending"
            next_action = "Observe the original compile request until its result is verified."

        ready = status == "ready"
        last_progress = int(self.compile.last_progress_at or self.compile.started_at or 0)
        pump_age_ms = (
            max(0, now - int(self.editor.last_main_thread_pump_at or 0))
            if self.editor.last_main_thread_pump_at
            else 0
        )
        suspected_stuck = bool(
            (is_compiling or compile_pending)
            and last_progress
            and now - last_progress > 60000
        )
        self.compile.suspected_stuck = suspected_stuck
        if suspected_stuck:
            next_action = "Inspect unity_hang_status before retrying or restarting Unity."
        pending_batch_age_ms = 0
        if pending_batch:
            pending_batch_age_ms = max(0, now - int(pending_batch["writeBatchCreatedAt"] or 0))

        return {
            "status": status,
            "ready": ready,
            "blocked": bool(blocked_reason),
            "blockedReason": blocked_reason,
            "nextAction": next_action,
            "unityConnected": bool(live and self.editor.connected),
            "flowReset": dict(self.flow_reset),
            "flowDeadline": deepcopy(self.flow_deadline.facts),
            "flowDeadlineObservation": self.flow_deadline.result(),
            "authoritative": authoritative,
            "source": self.editor.source or "cache",
            "sessionId": self.editor.session_id,
            "contextUpdatedAt": updated_at,
            "updatedAt": updated_at,
            "ageMs": age_ms,
            "isStale": is_stale,
            "playModeState": play_state,
            "isPlaying": play_state in ("play", "pause"),
            "isPaused": is_paused,
            "uStatus": unity_status,
            "unityState": deepcopy(self.editor.unity_state) if self.editor.unity_state else None,
            "unityStatusDiagnostic": deepcopy(self.editor.unity_status_diagnostic),
            "isCompiling": is_compiling,
            "isUpdating": self.editor.is_updating if authoritative and not is_stale else None,
            "maintenanceInitialization": self.editor.maintenance_initialization if authoritative and not is_stale else None,
            "compileStatus": self.compile.status,
            "compilePhase": compile_phase,
            "compileRequestId": self.compile.compile_request_id,
            "compileOperationId": self.compile.compile_operation_id,
            "originatingCommandRequestId": self.compile.originating_command_request_id,
            "writeBatchId": self.compile.write_batch_id,
            "writeBatchCreatedAt": self.compile.write_batch_created_at,
            "compileOrigin": self.compile.compile_origin,
            "terminal": self.compile.terminal and not compile_identity_pending,
            "verificationPending": self.compile.verification_pending or compile_identity_pending,
            "errorsVerified": self.compile.errors_verified and not compile_identity_pending,
            "compileEvidence": self.compile.compile_evidence,
            "compileEvidenceUnavailableReason": self.compile.evidence_unavailable_reason,
            "compileStartupObservation": dict(self.compile.startup_observation) if self.compile.startup_observation is not None else None,
            "lastCompileRequestedAt": self.compile.last_compile_requested_at,
            "lastCompileStartedAt": self.compile.last_compile_started_at,
            "lastCompilerFinishedAt": self.compile.last_compiler_finished_at,
            "lastCompileVerifiedAt": self.compile.last_compile_verified_at,
            "lastTerminalCompileAt": self.compile.last_terminal_compile_at,
            "reloadId": self.compile.reload_id,
            "domainReloadObserved": self.compile.domain_reload_observed,
            "pendingWriteBatchId": self.pending_write_batch_id,
            "compileDeferredReason": self.compile_deferred_reason,
            "stateContractVersion": EDITOR_STATE_CONTRACT_VERSION,
            "projectId": self.project_id,
            "producerEpoch": self.producer_epoch,
            "sequence": self.sequence,
            "snapshotId": self.snapshot_id,
            "transition": self.transition,
            "observedAt": self.observed_at,
            "receivedAt": self.received_at,
            "correlationVerified": self.correlation_verified and not compile_identity_pending,
            "acceptedSnapshotCount": self.accepted_snapshot_count,
            "rejectedOutOfOrderCount": self.rejected_out_of_order_count,
            "persistFailureCount": self.persist_failure_count,
            "preReloadPublishFailureCount": self.pre_reload_publish_failure_count,
            "pendingBatchAgeMs": pending_batch_age_ms,
            "compileStartedAt": self.compile.started_at,
            "compileFinishedAt": self.compile.finished_at,
            "lastProgressAt": last_progress,
            "compileErrorCount": self.compile.error_count,
            "compileWarningCount": self.compile.warning_count,
            "activeScene": self.editor.active_scene,
            "lastMainThreadPumpAt": self.editor.last_main_thread_pump_at,
            "editorPumpAgeMs": pump_age_ms,
            "mainThreadQueueDepth": self.editor.main_thread_queue_depth,
            "lastDequeuedCommandId": self.editor.last_dequeued_command_id,
            "suspectedStuck": suspected_stuck,
            "processId": self.editor.process_id,
            "timestamp": now,
        }

    def response_context(self, *, stale_after_ms: int = EDITOR_CONTEXT_STALE_MS) -> dict[str, Any]:
        return self.execution_state(stale_after_ms=stale_after_ms)


def _now_ms() -> int:
    import time

    return int(time.time() * 1000)
