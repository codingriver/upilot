"""Finite, exact-target cleanup; deliberately not a scheduler or generic queue reset."""
from __future__ import annotations

from ..output_paths import CONSOLE_CAPTURES, LEGACY_FLOW_STATE, Files, output_path

import asyncio
import copy
import hashlib
import json
import logging
from pathlib import Path
import secrets
import time

from .queue_bulk import QueueBulkMixin
from ..protocol import new_id
from ..operation_context import normalize_request_origin
from ..process_identity import classify_unity_process, process_creation_time, query_unity_processes
from ..queue_audit import AUDIT, QUEUE_GUARD, notice, outcome, safe_text
from ..responses import fail, ok
from ..service_maintenance import same_path
from ..user_settings import capture_agent_authorization as read_agent_authorization

logger = logging.getLogger("upilot.mcp")


def authorization(project):
    enabled = read_agent_authorization().ai_queue_cleanup_allowed
    return enabled, "" if enabled else "QUEUE_CLEANUP_NOT_APPROVED"


def fingerprint(value):
    return hashlib.sha256(json.dumps(value, sort_keys=True, ensure_ascii=False, default=str).encode()).hexdigest()


def current(value):
    return not bool(value.get("terminal") or value.get("endedAt"))


def item(kind, identity, value, action="", unsupported=""):
    error = value.get("error") or value.get("failureSignature") or ""
    if isinstance(error, dict):
        error = error.get("code", "")
    return dict(type=kind, id=str(identity), name=safe_text(value.get("taskName") or value.get("displayName")
                or value.get("title") or identity), status=str(value.get("status") or value.get("phase") or "unknown"),
                lastProgress=str(value.get("updatedAt") or value.get("lastProgressAt") or value.get("stage") or value.get("phase") or "unknown"),
                blockingReason=safe_text(error), action=action, unsupportedReason=unsupported,
                requestOrigin=normalize_request_origin(value.get("requestOrigin")))


class QueueDomainService(QueueBulkMixin):
    def _watch_soft_stop(self, kind, target, response):
        """One finite observation window for an accepted stop; never redispatch cleanup."""
        data = response.data if isinstance(response.data, dict) else {}
        if (not response.ok or not target or kind not in {"Task", "Operation", "Test"}
                or data.get("terminal") or data.get("endedAt") or data.get("status") == "not_found"):
            return
        watches = self.__dict__.setdefault("_soft_stop_watches", {})
        key = (kind, target)
        if key in watches:
            return
        project = self.server.state.project_path
        deadline = self.__dict__.setdefault("_soft_stop_deadlines", {}).setdefault(key, time.monotonic() + 60)

        async def observe_stop():
            try:
                async with asyncio.timeout_at(deadline):
                    while self.server.state.project_path == project:
                        value = await self._queue_target(kind, target)
                        if value is None or not current(value):
                            return
                        await asyncio.sleep(min(1, max(0, deadline - time.monotonic())))
            except asyncio.CancelledError:
                return
            except Exception as exc:
                state = getattr(self, "_async_tasks" if kind == "Task" else "_operations", {}).get(target)
                if state is not None and current(state):
                    state.update(terminal=True, status="aborted", phase="aborted", endedAt=int(time.time() * 1000),
                                 cleanupSucceeded=False, cleanupPending=False, cleanupStatus="timed_out",
                                 error={"code": "SOFT_STOP_TIMEOUT", "message": str(exc) or "Soft stop exceeded 60 seconds."})
                    try:
                        if kind == "Operation": self.server.state.save_operation(state)
                        elif state.get("trackedTest"): self.server.state.save_test_job(state)
                    except Exception as archive_error:
                        state["persistenceError"] = str(archive_error)
        watches[key] = asyncio.create_task(observe_stop(), name="soft-stop-" + target)

    def _queue_project(self, *, allow_disconnected=False):
        session = self.server.session_manager.active
        project = self.server.state.project_path
        if not project or (not session and not allow_disconnected) or (session and not same_path(session.project_path, project)):
            raise ValueError("QUEUE_PROJECT_MISMATCH")
        return project

    async def queue_inventory(self):
        request = new_id("req")
        deadline = time.monotonic() + 10
        entries, issues = [], []
        test_ids = set()
        store = self.server.state
        try:
            project = self._queue_project(allow_disconnected=True)
        except ValueError as ex:
            return fail(request, str(ex), "Cannot verify the current project; queue is unknown.")
        execution = store.execution_state()
        connected = self.server.is_ready()
        session = self.server.session_manager.active
        observed_at = int(time.time() * 1000)
        source_status = {"serverMemory": "present",
                         "bridgeCommands": "unknown",
                         "editor": "present" if connected and execution.get("authoritative") and not execution.get("isStale") else "unknown"}
        source_details = {}
        oversized = getattr(self.server, "_oversize_observations", [])
        if oversized:
            issues.append("BRIDGE_EVENT_OR_FRAME_TOO_LARGE")
            source_details["bridgeOversize"] = oversized[-8:]
        process_probe = asyncio.create_task(asyncio.to_thread(query_unity_processes))
        process_deadline = time.monotonic() + 5
        if not connected:
            issues.append("UNITY_NOT_CONNECTED")
        if execution.get("isStale") or not execution.get("authoritative"):
            issues.append("EDITOR_STATE_STALE_OR_UNKNOWN")
        try:
            # Never call task_status / operation_status / recovery to populate the window.
            for kind, key, stored, memory in (
                ("Task", "taskId", store.load_test_jobs(), getattr(self, "_async_tasks", {})),
                ("Operation", "operationId", store.load_operations(), getattr(self, "_operations", {})),
            ):
                records = {v[key]: v for v in stored}
                records.update({k: v for k, v in memory.items()
                                if not v.get("projectPath") or same_path(v["projectPath"], project)})
                for identity, value in records.items():
                    if not current(value):
                        continue
                    supported = bool(value.get("trackedTest")) if kind == "Task" else bool(
                        value.get("startEstablished") and (value.get("jobSpec") or {}).get("cancelCall"))
                    entries.append(item(kind, identity, value, "cancel" if supported else "",
                                        "" if supported else "No cooperative adapter; use project hard stop."))
                    if value.get("runGuid"):
                        test_ids.add(value["runGuid"])
            batches = {v["writeBatchId"]: v for v in store.pending_write_batches()}
            for identity in (store.pending_write_batch_id, store.compile.write_batch_id):
                value = store.get_write_batch(identity)
                if value and not value.get("terminal") and not value.get("disposition") and not value.get("supersededBy"):
                    batches[identity] = value
            for identity, value in batches.items():
                value = store.get_write_batch(identity) or value
                entries.append(item("WriteBatch", identity, value, "cancel"))
            for command in store.commands.values():
                if command.status in {"pending", "sent", "running"} and command.name != "queue.cleanup.log":
                    entries.append(item("Command", command.command_id, dict(displayName=command.name,
                        status=command.status, updatedAt=command.sent_at or command.created_at),
                        unsupported="No generic Bridge command revocation in v1."))
        except Exception:
            logger.exception("Could not observe the current Server queue for %s", project)
            source_status["serverMemory"] = "unknown"
            issues.append("SERVER_QUEUE_DATA_INCOMPLETE")
        source_details["serverMemory"] = {"observedAt": observed_at, "coverage": "current Server tasks, operations, batches and commands",
                                          "queryResult": source_status["serverMemory"],
                                          "complete": source_status["serverMemory"] == "present",
                                          "totalCount": len(entries), "returnedCount": len(entries)}
        if connected:
            try:
                remaining = min(3, deadline - time.monotonic())
                if remaining <= 0:
                    raise asyncio.TimeoutError()
                bridge_result = await asyncio.wait_for(self.dispatcher.call(
                    new_id("req"), "queue.snapshot", {}, timeout_ms=int(remaining * 1000)), remaining)
                snapshot = bridge_result.data if bridge_result.ok and isinstance(bridge_result.data, dict) else {}
                required = {"complete", "activeCount", "queuedCount", "executingCount", "untrackedCount", "observedAt"}
                if not required.issubset(snapshot):
                    raise ValueError("Bridge queue snapshot is missing fields")
                # Historical files are evidence only. Compare with a live Bridge generation,
                # never a guessed Session field, before showing a persisted Flow as active.
                flow_path = output_path(project, LEGACY_FLOW_STATE) / Files.FLOW_CHECKPOINT
                if flow_path.exists():
                    checkpoint = await asyncio.to_thread(lambda: json.loads(flow_path.read_text(encoding="utf-8-sig")))
                    flow = checkpoint.get("suite") if checkpoint.get("storageFormatVersion") == 2 else None
                    if not isinstance(flow, dict):
                        raise ValueError("Current Flow checkpoint is invalid")
                    lifetime = snapshot.get("serviceLifecycleId")
                    if not lifetime:
                        issues.append("FLOW_LIFECYCLE_UNVERIFIED")
                    elif current(flow) and flow.get("serviceLifecycleId") == lifetime:
                        entry = item("FlowRun", flow.get("suiteRunId", ""), flow,
                                     unsupported="Stop its original Operation, or use project hard stop.")
                        entry.update(operationId=flow.get("operationId", ""), source="persisted")
                        entries.append(entry)
                source_details["bridgeCommands"] = {key: snapshot.get(key) for key in required}
                active_values = snapshot.get("activeCommands") or []
                queued_values = snapshot.get("queuedCommands") or []
                bridge_values = active_values + queued_values
                # An executing callback may outlive its tracker entry. Preserve its
                # independent identity; excludeId legitimately leaves an ID with count=0.
                executing_id = snapshot.get("executingCommandId")
                executing_valid = (snapshot["executingCount"] == 0 or
                    snapshot["executingCount"] == 1 and isinstance(executing_id, str) and bool(executing_id))
                executing_values = []
                if snapshot["executingCount"] == 1 and isinstance(executing_id, str) and executing_id:
                    if not any(isinstance(value, dict) and value.get("commandId") == executing_id
                               for value in bridge_values):
                        executing_values.append({"commandId": executing_id})
                bridge_values += executing_values
                source_details["bridgeCommands"]["executingCommandId"] = executing_id
                # A producer flag cannot override visible gaps or our own output cap.
                bridge_complete = bool(
                    snapshot["complete"] is True and not snapshot.get("truncated")
                    and all(type(snapshot[key]) is int and snapshot[key] >= 0
                            for key in ("activeCount", "queuedCount", "executingCount", "untrackedCount"))
                    and snapshot["untrackedCount"] == 0 and executing_valid
                    and snapshot["activeCount"] == len(active_values)
                    and snapshot["queuedCount"] == len(queued_values)
                    and len(bridge_values) <= 200
                    and all(isinstance(value, dict) and value.get("commandId") for value in bridge_values)
                )
                source_details["bridgeCommands"].update(complete=bridge_complete,
                    totalCount=snapshot["activeCount"] + snapshot["queuedCount"] + len(executing_values),
                    returnedCount=sum(1 for value in bridge_values[:200] if isinstance(value, dict) and value.get("commandId")),
                    truncated=bool(snapshot.get("truncated")) or len(bridge_values) > 200,
                    queryResult="verified" if bridge_complete else "incomplete")
                source_status["bridgeCommands"] = "present" if bridge_complete else "unknown"
                if not bridge_complete:
                    issues.append("BRIDGE_QUEUE_INCOMPLETE")
                for index, value in enumerate(bridge_values[:200]):
                    if isinstance(value, dict) and value.get("commandId"):
                        entries.append(item("BridgeCommand", value["commandId"], {
                            "displayName": value.get("commandName"),
                            "status": ("active" if index < len(active_values) else
                                       "queued" if index < len(active_values) + len(queued_values) else "executing")},
                            unsupported="No generic Bridge command revocation in v1."))
            except (Exception, asyncio.CancelledError) as exc:
                source_details["bridgeCommands"] = {"queryResult": "unknown", "reason": type(exc).__name__}
                issues.append("BRIDGE_QUEUE_NOT_FULLY_ENUMERATED")
            try:
                remaining = min(3.5, deadline - time.monotonic())
                if remaining <= 0:
                    raise asyncio.TimeoutError()
                tests = await asyncio.wait_for(
                    self.dispatcher.call(new_id("req"), "test.status", {}, timeout_ms=int(min(3, remaining) * 1000)), remaining)
                test = tests.data if tests.ok and isinstance(tests.data, dict) else None
                if test is None or "status" not in test:
                    issues.append("TEST_STATE_UNAVAILABLE")
                elif test.get("runGuid") not in test_ids and (
                    test.get("cleanupPending") or str(test.get("status", "")).lower() in
                    {"running", "queued", "cancel_requested", "recoveryrequired", "recovering"}
                ):
                    entries.append(item("Test", test.get("runGuid", ""), test, "cancel",
                                        "" if test.get("runGuid") else "Test identity is unknown."))
            except Exception:
                issues.append("TEST_STATE_UNCONFIRMED")
            try:
                remaining = deadline - time.monotonic()
                if remaining <= 0:
                    raise asyncio.TimeoutError()
                captures = await asyncio.wait_for(self.dispatcher.call(new_id("req"),
                    "console.capture.observe", {"count": 200, "activeOnly": True},
                    timeout_ms=int(min(remaining, 4) * 1000)), min(remaining, 4.5))
                if not captures.ok or not isinstance(captures.data, dict):
                    issues.append("CAPTURE_STATE_UNAVAILABLE")
                else:
                    data = captures.data
                    values = data.get("sessions")
                    if not isinstance(values, list) or data.get("activeCount") != len(values):
                        issues.append("CAPTURE_STATE_INCOMPLETE")
                    if isinstance(values, list):
                        for value in values:
                            entries.append(item("Capture", value.get("sessionId", ""), {**value, "status": "active"}, "stop"))
            except Exception:
                issues.append("CAPTURE_STATE_UNCONFIRMED")
        editor_identity = dict(status="unknown", source="bridge_session" if session else "os_query",
                               processId=getattr(session, "process_id", 0) if session else 0,
                               processCreatedAt=getattr(session, "process_created_at", 0) if session else 0,
                               processRole=getattr(session, "process_role", "") if session else "",
                               sessionId=getattr(session, "session_id", "") if session else "",
                               cacheAgeMs=execution.get("ageMs"), queryResult="unknown")
        try:
            remaining = min(deadline, process_deadline) - time.monotonic()
            if remaining <= 0:
                raise asyncio.TimeoutError()
            rows, diagnostic = await asyncio.wait_for(process_probe, remaining)
            source_details["editor"] = {"observedAt": int(time.time() * 1000), **diagnostic}
            if not diagnostic.get("processQuerySucceeded") or diagnostic.get("processQueryExitCode") != 0:
                raise ValueError("process_query_failed")
            if any(not isinstance(row, dict) or not row.get("ProcessId") or not row.get("ExecutablePath")
                   or not (row.get("CommandLine") or row.get("Arguments")) or not row.get("ProcessCreatedAt") for row in rows):
                raise ValueError("process_identity_rows_incomplete")
            candidates = [classify_unity_process(row, Path(project)) for row in rows]
            matches = [row for row in candidates if row["eligibleMainEditor"]]
            unknown_rows = [row for row in candidates if row["processRole"] == "unknown"
                            or (row["projectPath"] == "" and row["executableVerified"])]
            if len(matches) == 1:
                match = matches[0]
                created = await asyncio.to_thread(process_creation_time, match["processId"])
                # CIM truncates FILETIME to microseconds; use the same identity
                # precision as the Bridge handshake, retaining exact PID/project checks.
                if created and created // 10 == match["processCreatedAt"] // 10 and (
                    not session or (session.identity_verified and session.process_id == match["processId"]
                                    and session.process_created_at // 10 == created // 10)):
                    editor_identity.update(status="present", source="os_query_and_session" if session else "os_query",
                                           processId=match["processId"], processCreatedAt=created,
                                           processRole=match["processRole"], queryResult="verified")
            elif not matches and not unknown_rows and not session:
                editor_identity.update(status="absent", queryResult="verified")
            if editor_identity["status"] == "unknown":
                issues.append("EDITOR_IDENTITY_UNVERIFIED")
        except (Exception, asyncio.CancelledError) as exc:
            source_details["editor"] = {"queryResult": "unknown", "reason": type(exc).__name__}
            issues.append("EDITOR_IDENTITY_UNVERIFIED")
        source_status["editor"] = editor_identity["status"]
        if not same_path(project, self.server.state.project_path):
            return fail(request, "QUEUE_PROJECT_MISMATCH", "Project changed during observation.")
        connected = self.server.is_ready()
        if session is not self.server.session_manager.active:
            issues.append("BRIDGE_SESSION_CHANGED")
        latest = store.execution_state()
        if not connected and "UNITY_NOT_CONNECTED" not in issues:
            issues.append("UNITY_NOT_CONNECTED")
        if latest.get("isStale") or not latest.get("authoritative"):
            if "EDITOR_STATE_STALE_OR_UNKNOWN" not in issues:
                issues.append("EDITOR_STATE_STALE_OR_UNKNOWN")
        if len(entries) > 500:
            entries = entries[:500]
            issues.append("QUEUE_ITEMS_TRUNCATED")
        if "QUEUE_ITEMS_TRUNCATED" in issues:
            source_status["serverMemory"] = "unknown"
            source_details["serverMemory"]["complete"] = False
            source_details["serverMemory"]["reason"] = "QUEUE_ITEMS_TRUNCATED"
        return ok(request, dict(projectPath=project, observedAt=observed_at,
                                connected=connected, complete=not issues, isStale=bool(latest.get("isStale")),
                                issues=issues, sources=source_status, sourceDetails=source_details,
                                editorIdentity=editor_identity,
                                maintenanceRisk="unknown" if issues else "no_known_blocker",
                                items=entries, authorization=dict(zip(("allowed", "reason"), authorization(project)))))

    async def _queue_target(self, kind, target, action=""):
        store = self.server.state
        if kind == "Test":
            if not self.server.is_ready():
                raise ValueError("UNITY_NOT_CONNECTED")
            result = await self.test_results(run_guid=target)
            value = result.data if result.ok else None
            if not value or value.get("runGuid") != target:
                return None
            return {k: value.get(k) for k in ("runGuid", "status", "phase", "cleanupPending",
                                             "cleanupSucceeded", "resultAuthoritative", "cancelRequested", "terminal", "endedAt")}
        if kind == "WriteBatch":
            return store.get_write_batch(target)
        if kind in {"Task", "Operation"}:
            memory = getattr(self, "_async_tasks" if kind == "Task" else "_operations", {})
            key = "taskId" if kind == "Task" else "operationId"
            values = store.load_test_jobs() if kind == "Task" else store.load_operations()
            value = memory.get(target) or next((v for v in values if v[key] == target), None)
            if value and value.get("projectPath") and not same_path(value["projectPath"], store.project_path):
                raise ValueError("QUEUE_PROJECT_MISMATCH")
            # Bind only safety-relevant state, not poll timestamps/progress/capture counters.
            snapshot = None if value is None else copy.deepcopy({
                k: value.get(k) for k in (key, "projectPath", "status", "phase", "terminal", "endedAt",
                                         "runGuid", "trackedTest", "startEstablished", "cancelIntentSent",
                                         "startIntentSent", "startSendState", "cancelSendState",
                                         "cancelRequested", "cleanupPending", "cleanupSucceeded", "cleanupStatus", "jobSpec", "startData", "resolvedStatusCall",
                                         "recoveryIdentityEstablished", "recoveryObservationOnly",
                                         "cleanupRecoveryRequestId", "cleanupRecoverySendState", "disposition", "releaseRequest")})
            return snapshot
        if kind == "Capture":
            root = output_path(store.project_path, CONSOLE_CAPTURES)
            for path in root.glob("*/session.json"):
                value = json.loads(path.read_text(encoding="utf-8-sig"))
                if value.get("sessionId") == target:
                    return {k: value.get(k) for k in ("sessionId", "active", "startedAtUtcMs", "ownerId", "ownerTokenSha256")}
        return None

    async def _queue_operation_guard_valid(self, identity, expected, project):
        return (same_path(self._queue_project(), project) and authorization(project)[0]
                and self.server.is_ready() and await self._queue_target("Operation", identity, "cancel") == expected)

    async def queue_cleanup(self, target_type: str = "", target_id: str = "", action: str = "",
                            reason: str = "", dry_run: bool = True, confirm_token: str = "",
                            expected_project_path: str = ""):
        request = new_id("cleanup")
        if type(dry_run) is not bool or any(not isinstance(v, str) for v in (
            target_type, target_id, action, reason, confirm_token, expected_project_path
        )):
            await notice(self, request, "", "", "", "failed", "参数无效", "", "QUEUE_INVALID_ARGUMENTS")
            return fail(request, "QUEUE_INVALID_ARGUMENTS", "Expected strings and a boolean dryRun.")
        if action in {"force_clear_all", "force_clear_status"}:
            return await self.queue_bulk(target_type, target_id, action, reason, dry_run, confirm_token, expected_project_path)
        if dry_run and not target_type and not target_id:
            return await self.queue_inventory()
        dispatched = False
        async def reject(code, message):
            await notice(self, request, target_type, target_id, action, "failed", message, reason, code)
            return fail(request, code, message, {"dispatchAttempted": dispatched})
        try:
            project = self._queue_project()
            if expected_project_path and not same_path(project, expected_project_path):
                return await reject("QUEUE_PROJECT_MISMATCH", "Target project changed.")
            if not dry_run and not expected_project_path:
                return await reject("QUEUE_PROJECT_REQUIRED", "Apply requires the preview project identity.")
            if not target_id or not reason.strip() or len(reason) > 256:
                return await reject("QUEUE_TARGET_REQUIRED", "Exact target and a short reason are required.")
            if (target_type, action) not in {("Task", "cancel"), ("Task", "cleanup"), ("Test", "cancel"),
                                          ("Test", "cleanup"), ("Operation", "cancel"),
                                          ("Capture", "stop"), ("WriteBatch", "cancel")}:
                return await reject("QUEUE_CLEANUP_UNSUPPORTED", "No safe adapter for this target/action; records were not removed.")
            try:
                value = await self._queue_target(target_type, target_id, action)
            except ValueError as exc:
                return await reject("QUEUE_CLEANUP_UNSUPPORTED", str(exc))
            if not dry_run:
                allowed, denial = authorization(project)
                if not allowed:
                    return await reject(denial, "Queue cleanup permission is disabled.")
            if value is None or not current(value) or (target_type == "Capture" and not value.get("active")):
                return ok(request, dict(status="not_found", changed=False, targetId=target_id))
            signature = fingerprint([project, target_type, target_id, action, reason, value])
            previews = self.__dict__.setdefault("_queue_previews", {})
            now = time.monotonic()
            for key in list(previews):
                if previews[key][0] < now:
                    del previews[key]
            if dry_run:
                if len(previews) >= 128:
                    return await reject("QUEUE_PREVIEW_LIMIT", "Too many outstanding previews; wait for expiration.")
                token = secrets.token_urlsafe(32)
                previews[token] = (now + 120, signature)
                # No raw state, job parameters, or owner secrets in the public preview.
                return ok(request, dict(dryRun=True, projectPath=project, target=item(target_type, target_id, value, action),
                                        confirmToken=token, expiresInSeconds=120, allowed=authorization(project)[0]))
            allowed, denial = authorization(project)
            if not allowed:
                return await reject(denial, "AI queue cleanup is disabled or configuration is invalid.")
            preview = previews.pop(confirm_token, None)  # one shot, including uncertain dispatch
            if not preview or preview[0] < now or preview[1] != signature:
                return await reject("QUEUE_PREVIEW_CHANGED", "Preview expired, consumed, or target changed; nothing dispatched.")
            if not self.server.is_ready():
                return await reject("UNITY_NOT_CONNECTED", "结果未确认：Unity 断连，未发送清理。")
            await notice(self, request, target_type, target_id, action, "started",
                         "开始备份并解除历史阻断" if action == "release" else "开始恢复清理" if action == "recover" else "开始取消或停止", reason)
            # Logging crosses an await boundary; recheck the target and grant immediately before dispatch.
            if await self._queue_target(target_type, target_id, action) != value or authorization(project)[0] is not True:
                return await reject("QUEUE_TARGET_CHANGED", "Target or authorization changed before dispatch.")
            if not same_path(self._queue_project(), project):
                return await reject("QUEUE_PROJECT_MISMATCH", "Project changed before dispatch.")
            if not self.server.is_ready():
                return await reject("UNITY_NOT_CONNECTED", "结果未确认：Unity 已断连，未发送清理。")
            if value.get("disposition") or (value.get("terminal") or value.get("endedAt")) and not value.get("cleanupPending") or (
                target_type == "Capture" and value.get("active") is False
            ) or (
                target_type == "Test" and value.get("resultAuthoritative") is True
                and value.get("cleanupSucceeded") is True and value.get("cleanupPending") is False
                and value.get("status") in {"completed", "failed", "aborted", "no_tests"}
            ):
                await notice(self, request, target_type, target_id, action, "noop", "已结束，无需操作", reason)
                return ok(request, dict(status="not_found", changed=False, terminal=True, targetId=target_id))
            context = AUDIT.set((request, target_type, target_id, action, reason))
            guard = QUEUE_GUARD.set((target_id, value, project) if target_type in {"Task", "Operation"} else None)
            try:
                if target_type == "WriteBatch" and action == "cancel":
                    self.server.state.mark_write_batch(target_id, "aborted", error="Soft stop requested; in-flight Unity compilation is not interrupted.")
                    response = ok(request, dict(status="aborted", terminal=True, changed=True, targetId=target_id))
                elif target_type == "Task":
                    cancel_before_start = action == "cancel" and value.get("startIntentSent") is False
                    if not value.get("trackedTest") or not (value.get("runGuid") or cancel_before_start):
                        dispatched = True  # Established target, no cooperative adapter.
                        return await reject("QUEUE_CLEANUP_UNSUPPORTED", "Task has no established test run; observer and record retained.")
                    dispatched = True
                    response = await (self.task_cancel(target_id) if action == "cancel"
                                      else self.test_force_cleanup(run_guid=value["runGuid"]))
                    if action == "cleanup" and response.ok:
                        # Reuse the existing evidence-only observer to clear the Task
                        # only when its original run confirms terminal cleanup.
                        response = await self.task_status(target_id)
                elif target_type == "Test":
                    dispatched = True
                    response = await (self.test_cancel(run_guid=target_id) if action == "cancel"
                                      else self.test_force_cleanup(run_guid=target_id))
                elif target_type == "Operation":
                    dispatched = True
                    response = await self.operation_cancel(target_id)
                else:
                    dispatched = True
                    response = await self.console_capture_stop(session_id=target_id, force_stop=True)
                phase, result, code = outcome(response)
                if target_type == "WriteBatch" and response.ok:
                    result = "已解除阻断；原执行结果仍为 unknown"
                await notice(self, request, target_type, target_id, action, phase, result, reason, code)
                if isinstance(response.data, dict):
                    response.data["queueCleanupRequestId"] = request
                response.request_id = request
                self._watch_soft_stop(target_type, target_id, response)
                return response
            finally:
                QUEUE_GUARD.reset(guard)
                AUDIT.reset(context)
        except (Exception, asyncio.CancelledError):
            if dispatched:
                await notice(self, request, target_type, target_id, action, "unconfirmed",
                             "结果未确认", reason, "QUEUE_RESPONSE_UNKNOWN")
                return fail(request, "QUEUE_RESPONSE_UNKNOWN", "软停止异常；不会重放操作。",
                            {"dispatchAttempted": True, "targetId": target_id})
            return await reject("QUEUE_CLEANUP_FAILED", "清理校验、备份或处置失败；请检查原目标记录。")
