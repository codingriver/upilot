"""Stateless transport for explicitly registered optional Editor plugin commands.

Unity owns each operation, fixed budget, deduplication, previews and resources.
No task, retry queue or persistent state is introduced here.
"""
from __future__ import annotations

import asyncio
import logging
from copy import deepcopy

from ..protocol import new_id, now_ms
from ..responses import fail

logger = logging.getLogger(__name__)
CATALOGS = {"memory-explorer": "memory.capabilities", "ugui-layout": "ugui.layout.catalog",
            "rendering-diagnostics": "rendering.capabilities"}
# Private composition table. Public tools register fixed command/model pairs at import.
COMMANDS: dict[str, tuple[type, bool, str]] = {}
START_TOOLS: set[str] = set()


def register_plugin_command(command: str, model: type, starts_work: bool, feature: str):
    if feature not in CATALOGS or command in COMMANDS:
        raise ValueError("Duplicate or invalid Editor plugin command")
    COMMANDS[command] = (model, starts_work, feature)


def identity(server):
    session = getattr(getattr(server, "session_manager", None), "active", None)
    return (server.state.lifecycle_id, getattr(server.state, "_project_path", ""),
            getattr(session, "session_id", ""), id(session))


class EditorPluginDomainService:
    async def editor_plugin_request(self, command: str, arguments: dict):
        request_id = new_id("req")
        spec = COMMANDS.get(command)
        if spec is None:
            return fail(request_id, "PLUGIN_COMMAND_UNREGISTERED", "Only explicit plugin commands may be dispatched.")
        model, starts_work, feature = spec
        try:
            parsed = model.model_validate(arguments)
            payload = parsed.model_dump(exclude_none=True)
        except (ValueError, TypeError) as error:
            details = ([{"path": ".".join(map(str, x["loc"])), "message": x["msg"]}
                        for x in error.errors(include_url=False, include_input=False)]
                       if hasattr(error, "errors") else [])
            logger.error("%s request validation failed for %s", feature, command)
            return fail(request_id, "PLUGIN_INVALID_REQUEST", "Plugin request validation failed.", {"errors": details})
        original_id = payload.get("requestId", payload.get("taskId", ""))
        lifetime = self.server.state.lifecycle_id
        expected = payload.get("expectedServerLifecycleId")
        if starts_work and (not expected or expected != lifetime):
            return fail(request_id, "PLUGIN_SERVER_LIFETIME_MISMATCH", "The original Server lifetime changed; no work was dispatched.",
                        {"requestId": original_id, "started": False, "serverLifecycleId": lifetime})
        payload["serverLifecycleId"] = lifetime
        # One dispatch only. Missing replies never trigger a second side effect.
        response = await self.dispatcher.call(request_id, command, payload)
        if not response.ok and response.error:
            response.error.detail = {**(response.error.detail or {}), "plugin": feature, "requestId": original_id,
                                     "nextAction": "Observe the original plugin request/lease; do not replay an uncertain effect."}
        return response


async def observe_editor_plugin_capabilities(owner) -> dict:
    async def observe(feature, command):
        result = {"protocolVersion": 1, "observationStatus": "unknown", "compiled": None,
                  "enabled": None, "callableNow": False, "reason": "PLUGIN_CAPABILITY_UNKNOWN", "observedAtUtcMs": 0}
        if not owner.server.is_ready():
            return feature, {**result, "observationStatus": "unavailable", "reason": "UNITY_NOT_CONNECTED"}
        before = identity(owner.server)
        try:
            response = await asyncio.wait_for(owner.dispatcher.call(new_id("req"), command, {}, timeout_ms=5000), 5)
            if before != identity(owner.server) or not owner.server.is_ready():
                result["reason"] = "PLUGIN_CAPABILITY_IDENTITY_CHANGED"
            elif not response.ok:
                code = response.error.code if response.error else "PLUGIN_CAPABILITY_UNKNOWN"
                result["reason"] = code
                if code == "COMMAND_NOT_FOUND": result.update(compiled=False, observationStatus="unavailable")
            else:
                contract = response.data
                if (not isinstance(contract, dict) or type(contract.get("protocolVersion")) is not int
                        or contract["protocolVersion"] != 1
                        or any(type(contract.get(key)) is not bool for key in ("compiled", "enabled", "callableNow"))):
                    result["reason"] = "PLUGIN_CAPABILITY_CONTRACT_INVALID"
                else:
                    result.update(deepcopy(contract), observationStatus="observed", observedAtUtcMs=now_ms())
                    result["callableNow"] = bool(contract["compiled"] and contract["enabled"] and contract["callableNow"])
            result["identity"] = {"serverLifecycleId": before[0], "projectPath": before[1], "bridgeSessionId": before[2]}
        except asyncio.TimeoutError:
            logger.error("%s capability observation exceeded its original five-second budget", feature)
            result["reason"] = "PLUGIN_CAPABILITY_TIMEOUT"
        except Exception:
            logger.exception("%s capability observation failed", feature)
            result["reason"] = "PLUGIN_CAPABILITY_QUERY_FAILED"
        return feature, result
    return dict(await asyncio.gather(*(observe(feature, command) for feature, command in CATALOGS.items())))
