from __future__ import annotations


from .output_paths import MCP_CALLS, output_path

import asyncio
import contextlib
import json
import logging
import os
import socket
import sys
import threading
import time
import traceback
from datetime import datetime
from collections import Counter
from contextlib import asynccontextmanager
from pathlib import Path
from typing import Any

from mcp.server.fastmcp import FastMCP
from mcp.server.fastmcp.server import StreamableHTTPASGIApp
from mcp.shared.session import BaseSession
from starlette.applications import Starlette
import starlette.routing
from uvicorn import Config, Server
from anyio import ClosedResourceError
from mcp.types import CallToolResult, TextContent

from .env import env_float, getenv
from .server import BRIDGE_READY_CONTRACT_VERSION, WsOrchestratorServer
from .socket_shutdown import enable_abortive_close
from .tool_facade import McpToolFacade
from .tool_inventory import ToolInventoryExporter
from .protocol import new_id
from .responses import fail, summary_context
from .config import CONFIG, SERVER_LOG_LEVEL, configured_project_root, config_status_snapshot, refresh_config_if_changed
from .tool_registry import (
    REGISTRY,
    REGISTRY_VERSION,
    normalize_public_mcp_arguments,
    register_public_tool,
    without_schema_titles,
)
from .version import version_payload
from .wire_ids import stringify_wire_ids
from .operation_context import OPERATION_ID, REQUEST_ORIGIN, request_origin_from_context
from .daily_logs import DailyLogWriter, report_log_failure
from .diagnostic_logs import LOG_LEVELS, RepeatDiagnosticFilter
from .process_identity import process_exists

logger = logging.getLogger("upilot.mcp")
stdio_logger = logging.getLogger("upilot.stdio")

# ── Patch streamable-http closed-stream race ---------------------------------
_original_base_session_send_response = BaseSession._send_response


async def _patched_base_session_send_response(self, request_id, response):
    try:
        await _original_base_session_send_response(self, request_id, response)
    except ClosedResourceError:
        # Client already closed the streamable HTTP session (e.g. DELETE /mcp).
        # This is a benign race; swallow it so the session doesn't crash.
        logger.debug(
            "Ignoring ClosedResourceError for request %s (stream already closed)",
            request_id,
        )
    except Exception:
        # Re-raise anything else so genuine bugs are not hidden.
        raise


BaseSession._send_response = _patched_base_session_send_response

# ── Patch MCP SDK stateless request leak -------------------------------------
# MCP SDK 1.27.0 _handle_stateless_request doesn't use try/finally around
# handle_request, so if it raises (client disconnect, ASGI error, etc.)
# terminate() is never called and app.run() tasks leak in the task group.
# Over time this can exhaust the task group and cause all new HTTP requests
# to hang.
from mcp.server.streamable_http_manager import StreamableHTTPSessionManager


async def _patched_handle_stateless_request(self, scope, receive, send):
    logger.debug("Stateless mode: Creating new transport for this request")
    from mcp.server.streamable_http import StreamableHTTPServerTransport
    from anyio import TASK_STATUS_IGNORED
    from starlette.requests import Request

    http_transport = StreamableHTTPServerTransport(
        mcp_session_id=None,
        is_json_response_enabled=self.json_response,
        event_store=None,
        security_settings=self.security_settings,
    )

    async def run_stateless_server(*, task_status=TASK_STATUS_IGNORED):
        async with http_transport.connect() as streams:
            read_stream, write_stream = streams
            task_status.started()
            try:
                await self.app.run(
                    read_stream,
                    write_stream,
                    self.app.create_initialization_options(),
                    stateless=True,
                )
            except Exception:
                logger.exception("Stateless session crashed")

    assert self._task_group is not None
    await self._task_group.start(run_stateless_server)
    try:
        await http_transport.handle_request(scope, receive, send)
    finally:
        await http_transport.terminate()


StreamableHTTPSessionManager._handle_stateless_request = _patched_handle_stateless_request

_MCP_TRANSPORTS = {"stdio", "http"}
_WS_START_TIMEOUT_S = 10.0
_UNITY_PROCESS_CHECK_INTERVAL_S = 3.0
_SERVER_STARTED_AT = time.time()


def _build_tool_availability_summary(
    *,
    connected: bool,
    server_ready: bool,
    write_access_approved: bool,
) -> dict[str, Any]:
    tools = REGISTRY.list()
    callable_tool_count = sum(
        1
        for item in tools
        if (not item.requires_unity_connection or (connected and server_ready))
        and (not item.requires_write_access or write_access_approved)
    )
    categories = Counter(item.category or "other" for item in tools)
    category_summary = ",".join(
        f"{name}:{count}"
        for name, count in sorted(categories.items(), key=lambda pair: (-pair[1], pair[0]))
    )
    return {
        # `tool_count` remains as the backwards-compatible available-tool count.
        "tool_count": len(tools),
        "registered_tool_count": len(tools),
        "available_tool_count": len(tools),
        "callable_tool_count": callable_tool_count,
        "tool_category_summary": category_summary,
        "registry_version": REGISTRY_VERSION,
    }


def _log_stdio_payloads() -> bool:
    return bool(stdio_logger.isEnabledFor(logging.DEBUG) and _orchestrator
                and _orchestrator.wire_logs_enabled)


def _resolve_transport() -> str:
    transport = (
        getenv("UPILOT_TRANSPORT", "http").strip().lower() or "http"
    )

    args = sys.argv[1:]
    i = 0
    while i < len(args):
        if args[i] == "--transport" and i + 1 < len(args):
            transport = args[i + 1].strip().lower() or "http"
            i += 2
        else:
            i += 1

    if transport not in _MCP_TRANSPORTS:
        logger.warning("Invalid transport value: %s, falling back to http", transport)
        return "http"
    return transport


def _resolve_unity_pid() -> int:
    args = sys.argv[1:]
    if "--unity-pid" not in args:
        return 0
    index = args.index("--unity-pid") + 1
    try:
        pid = int(args[index])
        if pid > 0:
            return pid
    except (IndexError, ValueError):
        pass
    raise ValueError("--unity-pid requires a positive process ID.")


async def _watch_unity_process(pid: int, orchestrator: WsOrchestratorServer, http_server: Server) -> None:
    try:
        while True:
            await asyncio.sleep(_UNITY_PROCESS_CHECK_INTERVAL_S)
            if await asyncio.to_thread(process_exists, pid):
                continue
            logger.info("Unity process exited; shutting down Server  unityPid=%s", pid)
            orchestrator.stop()
            http_server.should_exit = True
            return
    except Exception:
        logger.exception("Unity process observation failed  unityPid=%s", pid)
        raise


def _resolve_http_config() -> tuple[str, int]:
    host = getenv("UPILOT_HTTP_HOST", CONFIG.http_host)
    port_str = getenv("UPILOT_HTTP_PORT", str(CONFIG.http_port))

    args = sys.argv[1:]
    i = 0
    while i < len(args):
        if args[i] == "--http-host" and i + 1 < len(args):
            host = args[i + 1]
            i += 2
        elif args[i] == "--http-port" and i + 1 < len(args):
            port_str = args[i + 1]
            i += 2
        else:
            i += 1

    try:
        port = int(port_str)
    except ValueError:
        logger.error("Invalid HTTP port value: %s, falling back to 8011", port_str)
        port = 8011

    return host, port


# ── Shared server state ──────────────────────────────────────────────────────

_orchestrator: WsOrchestratorServer | None = None
_facade: McpToolFacade | None = None
_http_server: Server | None = None


def _resolve_config() -> tuple[str, int]:
    """Resolve host/port from CLI args or UPILOT_* env vars."""
    host = getenv("UPILOT_HOST", CONFIG.ws_host)
    port_str = getenv("UPILOT_PORT", str(CONFIG.ws_port))

    args = sys.argv[1:]
    i = 0
    while i < len(args):
        if args[i] == "--host" and i + 1 < len(args):
            host = args[i + 1]
            i += 2
        elif args[i] == "--port" and i + 1 < len(args):
            port_str = args[i + 1]
            i += 2
        else:
            i += 1

    try:
        port = int(port_str)
    except ValueError:
        logger.error("Invalid port value: %s, falling back to 8765", port_str)
        port = 8765

    return host, port


def _workspace_folder_label() -> str:
    """Folder name of the current working directory (typically the Cursor workspace root)."""
    try:
        name = Path.cwd().resolve().name
    except OSError:
        return ""
    return (name or "").strip()[:256]


def _resolve_mcp_label() -> str:
    """Display name for Unity / diagnostics.

    If ``--label`` is present on the command line, its value is used; otherwise the
    current working directory's folder name (normally the Cursor workspace root).
    """
    args = sys.argv[1:]
    cli_label: str | None = None
    i = 0
    while i < len(args):
        if args[i] == "--label" and i + 1 < len(args):
            cli_label = args[i + 1].strip()
            i += 2
        else:
            i += 1

    if cli_label is not None:
        return cli_label[:256]

    return _workspace_folder_label()


async def _wait_for_ws_listener(
    server: WsOrchestratorServer, timeout_s: float = _WS_START_TIMEOUT_S
) -> None:
    ready = await server.wait_until_listening(timeout_s=timeout_s)
    if ready:
        logger.info(
            "upilot Unity bridge listener ready  ws=%s:%s", server.host, server.port
        )
        return

    raise RuntimeError(
        f"Unity bridge WebSocket failed to listen on {server.host}:{server.port} within {timeout_s:.1f}s"
    )


async def _stop_ws_task_fast(
    server: WsOrchestratorServer | None,
    task: asyncio.Task[None],
    *,
    context: str,
) -> None:
    if server is not None:
        server.stop()

    if task.done():
        await task
        return

    timeout_s = max(0.1, env_float("UPILOT_WS_TASK_STOP_TIMEOUT_S", 0.75))
    try:
        await asyncio.wait_for(task, timeout=timeout_s)
    except asyncio.TimeoutError:
        logger.warning(
            "Timed out waiting %.2fs for Unity bridge WebSocket task during %s; cancelling",
            timeout_s,
            context,
        )
        task.cancel()
        with contextlib.suppress(asyncio.CancelledError):
            await task


async def _bind_http_sockets(host: str, port: int) -> list[socket.socket]:
    """Pre-bind like asyncio.create_server, without Uvicorn's SO_REUSEADDR.

    No connections are accepted until Uvicorn takes ownership. Setting linger
    here also covers accepted sockets when the process is killed without cleanup.
    """
    loop = asyncio.get_running_loop()
    sockets = []
    try:
        infos = await loop.getaddrinfo(
            host or None, port, family=socket.AF_UNSPEC,
            type=socket.SOCK_STREAM, flags=socket.AI_PASSIVE,
        )
        for family, socktype, proto, _, address in set(infos):
            sock = socket.socket(family, socktype, proto)
            sockets.append(sock)
            # Match asyncio's platform default; Windows must NOT gain reuse.
            if os.name == "posix" and sys.platform != "cygwin":
                sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, True)
            if socket.has_ipv6 and family == socket.AF_INET6 and hasattr(socket, "IPPROTO_IPV6"):
                sock.setsockopt(socket.IPPROTO_IPV6, socket.IPV6_V6ONLY, True)
            linger = enable_abortive_close(sock)
            sock.bind(address)
            sock.setblocking(False)
            logger.info(
                "HTTP socket policy=abortive linger=%s address=%s",
                linger, sock.getsockname(),
            )
        if not sockets:
            raise OSError("No addresses available for HTTP listener")
        return sockets
    except BaseException:
        logger.exception("HTTP socket setup failed on %s:%s", host, port)
        for sock in sockets:
            try:
                sock.close()
            except OSError:
                logger.warning("HTTP socket cleanup failed", exc_info=True)
        raise


async def _serve_http_sockets(server: Server, host: str, port: int) -> None:
    sockets = await _bind_http_sockets(host, port)
    try:
        await server.serve(sockets=sockets)
    except BaseException:
        logger.exception("HTTP server failed on %s:%s", host, port)
        # Startup may transfer only some sockets before create_server fails.
        for listener in getattr(server, "servers", ()):
            listener.close()
        raise
    finally:
        # Uvicorn/asyncio normally own closure; close any untransferred sockets
        # too (e.g. lifespan failure or partial create_server startup failure).
        for sock in sockets:
            if sock.fileno() != -1:
                sock.close()


async def _run_http_server(
    http_host: str, http_port: int, ws_task: asyncio.Task[None], *, unity_pid: int = 0
) -> None:
    global _http_server
    mcp.settings.host = http_host
    mcp.settings.port = http_port
    app = mcp.streamable_http_app()
    session_manager = mcp.session_manager
    streamable_app = StreamableHTTPASGIApp(session_manager)

    @contextlib.asynccontextmanager
    async def combined_lifespan(_app: Starlette):
        async with session_manager.run():
            try:
                await _wait_for_ws_listener(_orchestrator)
                yield
            except Exception:
                if not ws_task.done():
                    raise
                await ws_task
                raise
            finally:
                if _http_server is not None:
                    _http_server.should_exit = True
                try:
                    await _stop_ws_task_fast(
                        _orchestrator,
                        ws_task,
                        context="HTTP shutdown",
                    )
                except asyncio.CancelledError:
                    raise
                except Exception:
                    logger.exception(
                        "Unity bridge WebSocket task terminated with error during HTTP shutdown"
                    )

    wrapped_app = Starlette(
        debug=app.debug,
        routes=list(app.routes),
        middleware=list(app.user_middleware),
        lifespan=combined_lifespan,
    )

    for route in wrapped_app.router.routes:
        if getattr(route, "path", None) == mcp.settings.streamable_http_path:
            route.app = streamable_app

    # Landing endpoint for humans/tools that probe the server root.
    # The MCP Streamable HTTP transport remains mounted at /mcp.
    async def root_endpoint(request):
        from starlette.responses import JSONResponse

        endpoint = str(request.url.replace(path=mcp.settings.streamable_http_path, query=""))
        return JSONResponse({
            "status": "ok",
            "name": "UPilot",
            "message": "UPilot MCP server is running. Configure MCP clients to use the mcpEndpoint URL.",
            "mcpEndpoint": endpoint,
            "health": str(request.url.replace(path="/health", query="")),
            "stats": str(request.url.replace(path="/stats", query="")),
        })

    async def queue_endpoint(request):
        from starlette.responses import JSONResponse
        # Internal Editor read-only view; AI actions remain on the MCP tool.
        response = await _get_facade().queue_inventory()
        return JSONResponse({"ok": response.ok, "data": response.data,
                             "error": response.error.code if response.error else None})

    async def queue_cleanup_endpoint(request):
        from .queue_http import cleanup_endpoint
        return await cleanup_endpoint(request, _get_facade())

    # Friendly endpoint for clients that probe /mcp with a browser-like GET.
    # Actual MCP JSON-RPC requests must still use POST against the same path.
    async def mcp_get_endpoint(request):
        from starlette.responses import JSONResponse

        endpoint = str(request.url.replace(path=mcp.settings.streamable_http_path, query=""))
        return JSONResponse({
            "status": "ok",
            "name": "UPilot",
            "message": "This is the UPilot MCP endpoint. GET is informational only; MCP JSON-RPC calls require POST.",
            "mcpEndpoint": endpoint,
            "requiredMethod": "POST",
            "requiredHeaders": {
                "Content-Type": "application/json",
                "Accept": "application/json, text/event-stream",
            },
            "health": str(request.url.replace(path="/health", query="")),
            "example": {
                "jsonrpc": "2.0",
                "id": 1,
                "method": "tools/list",
                "params": {},
            },
        })

    # Add a simple health endpoint for liveness probes
    async def health_endpoint(request):
        from starlette.responses import JSONResponse
        config_status = config_status_snapshot()
        session = _orchestrator.session_manager.active if _orchestrator else None
        now_ms = int(time.time() * 1000)
        heartbeat_at = int(session.last_heartbeat_at) if session else 0
        connected = _orchestrator.is_ready() if _orchestrator else False
        tool_summary = _build_tool_availability_summary(
            connected=connected,
            server_ready=connected,
            write_access_approved=CONFIG.write_access_approved,
        )
        payload = {
            "status": "ok",
            "unity_connected": connected,
            "project_path": session.project_path if session else "",
            "unity_version": session.unity_version if session else "",
            "heartbeat_age_ms": max(0, now_ms - heartbeat_at) if heartbeat_at else None,
            "server_pid": os.getpid(),
            "server_uptime_ms": max(0, int((time.time() - _SERVER_STARTED_AT) * 1000)),
            "http_port": http_port,
            "ws_port": _orchestrator.port if _orchestrator else CONFIG.ws_port,
            "write_access_approved": CONFIG.write_access_approved,
            "timestamp": time.time(),
        }
        payload.update(tool_summary)
        payload.update(config_status)
        payload.update(version_payload())
        readiness = _orchestrator.bridge_readiness_status() if _orchestrator else {
            "bridgeReadyContractVersion": BRIDGE_READY_CONTRACT_VERSION, "bridgeReady": False,
            "connectionPhase": "disconnected", "bootstrapReceipt": None,
        }
        payload.update(readiness)
        payload["bridge_ready"] = readiness["bridgeReady"]
        payload["bridge_ready_contract_version"] = readiness["bridgeReadyContractVersion"]
        payload["connection_phase"] = readiness["connectionPhase"]
        payload["bootstrap_receipt"] = readiness["bootstrapReceipt"]
        payload["configured_project_path"] = str(configured_project_root().resolve())
        payload["bridge_session_id"] = session.session_id if session else ""
        # Bounded transport evidence; never return the underlying event history.
        oversize = getattr(_orchestrator, "_oversize_observations", []) if _orchestrator else []
        latest = oversize[-1] if oversize else {}
        payload["bridge_diagnostics"] = {
            "connected_at_ms": getattr(_orchestrator, "_last_bridge_connected_at_ms", 0) if _orchestrator else 0,
            "authenticated_at_ms": getattr(_orchestrator, "_last_bridge_authenticated_at_ms", 0) if _orchestrator else 0,
            "disconnected_at_ms": getattr(_orchestrator, "_last_bridge_disconnected_at_ms", 0) if _orchestrator else 0,
            "last_close_reason": str(getattr(_orchestrator, "_last_bridge_close_reason", "") or "")[:256],
            "oversize_count": getattr(_orchestrator, "_oversize_count", len(oversize)) if _orchestrator else 0,
            "oversize_at_ms": int(latest.get("observedAt") or 0),
            "oversize_source": str(latest.get("sourceEvent") or "")[:128],
            "oversize_actual_bytes": int(latest.get("actualBytes") or 0),
            "oversize_limit_bytes": int(latest.get("limitBytes") or 0),
            "last_close_code": (
                str(getattr(_orchestrator, "_last_bridge_close_code", "") or "")[:16]
                if _orchestrator and getattr(_orchestrator, "_last_bridge_disconnected_at_ms", 0) >= int(latest.get("observedAt") or 0)
                else "1009" if latest.get("closeCode") == 1009 else ""
            ),
        }
        observation_builder = getattr(_orchestrator, "editor_observation", None) if _orchestrator else None
        if not connected:
            payload["editor_observation"] = {
                "status": "unknown", "reason": readiness["connectionPhase"],
                "observed_at_ms": now_ms,
            }
        elif callable(observation_builder):
            try:
                payload["editor_observation"] = observation_builder(
                    observed_at_ms=now_ms, network_connected=connected
                )
            except Exception as ex:
                logger.warning("Failed to build cached Editor observation: %s", ex)
                payload["editor_observation"] = {
                    "status": "unknown",
                    "reason": "observation_error",
                    "observed_at_ms": now_ms,
                }
        else:
            payload["editor_observation"] = {
                "status": "unknown",
                "reason": "evidence_unavailable",
                "observed_at_ms": now_ms,
            }
        # Optional bounded round trip through the existing read-only command.
        # Never route repair verification through cached status or replay a job.
        if request.query_params.get("probe") == "bridge":
            expected_session = request.query_params.get("session", "")
            nonce = request.query_params.get("nonce", "")[:64]
            payload["bridge_probe_ok"] = False
            payload["bridge_probe_nonce"] = nonce
            if len(expected_session) > 128 or len(nonce) != 32:
                payload["bridge_probe_error"] = "Invalid bounded read-only probe identity."
            elif not connected or not session or session.session_id != expected_session:
                payload["bridge_probe_error"] = "Bridge session is absent or changed."
            else:
                command_id = new_id("repair-probe")
                probe_server = _orchestrator
                pending = probe_server.register_pending(command_id)
                probe_started_at = time.monotonic()
                async def observe_probe():
                    await probe_server.send_command(command_id, "editor.state", {})
                    return await pending
                try:
                    result = await asyncio.wait_for(observe_probe(), timeout=5.0)
                    payload["bridge_probe_ok"] = (
                        result.get("type") == "result"
                        and result.get("name") == "editor.state"
                        and result.get("sessionId") == expected_session
                        and _orchestrator is probe_server
                        and probe_server.session_manager.active is session
                        and probe_server.result_connection_current(result)
                    )
                    if not payload["bridge_probe_ok"]:
                        payload["bridge_probe_error"] = "Read-only response or session did not match."
                except (asyncio.TimeoutError, ConnectionError, OSError) as ex:
                    payload["bridge_probe_error"] = (type(ex).__name__ + ": " + str(ex))[:256]
                    logger.error(
                        "[UPilot][Health] Bridge 只读探测失败 serverPid=%s project=%s "
                        "phase=bridge_roundtrip elapsedMs=%.1f exceptionType=%s",
                        payload["server_pid"], payload["configured_project_path"].replace("\r", " ").replace("\n", " ")[:512],
                        max(0.0, (time.monotonic() - probe_started_at) * 1000), type(ex).__name__,
                        exc_info=True,
                    )
                finally:
                    probe_server.unregister_pending(command_id)
                    current_session = _orchestrator.session_manager.active if _orchestrator else None
                    current_readiness = _orchestrator.bridge_readiness_status() if _orchestrator else {
                        "bridgeReadyContractVersion": BRIDGE_READY_CONTRACT_VERSION, "bridgeReady": False,
                        "connectionPhase": "disconnected", "bootstrapReceipt": None,
                    }
                    same_owner = bool(_orchestrator is probe_server and current_session is session
                                      and readiness["bootstrapReceipt"]
                                      and current_readiness["bootstrapReceipt"] == readiness["bootstrapReceipt"])
                    verified = bool(payload["bridge_probe_ok"] and same_owner and current_readiness["bridgeReady"])
                    phase = current_readiness["connectionPhase"]
                    if current_readiness["bridgeReady"] and not verified:
                        phase = "connection_changed" if not same_owner else "probe_unverified"
                    response_at = time.time()
                    heartbeat_at = int(current_session.last_heartbeat_at) if current_session else 0
                    payload.update(current_readiness)
                    payload.update(_build_tool_availability_summary(
                        connected=verified, server_ready=verified,
                        write_access_approved=CONFIG.write_access_approved,
                    ))
                    payload.update({
                        "bridge_probe_ok": verified, "unity_connected": verified,
                        "bridgeReady": verified, "bridge_ready": verified,
                        "connectionPhase": phase, "connection_phase": phase,
                        "bootstrapReceipt": current_readiness["bootstrapReceipt"] if verified else None,
                        "bootstrap_receipt": current_readiness["bootstrapReceipt"] if verified else None,
                        "bridge_session_id": current_session.session_id if current_session else "",
                        "project_path": current_session.project_path if current_session else "",
                        "unity_version": current_session.unity_version if current_session else "",
                        "heartbeat_age_ms": max(0, int(response_at * 1000) - heartbeat_at) if heartbeat_at else None,
                        "timestamp": response_at,
                    })
                    if not verified:
                        payload.setdefault("bridge_probe_error", "Bridge readiness or connection changed before probe response.")
                        payload["editor_observation"] = {
                            "status": "unknown", "reason": phase, "observed_at_ms": int(response_at * 1000),
                        }
        return JSONResponse(payload)

    # Stats endpoint for the upilot status window
    async def stats_endpoint(request):
        from starlette.responses import JSONResponse
        ws_count = _orchestrator.ws_connection_count if _orchestrator else 0
        http_sessions = 0
        try:
            sm = getattr(mcp, "session_manager", None)
            if sm is not None:
                http_sessions = len(getattr(sm, "_sessions", {}))
        except Exception:
            pass
        connected = bool(_orchestrator and _orchestrator.is_ready())
        server_ready = bool(_orchestrator and _orchestrator.is_ready())
        tool_summary = _build_tool_availability_summary(
            connected=connected,
            server_ready=server_ready,
            write_access_approved=CONFIG.write_access_approved,
        )
        payload = {
            "ws_connections": ws_count,
            "http_sessions": http_sessions,
            "server_uptime_ms": max(0, int((time.time() - _SERVER_STARTED_AT) * 1000)),
            "project_path": (_orchestrator.session_manager.active.project_path
                             if _orchestrator and _orchestrator.session_manager.active else ""),
        }
        payload.update(tool_summary)
        payload.update(version_payload())
        return JSONResponse(payload)

    wrapped_app.router.routes.insert(
        0,
        starlette.routing.Route(
            mcp.settings.streamable_http_path,
            endpoint=mcp_get_endpoint,
            methods=["GET"],
        )
    )
    wrapped_app.router.routes.append(
        starlette.routing.Route("/", endpoint=root_endpoint)
    )
    wrapped_app.router.routes.append(
        starlette.routing.Route("/health", endpoint=health_endpoint)
    )
    wrapped_app.router.routes.append(
        starlette.routing.Route("/stats", endpoint=stats_endpoint)
    )
    wrapped_app.router.routes.append(starlette.routing.Route("/queue", endpoint=queue_endpoint, methods=["GET"]))
    wrapped_app.router.routes.append(starlette.routing.Route("/queue/cleanup", endpoint=queue_cleanup_endpoint, methods=["POST"]))

    control_token = os.environ.pop("UPILOT_CONTROL_TOKEN", "")
    if control_token:
        from .managed_stop import managed_stop_request

        async def stop_endpoint(request):
            return await managed_stop_request(request, token=control_token, orchestrator=_orchestrator,
                                              http_server=server)

        wrapped_app.router.routes.append(starlette.routing.Route("/control/stop", endpoint=stop_endpoint, methods=["POST"]))

    config = Config(
        app=wrapped_app,
        host=http_host,
        port=http_port,
        log_config=None,  # Keep the Server's project thresholds and stderr/file handlers.
        proxy_headers=not bool(control_token),  # Stop admission needs the socket peer, not forwarded headers.
        timeout_keep_alive=30,
        timeout_notify=30,
        access_log=True,
    )
    server = Server(config)
    _http_server = server
    unity_watch = asyncio.create_task(_watch_unity_process(unity_pid, _orchestrator, server)) if unity_pid else None
    try:
        await _serve_http_sockets(server, http_host, http_port)
    finally:
        if unity_watch is not None:
            unity_watch.cancel()
            with contextlib.suppress(asyncio.CancelledError):
                await unity_watch
        if _http_server is server:
            _http_server = None


@asynccontextmanager
async def _lifespan(app: FastMCP):
    if _resolve_transport() == "http":
        yield
        return

    global _orchestrator, _facade
    host, port = _resolve_config()
    mcp_label = _resolve_mcp_label()
    _orchestrator = WsOrchestratorServer(
        host=host,
        port=port,
        mcp_label=mcp_label,
        expected_project_path=str(configured_project_root()),
        tool_inventory=ToolInventoryExporter(mcp._tool_manager.list_tools, REGISTRY.list),
    )
    _facade = McpToolFacade(_orchestrator)
    task = asyncio.create_task(
        _orchestrator.start(), name=f"upilot-ws-{host}:{port}"
    )
    try:
        await _wait_for_ws_listener(_orchestrator)
    except Exception:
        logger.exception(
            "Failed to start Unity bridge WebSocket listener  ws=%s:%s", host, port
        )
        try:
            await _stop_ws_task_fast(_orchestrator, task, context="startup failure")
        except Exception:
            logger.exception(
                "Unity bridge WebSocket task terminated with error during startup"
            )
        raise

    logger.info("UPilot MCP server started  ws=%s:%s", host, port)
    try:
        yield
    finally:
        try:
            await _stop_ws_task_fast(_orchestrator, task, context="stdio shutdown")
        except asyncio.CancelledError:
            raise
        except Exception:
            logger.exception(
                "Unity bridge WebSocket task terminated with error during shutdown"
            )


class _UPilotFastMCP(FastMCP):
    def add_tool(self, fn, *args, **kwargs):
        super().add_tool(fn, *args, **kwargs)
        name = args[0] if args else kwargs.get("name")
        tool = self._tool_manager.get_tool(name or fn.__name__)
        # Apply at registration, including modules imported before this runtime.
        # Validation retains the original Pydantic model; only display titles change.
        tool.parameters = without_schema_titles(tool.parameters)


mcp = _UPilotFastMCP("upilot", lifespan=_lifespan, stateless_http=True)

_PLAYMODE_HIDDEN_TOOLS = {
    "unity_compile",
    "unity_safe_compile_and_wait",
}


def _get_facade() -> McpToolFacade:
    if _facade is None:
        raise RuntimeError("Server not initialized")
    return _facade


def _response_context() -> dict[str, Any]:
    if _facade is None:
        return {
            "unityConnected": False,
            "authoritative": False,
            "playModeState": "unknown",
            "isPlaying": False,
            "isPaused": False,
            "isCompiling": False,
            "compileStatus": "unknown",
            "compileErrorCount": 0,
            "compileWarningCount": 0,
            "activeScene": "",
            "sessionId": "",
            "lastHeartbeatAt": 0,
            "source": "unavailable",
            "updatedAt": 0,
            "ageMs": 0,
            "isStale": True,
            "timestamp": int(time.time() * 1000),
        }

    server = _facade.server
    session = server.session_manager.active
    compile_state = server.state.compile
    context = server.state.response_context(stale_after_ms=CONFIG.context_stale_ms)
    context.update({
        "unityConnected": server.is_ready(),
        "compileStatus": compile_state.status,
        "compilePhase": compile_state.phase,
        "compileErrorCount": compile_state.error_count,
        "compileWarningCount": compile_state.warning_count,
        "sessionId": session.session_id if session else context.get("sessionId", ""),
        "lastHeartbeatAt": session.last_heartbeat_at if session else 0,
    })
    return context


def _payload(r) -> CallToolResult:
    response_context = getattr(r, "context", None) or _response_context()
    if r.ok and getattr(r, "detail_level", "full") == "summary":
        response_context = summary_context(response_context)
    structured = stringify_wire_ids({
        "schemaVersion": 2,
        "ok": r.ok,
        "data": r.data,
        "context": response_context,
        "timing": getattr(r, "timing", None) or {"totalMs": 0, "queueMs": 0, "bridgeMs": 0, "unityExecutionMs": 0},
        "error": (
            {
                "code": r.error.code,
                "message": r.error.message,
                "detail": r.error.detail,
            }
            if r.error
            else None
        ),
        "requestId": r.request_id,
        "timestamp": r.timestamp,
    })
    text_payload = json.dumps(structured, ensure_ascii=False)
    return CallToolResult(
        content=[TextContent(type="text", text=text_payload)],
        structuredContent=structured,
        isError=not r.ok,
    )


def _state_is_playmode(state: str | None) -> bool:
    return (state or "").strip().lower() in {"play", "playing", "pause", "paused"}


async def _unity_is_playmode() -> bool:
    if _facade is None:
        return False

    try:
        state = await _facade.editor_state()
        if state.ok and state.data:
            if bool(state.data.get("isPlaying", False)) or bool(
                state.data.get("isPaused", False)
            ):
                return True
            return _state_is_playmode(str(state.data.get("playModeState", "")))
    except Exception as ex:
        logger.debug("Failed to query Unity play mode for MCP tool filtering: %s", ex)

    editor = _facade.server.state.editor
    return _state_is_playmode(editor.play_mode_state)


async def _reject_compile_in_playmode(tool_name: str, *, allow_compile_recovery: bool = True):
    execution = (
        _facade.server.state.execution_state(stale_after_ms=CONFIG.context_stale_ms)
        if _facade is not None
        else {}
    )
    compile_phase = str(execution.get("compilePhase") or "").lower()
    active_compile_recovery = compile_phase in {
        "queued", "compiling", "compiler_finished", "domain_reload", "verifying"
    }
    completed_reload_recovery = bool(
        tool_name == "unity_safe_compile_and_wait"
        and execution.get("compileRequestId")
        and compile_phase in {"completed", "failed"}
        and (not execution.get("authoritative") or execution.get("isStale"))
    )
    safe_compile_recovery = (
        allow_compile_recovery
        and tool_name in {"unity_safe_compile_and_wait", "unity_sync_after_disk_write"}
        and (active_compile_recovery or completed_reload_recovery)
        and not _state_is_playmode(str(execution.get("playModeState") or ""))
    )
    # Do not perform a live Editor query while recovering an existing compile:
    # that query itself waits for Domain Reload reconnect and can erase the
    # evidence needed by the workflow to attach to the original request.
    if safe_compile_recovery:
        return None

    is_playmode = await _unity_is_playmode()
    if is_playmode:
        detail = {
            **execution,
            "tool": tool_name,
            "status": "blocked",
            "blocked": True,
            "blockedReason": "PlayMode",
            "playModeBlocked": True,
            "nextAction": "Exit PlayMode after user confirmation, then retry the same compile request.",
        }
        return _log_tool_result(
            tool_name,
            _payload(
                fail(
                    new_id("req"),
                    "EDITOR_IN_PLAY_MODE",
                    "Unity 正在 PlayMode 或暂停状态，MCP 不允许全局资源刷新或触发 Unity 编译。",
                    detail,
                )
            ),
        )

    if _facade is not None and not safe_compile_recovery and (
        not execution.get("authoritative")
        or execution.get("isStale")
        or execution.get("playModeState") != "edit"
    ):
        return _log_tool_result(
            tool_name,
            _payload(
                fail(
                    new_id("req"),
                    "EDITOR_CONTEXT_NOT_READY",
                    "Unity Editor context is stale, unknown, or recovering after Domain Reload.",
                    {
                        **execution,
                        "tool": tool_name,
                        "status": execution.get("status") or "unknown",
                        "blocked": True,
                    },
                )
            ),
        )
    return None


def _reject_write_if_unapproved(tool_name: str):
    refresh_config_if_changed()
    if CONFIG.write_access_approved:
        return None
    return _log_tool_result(
        tool_name,
        _payload(
            fail(
                new_id("req"),
                "WRITE_ACCESS_NOT_APPROVED",
                "UPilot is in safe mode. Enable project write access in the Unity UPilot first setup or .upilot/config.json before using this tool.",
                {"tool": tool_name, "configKey": "safety.writeAccessApproved"},
            )
        ),
    )


_SENSITIVE_LOG_KEYS = {"ownertoken", "authorization", "password", "secret", "token"}


def _redact_log_value(value: Any, key: str = "") -> Any:
    if key.lower() in _SENSITIVE_LOG_KEYS or key.lower().endswith("token"):
        return "[redacted]"
    if isinstance(value, dict):
        return {str(item_key): _redact_log_value(item_value, str(item_key)) for item_key, item_value in value.items()}
    if isinstance(value, list):
        return [_redact_log_value(item) for item in value]
    return value


def _redact_log_text(value: str) -> str:
    try:
        return json.dumps(_redact_log_value(json.loads(value)), ensure_ascii=False)
    except (TypeError, ValueError, json.JSONDecodeError):
        return value


def _log_tool_result(tool_name: str, result_payload: CallToolResult | str):
    if _log_stdio_payloads():
        if isinstance(result_payload, CallToolResult):
            log_text = result_payload.content[0].text if result_payload.content else ""
        else:
            log_text = result_payload
        stdio_logger.debug("STDIO RESULT %s %s", tool_name, _redact_log_text(log_text))
    return result_payload


def _log_tool_call(tool_name: str, args: dict[str, Any]) -> None:
    if _log_stdio_payloads():
        stdio_logger.debug("STDIO CALL %s %s", tool_name, json.dumps(_redact_log_value(args), ensure_ascii=False))


# ── Tool definitions ─────────────────────────────────────────────────────────
# Domain tool modules register themselves against the shared FastMCP instance.
from .mcp_tools import status_tools as _status_tools
from .mcp_tools import compile_tools as _compile_tools
from .mcp_tools import task_tools as _task_tools
from .mcp_tools import screenshot_tools as _screenshot_tools
from .mcp_tools import snapshot_tools as _snapshot_tools
from .mcp_tools import fast_capture_tools as _fast_capture_tools
from .mcp_tools import assetprobe_tools as _assetprobe_tools
from .mcp_tools import assetprobe_operation_tools as _assetprobe_operation_tools
from .mcp_tools import memory_explorer_tools as _memory_explorer_tools
from .mcp_tools import ugui_layout_tools as _ugui_layout_tools
from .mcp_tools import rendering_diagnostics_tools as _rendering_diagnostics_tools
from .mcp_tools import resource_tools as _resource_tools
from .mcp_tools import reflection_tools as _reflection_tools
from .mcp_tools import execution_tools as _execution_tools
from .mcp_tools import test_tools as _test_tools
from .mcp_tools import build_tools as _build_tools
from .mcp_tools import analysis_tools as _analysis_tools
from .mcp_tools import flow_tools as _flow_tools
from .mcp_tools import monohook_tools as _monohook_tools




































# --- UIToolkit 相关 MCP 工具已关闭：unity_uitoolkit_*、unity_wait_condition（恢复请查 git 历史） ---




























# ── M07 Console 日志读取 ─────────────────────────────────────────────────────










# ── M08 GameObject 操作 ──────────────────────────────────────────────────────














# ── M09 Scene 管理 ──────────────────────────────────────────────────────────


















# ── M10 Component 操作 ──────────────────────────────────────────────────────












# ── M11 截图能力 ────────────────────────────────────────────────────────────










# ── M12 Asset 管理 ──────────────────────────────────────────────────────────
























# ── M13 Prefab 操作 ─────────────────────────────────────────────────────────












# ── M14 Material 与 Shader ──────────────────────────────────────────────────












# ── M15 菜单项执行 ──────────────────────────────────────────────────────────






# ── M16 Package 管理 ────────────────────────────────────────────────────────










# ── M17 测试运行 ────────────────────────────────────────────────────────────








# ── M18 脚本读写 ────────────────────────────────────────────────────────────










# ── M20 反射调用 ────────────────────────────────────────────────────────────








# ── M21 批量操作 ────────────────────────────────────────────────────────────








# ── M22 Selection 管理 ──────────────────────────────────────────────────────








# ── M23 MCP Resources ──────────────────────────────────────────────────────






















# ── M26 验收自动化工具 ─────────────────────────────────────────────────────














# ── M24 Build Pipeline ─────────────────────────────────────────────────────










# ── M25 Editor Commands ─────────────────────────────────────────────────────
































_original_tool_manager_call_tool = mcp._tool_manager.call_tool
_MCP_TOOL_LOG_FILES = {
    "csharp_eval": "csharp_eval.log",
    "unity_reflection_call": "unity_reflection_call.log",
    "csharp_object_dump": "csharp_object_dump.log",
}
_MCP_TOOL_LOG_WRITERS: dict[Path, DailyLogWriter] = {}
_MCP_TOOL_LOG_LOCK = threading.Lock()


def _mcp_tool_log_project_root() -> Path | None:
    if _facade is None:
        return None

    server = _facade.server
    session = getattr(getattr(server, "session_manager", None), "active", None)
    project_path = str(getattr(session, "project_path", "") or "").strip()
    if not project_path:
        state = getattr(server, "state", None)
        project_path = str(getattr(state, "project_path", "") or "").strip()
    if not project_path:
        return None
    return Path(project_path).expanduser().resolve()


def _mcp_tool_log_json_default(value: Any) -> Any:
    model_dump = getattr(value, "model_dump", None)
    if callable(model_dump):
        try:
            return model_dump(mode="json", by_alias=True)
        except Exception:
            pass
    return str(value)


def _mcp_result_failed(result: Any) -> bool:
    if getattr(result, "isError", False):
        return True
    if isinstance(result, dict):
        return result.get("ok") is False or result.get("isError") is True
    structured = getattr(result, "structuredContent", None)
    if isinstance(structured, dict) and structured.get("ok") is False:
        return True
    # FastMCP may return content blocks, or (content, structuredContent).
    if isinstance(result, tuple) and len(result) == 2:
        return _mcp_result_failed(result[1]) or _mcp_result_failed(result[0])
    content = getattr(result, "content", result if isinstance(result, list) else [])
    for item in content or []:
        text = item.get("text") if isinstance(item, dict) else getattr(item, "text", None)
        if isinstance(text, str):
            try:
                payload = json.loads(text)
            except ValueError:
                continue
            if isinstance(payload, dict) and payload.get("ok") is False:
                return True
    return False


def _mcp_result_cancelled(result: Any) -> bool:
    structured = getattr(result, "structuredContent", None)
    if isinstance(structured, dict):
        return _mcp_result_cancelled(structured)
    if isinstance(result, dict):
        error = result.get("error") or {}
        return isinstance(error, dict) and error.get("code") in {"EXECUTION_CANCELLED", "OPERATION_CANCELLED"}
    if isinstance(result, tuple) and len(result) == 2:
        return _mcp_result_cancelled(result[1]) or _mcp_result_cancelled(result[0])
    content = getattr(result, "content", result if isinstance(result, list) else [])
    for item in content or []:
        text = item.get("text") if isinstance(item, dict) else getattr(item, "text", None)
        if isinstance(text, str):
            try:
                if _mcp_result_cancelled(json.loads(text)):
                    return True
            except ValueError:
                pass
    return False


def _mcp_result_payload(result: Any) -> dict:
    structured = getattr(result, "structuredContent", None)
    if isinstance(structured, dict) and structured:
        return structured
    if isinstance(result, dict):
        return result
    if isinstance(result, tuple) and len(result) == 2:
        return _mcp_result_payload(result[1]) or _mcp_result_payload(result[0])
    content = getattr(result, "content", result if isinstance(result, list) else [])
    for item in content or []:
        text = item.get("text") if isinstance(item, dict) else getattr(item, "text", None)
        if isinstance(text, str):
            try:
                payload = json.loads(text)
            except ValueError:
                continue
            if isinstance(payload, dict) and any(key in payload for key in ("ok", "error", "isError")):
                return payload
    return {}


def _mcp_failure_summary(result: Any) -> str:
    payload = _mcp_result_payload(result)
    error = payload.get("error") or {}
    if isinstance(error, dict) and error:
        detail = error.get("detail") or {}
        detail = detail if isinstance(detail, dict) else {}
        summary = {"requestId": payload.get("requestId"), "code": error.get("code"),
                   "message": error.get("message")}
        for key in ("operationId", "taskId", "runGuid", "compileOperationId", "writeBatchId",
                    "exceptionType", "exceptionMessage"):
            if key in detail:
                summary[key] = detail[key]
        text = json.dumps(summary, ensure_ascii=False)
        stack = detail.get("stackTrace")
        return text + "\n" + stack if isinstance(stack, str) and stack else text
    return "isError=true; inspect the original tool result"


# Only read-only observations may share a diagnostic scope across MCP calls.
# An execute/start with an existing ID is still a separate user invocation.
_MCP_OBSERVATION_SCOPES = {
    "unity_reflection_operation_status": ("reflection", "operationId"),
    "unity_reflection_operation_wait": ("reflection", "operationId"),
    "unity_operation_status": ("operation", "operationId"),
    "unity_operation_wait": ("operation", "operationId"),
    "unity_task_status": ("task", "taskId"),
    "unity_write_batch_status": ("write-batch", "writeBatchId"),
    "unity_snapshot_status": ("snapshot", "snapshotId"),
    "unity_test_status": ("test", "runGuid"),
    "unity_test_results": ("test", "runGuid"),
    "unity_compile_status": ("compile", "compileRequestId"),
    "unity_compile_wait": ("compile", "compileRequestId"),
    "unity_upilot_update_status": ("upilot-update", "updateId"),
}


def _mcp_diagnostic_identity(name, arguments, call_id, *, result=None, error=None):
    observation = _MCP_OBSERVATION_SCOPES.get(name)
    payload = _mcp_result_payload(result)
    failure = payload.get("error") or {}
    failure = failure if isinstance(failure, dict) else {}
    detail = failure.get("detail") or {}
    detail = detail if isinstance(detail, dict) else {}
    data = payload.get("data") or {}
    data = data if isinstance(data, dict) else {}
    if observation:
        family, field = observation
        identity = next((source[field] for source in (arguments, detail, data)
                         if isinstance(source.get(field), str) and source[field]), None)
        if identity:
            root = (family, failure.get("code"), failure.get("message"),
                    detail.get("exceptionType"), detail.get("stackTrace"))
            if error is not None:
                root = (family, type(error).__qualname__, str(error))
            # Task producers already own this scope and flush observations at finalization.
            scope = identity if family == "task" else f"mcp:{family}|{field}={identity}"
            return {"diagnostic_scope": scope,
                    "diagnostic_fingerprint": json.dumps(root, ensure_ascii=False),
                    "diagnostic_terminal": detail.get("terminal") is True or data.get("terminal") is True}
    return {"diagnostic_scope": call_id, "diagnostic_terminal": True}


def _flush_mcp_observation_diagnostics(scope):
    # Use the existing bounded filter's recovery path, once for the shared pair.
    seen = set()
    for handler in logging.getLogger().handlers:
        for diagnostic_filter in handler.filters:
            if isinstance(diagnostic_filter, RepeatDiagnosticFilter) and id(diagnostic_filter) not in seen:
                seen.add(id(diagnostic_filter))
                diagnostic_filter.flush(scope)


def _report_mcp_call_log_failure(operation, path, error):
    try:
        if not logger.hasHandlers():
            report_log_failure(operation, path, error)
            return
        # This independent sink may use the general Server file; its own file-fault
        # handler still writes directly to stderr and never reenters logging.
        logger.error("[UPilot] ERROR log MCP call %s path=%s", operation, path,
                     exc_info=(type(error), error, error.__traceback__),
                     extra={"diagnostic_fingerprint": f"mcp-call-log|{operation}|{path}"})
    except Exception:
        report_log_failure(operation, path, error)


def _write_mcp_tool_call_log(
    tool_name: str,
    parameters: dict[str, Any],
    *,
    call_id: str,
    started_at: str,
    started_clock: float,
    event: str,
    context=None,
    result: Any = None,
    error: BaseException | None = None,
) -> None:
    file_name = _MCP_TOOL_LOG_FILES.get(tool_name)
    if not file_name:
        return
    log_path: Path | str = file_name
    try:
        status, level = "running", "INFO"
        if event == "call.end":
            if isinstance(error, asyncio.CancelledError) or (error is None and _mcp_result_cancelled(result)):
                status = "cancelled"
            elif error is not None:
                status, level = "failed", "EXCEPTION"
            elif _mcp_result_failed(result):
                status, level = "failed", "ERROR"
            else:
                status = "succeeded"
        if LOG_LEVELS[level] < LOG_LEVELS[SERVER_LOG_LEVEL]:
            return
        project_root = _mcp_tool_log_project_root()
        if project_root is None:
            raise RuntimeError("MCP tool call log project path unavailable")
        now = datetime.now().astimezone().isoformat(timespec="milliseconds")
        record: dict[str, Any] = {
            "time": now, "tool": tool_name, "callId": call_id,
            "event": event, "startedAt": started_at, "parameters": parameters,
            "status": status, "level": level,
        }
        request_id = getattr(getattr(context, "request_context", None), "request_id", None)
        if request_id is not None:
            record["requestId"] = request_id
        if OPERATION_ID.get():
            record["operationId"] = OPERATION_ID.get()
        if event == "call.end":
            record["endedAt"] = now
            record["durationMs"] = round((time.perf_counter() - started_clock) * 1000, 3)
            if error is None:
                record["result"] = result
            else:
                record["error"] = {
                    "type": type(error).__name__, "message": str(error),
                    "stackTrace": "".join(traceback.format_exception(type(error), error, error.__traceback__)),
                }
        line = json.dumps(record, ensure_ascii=False, separators=(",", ":"),
                          default=_mcp_tool_log_json_default) + "\n"
        log_path = output_path(project_root, MCP_CALLS) / file_name
        with _MCP_TOOL_LOG_LOCK:
            writer = _MCP_TOOL_LOG_WRITERS.setdefault(log_path, DailyLogWriter(log_path, report=_report_mcp_call_log_failure))
        writer.append(line)
    except Exception as ex:
        _report_mcp_call_log_failure(event, log_path, ex)


async def _call_tool_with_strict_arguments(
    name: str,
    arguments: dict[str, Any],
    context=None,
    convert_result: bool = False,
):
    origin_token = REQUEST_ORIGIN.set(request_origin_from_context(context))
    try:
        original_arguments = dict(arguments or {})
        log_identity = dict(call_id=new_id("call"), started_at=datetime.now().astimezone().isoformat(timespec="milliseconds"),
                            started_clock=time.perf_counter(), context=context)
        _write_mcp_tool_call_log(name, original_arguments, event="call.start", **log_identity)
        try:
            from .maintenance_admission import tool_block
            admission = tool_block(_facade.server if _facade is not None else None, name)
            if admission is not None:
                result = _payload(fail(new_id("req"), "SERVICE_MAINTENANCE_RESERVED",
                                       "Business admission belongs to the current maintenance owner.", admission))
            else:
                tool = mcp._tool_manager.get_tool(name)
                if tool is not None:
                    arguments, argument_error = normalize_public_mcp_arguments(
                        name, arguments or {}, tool.parameters
                    )
                    if argument_error:
                        raise ValueError(json.dumps(argument_error, ensure_ascii=False))
                result = await _original_tool_manager_call_tool(
                    name, arguments, context=context, convert_result=convert_result
                )
        except asyncio.CancelledError as ex:
            _write_mcp_tool_call_log(name, original_arguments, error=ex, event="call.end", **log_identity)
            diagnostic = _mcp_diagnostic_identity(name, original_arguments, log_identity["call_id"], error=ex)
            if diagnostic["diagnostic_scope"] != log_identity["call_id"]:
                _flush_mcp_observation_diagnostics(diagnostic["diagnostic_scope"])
            raise
        except Exception as ex:
            _write_mcp_tool_call_log(name, original_arguments, error=ex, event="call.end", **log_identity)
            diagnostic = _mcp_diagnostic_identity(name, original_arguments, log_identity["call_id"], error=ex)
            logger.error("MCP tool failed name=%s callId=%s scope=%s", name, log_identity["call_id"], diagnostic["diagnostic_scope"],
                         exc_info=True, extra=diagnostic)
            raise
        _write_mcp_tool_call_log(name, original_arguments, result=result, event="call.end", **log_identity)
        diagnostic = _mcp_diagnostic_identity(name, original_arguments, log_identity["call_id"], result=result)
        if _mcp_result_failed(result) and not _mcp_result_cancelled(result):
            logger.error("MCP tool returned failure name=%s callId=%s scope=%s error=%s", name, log_identity["call_id"], diagnostic["diagnostic_scope"], _mcp_failure_summary(result),
                         extra=diagnostic)
        elif diagnostic["diagnostic_scope"] != log_identity["call_id"]:
            _flush_mcp_observation_diagnostics(diagnostic["diagnostic_scope"])
        return result
    finally:
        REQUEST_ORIGIN.reset(origin_token)


mcp._tool_manager.call_tool = _call_tool_with_strict_arguments


_DESTRUCTIVE_TOOLS = {
    "unity_asset_delete", "unity_asset_move", "unity_asset_modify_data",
    "unity_asset_create_folder", "unity_asset_copy",
    "unity_prefab_create", "unity_prefab_instantiate", "unity_prefab_save",
    "unity_material_create", "unity_material_modify", "unity_material_assign",
    "unity_menu_execute",
    "unity_script_create", "unity_script_update", "unity_script_delete",
    "unity_package_add", "unity_package_remove", "unity_scene_create",
    "unity_scene_save", "unity_scene_unload", "unity_scene_ensure_test",
    "unity_gameobject_create", "unity_gameobject_modify",
    "unity_gameobject_delete", "unity_gameobject_move",
    "unity_gameobject_duplicate", "unity_component_add",
    "unity_component_remove", "unity_component_modify",
    "unity_batch_execute", "unity_mouse_event", "unity_drag_drop",
    "unity_keyboard_event",
}

for _tool_name, _value in list(globals().items()):
    if not callable(_value):
        continue
    if not _tool_name.startswith("unity_"):
        continue
    register_public_tool(
        _tool_name,
        destructive=_tool_name in _DESTRUCTIVE_TOOLS,
        idempotent=_tool_name not in _DESTRUCTIVE_TOOLS,
        play_mode_policy="blocked" if _tool_name in _PLAYMODE_HIDDEN_TOOLS else "allowed",
        feature="core",
    )


# ── Entry point ───────────────────────────────────────────────────────────────


async def main() -> None:
    transport = _resolve_transport()
    unity_pid = _resolve_unity_pid()
    ws_host, ws_port = _resolve_config()

    if transport == "http":
        global _orchestrator, _facade
        http_host, http_port = _resolve_http_config()
        _orchestrator = WsOrchestratorServer(
            host=ws_host,
            port=ws_port,
            mcp_label=_resolve_mcp_label(),
            expected_project_path=str(configured_project_root()),
            tool_inventory=ToolInventoryExporter(mcp._tool_manager.list_tools, REGISTRY.list),
        )
        _facade = McpToolFacade(_orchestrator)
        ws_task = asyncio.create_task(
            _orchestrator.start(), name=f"upilot-ws-{ws_host}:{ws_port}"
        )
        try:
            await _wait_for_ws_listener(_orchestrator)
            logger.info(
                "UPilot MCP server starting  transport=%s  ws=%s:%s  http=%s:%s  path=%s",
                transport,
                ws_host,
                ws_port,
                http_host,
                http_port,
                "/mcp",
            )
            await _run_http_server(http_host, http_port, ws_task, unity_pid=unity_pid)
        finally:
            if _http_server is not None:
                _http_server.should_exit = True
        return

    logger.info(
        "UPilot MCP server started  transport=%s  ws=%s:%s",
        transport,
        ws_host,
        ws_port,
    )
    await mcp.run_stdio_async()


if __name__ == "__main__":
    from .mcp_main import _setup_logging
    _setup_logging()
    asyncio.run(main())
