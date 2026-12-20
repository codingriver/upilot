"""The Manager authorizes self-stop of one launched service over its loopback transport."""

from __future__ import annotations

import asyncio
import hashlib
import hmac
import ipaddress
import json
import logging
import re
from pathlib import Path

from starlette.responses import JSONResponse

from .version import version_payload

logger = logging.getLogger("upilot.mcp")
_MAX_BODY = 16 * 1024
_FIELDS = {"operationId", "expectedServerInstanceId", "expectedServerLifecycleId", "projectPath", "deadlineAtUtcMs"}


def _unique_keys(pairs):
    result = dict(pairs)
    if len(result) != len(pairs):
        raise ValueError("Duplicate stop request field")
    return result


def _matches_startup_project(value, expected):
    if not isinstance(value, str) or not Path(value).is_absolute() or not expected:
        return False
    if value == expected:
        return True
    try:
        # Preserve Darwin path case and resolve aliases using the frozen startup identity.
        return str(Path(value).resolve(strict=True)) == expected
    except (OSError, RuntimeError, ValueError):
        return False


async def managed_stop_request(request, *, token, orchestrator, http_server):
    def reject(status):
        # The body, auth header and token must stay out of responses and diagnostics.
        logger.error("Managed self-stop rejected (HTTP %d)", status)
        return JSONResponse({"accepted": False}, status_code=status)

    try:
        local = request.client and ipaddress.ip_address(request.client.host).is_loopback
    except ValueError:
        local = False
    authorization = request.headers.getlist("authorization")
    signature = re.fullmatch(r"UPilot-HMAC-SHA256 ([0-9a-f]{64})", authorization[0]) if len(authorization) == 1 else None
    if not local or not token or not signature:
        return reject(403)

    body = bytearray()
    async for chunk in request.stream():
        if len(body) + len(chunk) > _MAX_BODY:
            return reject(413)
        body.extend(chunk)
    expected = hmac.new(token.encode("utf-8"), body, hashlib.sha256).hexdigest()
    if not hmac.compare_digest(expected, signature[1]):
        return reject(403)
    try:
        payload = json.loads(body.decode("utf-8"), object_pairs_hook=_unique_keys)
    except (ValueError, RecursionError):
        return reject(400)
    if (type(payload) is not dict or payload.keys() != _FIELDS
            or type(payload["deadlineAtUtcMs"]) is not int or not 0 < payload["deadlineAtUtcMs"] < 2**63
            or not isinstance(payload["operationId"], str) or not 0 < len(payload["operationId"]) <= 256):
        return reject(400)
    if (orchestrator is None or payload["expectedServerInstanceId"] != version_payload()["server_instance_id"]
            or payload["expectedServerLifecycleId"] != orchestrator.state.lifecycle_id
            or not await asyncio.to_thread(_matches_startup_project, payload["projectPath"], orchestrator.expected_project_path)):
        return reject(409)

    status, dispatch = orchestrator.connection.accept_managed_stop(payload["operationId"], payload["deadlineAtUtcMs"])
    if status != 202:
        return reject(status)
    if dispatch:
        # Tell both transports immediately, even if the peer goes away before reading its ACK.
        # Uvicorn otherwise waits indefinitely for idle streams or a partial request body
        # before invoking lifespan shutdown. Give pending responses one second to drain.
        http_server.config.timeout_graceful_shutdown = int(min(1, orchestrator.connection.managed_stop_remaining()))
        orchestrator.stop()
        http_server.should_exit = True
    return JSONResponse({"accepted": True, "operationId": payload["operationId"]}, status_code=202)
