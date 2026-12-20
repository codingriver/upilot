from __future__ import annotations

import asyncio
import logging
import time
from typing import Any

from ..protocol import new_id
from ..responses import fail, ok

logger = logging.getLogger(__name__)


class FastCaptureDomainService:
    """Thin dispatch plus the existing in-memory Task registry; never replay capture."""

    async def fast_capture(self, targets: list[dict[str, Any]], *, output_file_path: str = "",
                           output_directory: str = "", region: dict | None = None,
                           include_depth: bool = False, optional_attachment: bool = False):
        request_id = new_id("req")
        if not isinstance(targets, list) or not 1 <= len(targets) <= 16:
            return fail(request_id, "FASTCAPTURE_INVALID_REQUEST", "Pass 1–16 explicit targets.")
        native_targets = []
        for item in targets:
            target = {key[0].upper() + key[1:]: value for key, value in item.items()}
            if not target.get("Channels"):
                target["Channels"] = ["color"]
            if include_depth:
                if str(target.get("Kind", "camera")).lower() != "camera":
                    return fail(request_id, "FASTCAPTURE_INVALID_REQUEST", "includeDepth requires Camera targets.")
                target.update(Channels=["color", "rawDepth", "linearDepth"], DepthPreview=True)
            native_targets.append(target)
        if output_file_path and output_directory:
            return fail(request_id, "FASTCAPTURE_INVALID_REQUEST", "Specify a file path or directory, not both.")
        now = int(time.time() * 1000)
        deadline = now + 10000
        request = {"Targets": native_targets, "OutputFilePath": output_file_path,
                   "OutputDirectory": output_directory}
        if region is not None:
            request["Region"] = {key[0].upper() + key[1:]: value for key, value in region.items()}
        response = await self.dispatcher.call(request_id, "fastcapture.capture",
            {"request": request, "deadlineUtcMs": deadline, "optionalAttachment": optional_attachment})
        if not response.ok:
            return response  # A lost start reply must never dispatch another capture.
        data = response.data or {}
        capture_id = data.get("captureId")
        if not capture_id:
            return fail(request_id, "FASTCAPTURE_IDENTITY_MISSING", "Capture reply has no original identity.")
        task_id = new_id("task")
        state = {"taskId": task_id, "taskName": "FastCapture", "toolName": "unity_fast_capture",
                 "trackedFastCapture": True, "captureId": capture_id,
                 "projectPath": self.server.state._project_path,
                 "serviceLifecycleId": data.get("serviceLifecycleId"),
                 "outputPaths": data.get("outputPaths", []), "saved": False,
                 "deadlineAt": data.get("deadlineUtcMs", deadline),
                 "startedAt": now, "updatedAt": now, "endedAt": 0,
                 "status": "running", "phase": "capture", "terminal": False,
                 "result": None, "error": None}
        self._async_tasks[task_id] = state

        def observe(payload):
            if payload.get("captureId") != capture_id or payload.get("serviceLifecycleId") != state["serviceLifecycleId"]:
                raise ValueError("FASTCAPTURE_IDENTITY_MISMATCH")
            if not payload.get("terminal"):
                return False
            code = payload.get("code")
            result = payload.get("result") or {}
            state.update(terminal=True, phase="completed", status="completed" if code == "Success" else "cancelled" if code == "Cancelled" else "failed",
                         code=code, result=result, saved=code == "Success", updatedAt=int(time.time()*1000), endedAt=int(time.time()*1000),
                         cleanupSucceeded=(result.get("Cleanup") or {}).get("ResourcesReleased", False))
            return True

        async def watch():
            # Observation allowance does not extend the frozen capture execution deadline.
            limit = time.monotonic() + max(0, (state["deadlineAt"] - int(time.time()*1000))/1000) + 5
            try:
                while time.monotonic() < limit:
                    await asyncio.sleep(0.1)
                    reply = await self.dispatcher.call(new_id("req"), "fastcapture.status", {"captureId": capture_id})
                    if not reply.ok:
                        state["lastObservationError"] = reply.error.code if reply.error else "unknown"
                        # Reload may destroy the association. Never recreate it or infer successful save.
                        break
                    if observe(reply.data or {}):
                        return
                state.update(terminal=True, status="unverified", phase="observation-ended", saved=False,
                             endedAt=int(time.time()*1000), updatedAt=int(time.time()*1000), cleanupSucceeded=False)
            except Exception as error:
                logger.exception("FastCapture observation failed taskId=%s captureId=%s", task_id, capture_id)
                state.update(terminal=True, status="unverified", error=str(error), endedAt=int(time.time()*1000), saved=False, cleanupSucceeded=False)

        try:
            terminal = observe(data)
        except ValueError as error:
            return fail(request_id, str(error), "Capture identity changed.")
        if not terminal:
            self._async_task_handles[task_id] = asyncio.create_task(watch(), name=task_id)
        return ok(request_id, dict(state))

    async def _cancel_fast_capture(self, state):
        response = await self.dispatcher.call(new_id("req"), "fastcapture.cancel", {"captureId": state["captureId"]})
        if response.ok:
            payload = response.data or {}
            if payload.get("captureId") != state["captureId"] or payload.get("serviceLifecycleId") != state["serviceLifecycleId"]:
                return fail(response.request_id, "FASTCAPTURE_IDENTITY_MISMATCH", "Cancel reply belongs to another capture.")
            state.update(cancelRequested=True, status="ending", phase="cancel_requested")
        return response
