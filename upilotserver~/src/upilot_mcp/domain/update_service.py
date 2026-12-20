from __future__ import annotations

import asyncio
import logging
import os
from pathlib import Path

from ..config import CONFIG, refresh_config_if_changed
from ..models import ToolResponse
from ..package_update import UpdateJournalError, normalize_update_id, normalize_update_version, read_update_record
from ..protocol import new_id, now_ms
from ..responses import fail, ok
from ..service_maintenance import same_path

logger = logging.getLogger("upilot.mcp")


class UpdateDomainService:
    """Admission and observation only; Unity owns every update side effect and record."""

    def _update_project(self, expected_project_path: str) -> Path | None:
        if not isinstance(expected_project_path, str) or not expected_project_path or not Path(expected_project_path).is_absolute():
            return None
        root = self._status_project_root()
        configured = getattr(self.server, "expected_project_path", "")
        if root is None or not same_path(root, expected_project_path) or (configured and not same_path(configured, root)):
            return None
        return Path(root)

    def _update_identity_matches(self, project: Path, server_pid: int, bridge_session_id: str) -> bool:
        session = self.server.session_manager.active
        return bool(self.server.is_ready() and session and same_path(getattr(session, "project_path", ""), project)
                    and server_pid == os.getpid() and getattr(session, "session_id", "") == bridge_session_id)

    def _update_record_observation(self, record: dict) -> dict:
        observed = dict(record)
        if record["status"] in {"succeeded", "failed", "cancelled"}:
            return {**observed, "historicalOnly": True, "observationStatus": "historical_record"}
        session = self.server.session_manager.active
        if (not self.server.is_ready() or not session or not getattr(session, "process_id", 0)
                or not getattr(session, "process_created_at", 0)):
            return {**observed, "observationStatus": "current_process_unverified"}
        same_process = (session.process_id == record["unityProcessId"]
                        and session.process_created_at == record["unityProcessCreatedAt"])
        return {**observed, "historicalOnly": not same_process,
                "observationStatus": "current_process_verified" if same_process else "historical_unknown"}

    async def _read_update_journal(self, request_id: str, project: Path, update_id: str):
        try:
            return await asyncio.to_thread(read_update_record, project, update_id), None
        except (UpdateJournalError, OSError, ValueError) as exc:
            logger.error("UPilot update journal read failed project=%s updateId=%s", project, update_id,
                         exc_info=(type(exc), exc, exc.__traceback__))
            return None, fail(request_id, "UPILOT_UPDATE_JOURNAL_INVALID",
                              "Cannot verify the original update record; do not retry or replace its ID.",
                              {"updateId": update_id, "nextAction": "Inspect the Unity update panel and original journal."})

    async def upilot_update_status(self, update_id: str, expected_project_path: str) -> ToolResponse:
        request_id = new_id("req")
        try:
            update_id = normalize_update_id(update_id)
        except (ValueError, AttributeError, TypeError) as exc:
            return fail(request_id, "INVALID_TOOL_ARGUMENTS", str(exc))
        project = self._update_project(expected_project_path)
        if project is None:
            return fail(request_id, "UPILOT_UPDATE_IDENTITY_CHANGED", "The requested project is not bound to this Server.")
        record, error = await self._read_update_journal(request_id, project, update_id)
        if error is not None:
            return error
        if record is None:
            return fail(request_id, "UPILOT_UPDATE_NOT_FOUND", "No Unity-owned record was found; execution remains unconfirmed.",
                        {"updateId": update_id, "outcome": "unknown", "replayAttempted": False,
                         "nextAction": "Inspect the original request and Unity panel; do not infer that no update was dispatched."})
        return ok(request_id, self._update_record_observation(record))

    async def upilot_update(self, update_id: str, expected_project_path: str, expected_server_process_id: int,
                            expected_bridge_session_id: str, version: str = "") -> ToolResponse:
        request_id = new_id("req")
        try:
            update_id = normalize_update_id(update_id)
            version = normalize_update_version(version)
            if type(expected_server_process_id) is not int or expected_server_process_id <= 0:
                raise ValueError("A positive expectedServerProcessId is required.")
            if not isinstance(expected_bridge_session_id, str) or not expected_bridge_session_id.strip():
                raise ValueError("An exact expectedBridgeSessionId is required.")
        except (ValueError, AttributeError, TypeError) as exc:
            return fail(request_id, "INVALID_TOOL_ARGUMENTS", str(exc))
        project = self._update_project(expected_project_path)
        if project is None:
            return fail(request_id, "UPILOT_UPDATE_IDENTITY_CHANGED", "The requested project is not bound to this Server.")

        record, error = await self._read_update_journal(request_id, project, update_id)
        if error is not None:
            return error
        if record is not None:
            if (record["requestedVersion"] != version or record["oldServerProcessId"] != expected_server_process_id
                    or record["oldBridgeSessionId"] != expected_bridge_session_id):
                return fail(request_id, "UPILOT_UPDATE_REQUEST_CONFLICT", "updateId was already accepted with different arguments.",
                            {"updateId": update_id})
            return ok(request_id, self._update_record_observation(record))
        # Duplicate observation remains possible after write access or component identities change.
        refresh_config_if_changed()
        if not CONFIG.write_access_approved:
            return fail(request_id, "WRITE_ACCESS_NOT_APPROVED", "Enable project write access before requesting an UPilot update.",
                        {"configKey": "safety.writeAccessApproved", "updateId": update_id})
        if not self._update_identity_matches(project, expected_server_process_id, expected_bridge_session_id):
            return fail(request_id, "UPILOT_UPDATE_IDENTITY_CHANGED", "Server or Bridge identity changed; inspect status before a new request.")
        controller = getattr(self.server, "connection", None)
        if controller is None:
            return fail(request_id, "UPILOT_UPDATE_BUSY", "The owning connection admission controller is unavailable.")
        timeout_seconds = CONFIG.package_update_recovery_timeout_seconds
        snapshot = controller.snapshot()
        if snapshot.maintenance_owner_id:
            code = "UPILOT_UPDATE_UNKNOWN" if snapshot.maintenance_owner_id == update_id else "UPILOT_UPDATE_BUSY"
            return fail(request_id, code, "A maintenance admission is already reserved; observe its original identity.",
                        {"updateId": update_id, "maintenanceOwnerId": snapshot.maintenance_owner_id,
                         "replayAttempted": False, "outcome": "unknown"})
        # Check already established local work before reserving: do not interrupt an
        # existing task while performing the subsequent complete inventory.
        state = getattr(self.server, "state", None)
        local_work = (any(getattr(command, "status", "") in {"pending", "sent", "running"}
                          for command in getattr(state, "commands", {}).values())
                      or any(not value.get("terminal") and not value.get("endedAt")
                             for name in ("_async_tasks", "_operations")
                             for value in getattr(self, name, {}).values()))
        pending_batches = getattr(state, "pending_write_batches", None)
        if local_work or (callable(pending_batches) and pending_batches()):
            return fail(request_id, "UPILOT_UPDATE_BUSY", "Existing project work must finish before reserving update admission.")
        deadline = now_ms() + timeout_seconds * 1000
        generation = snapshot.generation
        if not controller.try_reserve_maintenance(update_id, "package_update", generation, deadline):
            return fail(request_id, "UPILOT_UPDATE_BUSY", "Connection admission changed before the update could reserve it.")
        dispatch = {"attempted": False, "known_not_accepted": False}
        try:
            return await self._dispatch_reserved_update(request_id, update_id, project, expected_server_process_id,
                                                       expected_bridge_session_id, version, deadline, generation, dispatch)
        finally:
            if not dispatch["attempted"] or dispatch["known_not_accepted"]:
                controller.release_maintenance(update_id, generation)

    async def _dispatch_reserved_update(self, request_id: str, update_id: str, project: Path,
                                         expected_server_process_id: int, expected_bridge_session_id: str,
                                         version: str, deadline: int, generation: str, dispatch: dict) -> ToolResponse:
        queue = await self.queue_inventory()
        inventory = queue.data if queue.ok and isinstance(queue.data, dict) else {}
        if (inventory.get("complete") is not True or inventory.get("items") != []
                or not same_path(inventory.get("projectPath"), project)):
            return fail(request_id, "UPILOT_UPDATE_BUSY", "Update requires a completely observed, idle project queue; no work was stopped.",
                        {"updateId": update_id, "queue": inventory})
        build = await self.dispatcher.call(new_id("req"), "build.status", {}, timeout_ms=5000)
        if not build.ok or not isinstance(build.data, dict) or build.data.get("status") not in {"idle", "succeeded", "failed"}:
            return fail(request_id, "UPILOT_UPDATE_BUSY", "Build activity is active or unknown; no update was dispatched.", {"updateId": update_id})
        editor = await self.editor_state()
        facts = editor.data if editor.ok and isinstance(editor.data, dict) else {}
        if (facts.get("authoritative") is not True or facts.get("isStale") is not False
                or facts.get("playModeState") != "edit" or facts.get("ready") is not True
                or facts.get("isCompiling") is not False or facts.get("isUpdating") is not False):
            return fail(request_id, "UPILOT_UPDATE_EDITOR_NOT_READY", "A fresh stable EditMode snapshot is required; no mode changes were requested.",
                        {"updateId": update_id})
        refresh_config_if_changed()
        if not CONFIG.write_access_approved:
            return fail(request_id, "WRITE_ACCESS_NOT_APPROVED", "Project write access changed during update preflight.")
        if not self._update_identity_matches(project, expected_server_process_id, expected_bridge_session_id):
            return fail(request_id, "UPILOT_UPDATE_IDENTITY_CHANGED", "Project or component identity changed during preflight.")
        payload = {"updateId": update_id, "version": version, "expectedProjectPath": str(project),
                   "expectedServerProcessId": expected_server_process_id, "expectedBridgeSessionId": expected_bridge_session_id,
                   "reservationDeadlineAtUtcMs": deadline, "reservationGeneration": generation}
        try:
            # Observe only Unity's short admission reply, never the stop/download/reload completion.
            dispatch["attempted"] = True
            response = await self.dispatcher.call(request_id, "upilot.update", payload, timeout_ms=15000)
        except Exception as exc:
            logger.error("UPilot update admission reply failed updateId=%s; dispatch outcome unknown", update_id,
                         exc_info=(type(exc), exc, exc.__traceback__))
            return fail(request_id, "UPILOT_UPDATE_UNKNOWN", "Admission reply was lost; query the original updateId without replaying.",
                        {"updateId": update_id, "outcome": "unknown", "replayAttempted": False})
        if not response.ok:
            detail = dict(response.error.detail or {}) if response.error else {}
            dispatch["known_not_accepted"] = (detail.get("outcome") == "not_sent"
                                               or detail.get("sideEffectsMayHaveOccurred") is False)
            detail.update(updateId=update_id, replayAttempted=False,
                          nextAction="Query unity_upilot_update_status with this updateId; do not resend a new update.")
            if response.error:
                response.error.detail = detail
        return response
