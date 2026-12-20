from __future__ import annotations

import json
import os
import urllib.request
from pathlib import Path
from typing import Any


def _canonical_path(value: str | os.PathLike[str]) -> str:
    return os.path.normcase(os.path.realpath(os.fspath(value)))


def _load_project_endpoint(project_root: Path, explicit_http_port: int | None) -> tuple[str, int]:
    host = "127.0.0.1"
    port = explicit_http_port or 0
    config_path = project_root / ".upilot" / "config.json"
    if config_path.is_file():
        try:
            config = json.loads(config_path.read_text(encoding="utf-8-sig"))
            mcp = config.get("mcp") if isinstance(config, dict) else {}
            if isinstance(mcp, dict):
                host = str(mcp.get("httpHost") or host)
                if not port:
                    port = int(mcp.get("httpPort") or 0)
        except (OSError, ValueError, TypeError):
            pass
    return host, port or 8011


def _parse_sse_json(raw: bytes) -> dict[str, Any]:
    text = raw.decode("utf-8").replace("\r", "")
    for block in text.split("\n\n"):
        payload = "\n".join(
            line[6:] for line in block.splitlines() if line.startswith("data: ")
        )
        if payload:
            return json.loads(payload)
    raise ValueError("MCP response did not contain an SSE data event.")


def _call_tool(
    mcp_url: str,
    request_id: int,
    name: str,
    arguments: dict[str, Any],
    timeout_s: float,
) -> dict[str, Any]:
    body = json.dumps(
        {
            "jsonrpc": "2.0",
            "id": request_id,
            "method": "tools/call",
            "params": {"name": name, "arguments": arguments},
        },
        separators=(",", ":"),
    ).encode("utf-8")
    request = urllib.request.Request(
        mcp_url,
        data=body,
        method="POST",
        headers={
            "Accept": "application/json, text/event-stream",
            "Content-Type": "application/json",
        },
    )
    with urllib.request.urlopen(request, timeout=timeout_s) as response:
        envelope = _parse_sse_json(response.read())
    if not isinstance(envelope, dict):
        return {
            "ok": False,
            "code": "MCP_RESPONSE_INVALID",
            "error": "MCP response was not a JSON object.",
            "executionStatus": "unknown",
        }

    rpc_error = envelope.get("error")
    if isinstance(rpc_error, dict):
        return {
            "ok": False,
            "code": "MCP_JSONRPC_ERROR",
            "error": str(rpc_error.get("message") or "MCP returned a JSON-RPC error."),
            "mcpError": rpc_error,
            "executionStatus": "unknown",
        }

    result = envelope.get("result")
    if not isinstance(result, dict):
        return {
            "ok": False,
            "code": "MCP_RESULT_MISSING",
            "error": "MCP response did not contain a result object.",
            "executionStatus": "unknown",
        }

    structured = result.get("structuredContent")
    if isinstance(structured, dict):
        return structured

    content = result.get("content")
    text_content = []
    if isinstance(content, list):
        text_content = [
            str(item.get("text"))
            for item in content
            if isinstance(item, dict) and item.get("type") == "text" and item.get("text") is not None
        ]
    return {
        "ok": False,
        "code": "MCP_TOOL_ERROR" if result.get("isError") is True else "MCP_STRUCTURED_CONTENT_MISSING",
        "error": "\n".join(text_content) or "MCP tool response did not contain structuredContent.",
        "isError": result.get("isError"),
        "content": content if isinstance(content, list) else [],
        "executionStatus": "unknown",
    }


def _compile_preflight(project_root: Path, mcp_url: str, timeout_s: float) -> dict[str, Any]:
    """Read-only admission; never switch Editor mode, sync, compile or restart."""
    result: dict[str, Any] = {"ok": False, "attachedToExistingEditor": False, "mcpUnavailable": False}
    try:
        status = _call_tool(mcp_url, 1, "unity_mcp_status", {"forceFresh": True}, min(timeout_s, 30.0))
    except (OSError, ValueError) as ex:
        result.update(
            code="MCP_UNAVAILABLE",
            error=str(ex),
            mcpUnavailable=True,
            nextAction=(
                "Start or recover the Managed MCP Server for this already-open project, then rerun the compile driver. "
                "Do not launch a second Unity instance."
            ),
        )
        return result

    if not isinstance(status, dict) or status.get("ok") is not True or not isinstance(status.get("data"), dict):
        result.update(code="COMPILE_DRIVER_FAILED", error=status,
                      nextAction="Inspect the official MCP status response before requesting a compile.")
        return result
    status_data = status["data"]
    paths = status_data.get("paths")
    status_project = paths.get("unityProjectAbsolute") if isinstance(paths, dict) else None
    if not isinstance(status_project, str) or not os.path.isabs(status_project) or _canonical_path(status_project) != _canonical_path(project_root):
        result.update(
            code="PROJECT_MISMATCH",
            error=f"MCP status project '{status_project}' does not match '{project_root}'.",
            nextAction="Use the target project's configured HTTP port; never compile through another project's MCP endpoint.",
        )
        return result
    result["unityConnected"] = status_data.get("connected") is True
    if not result["unityConnected"]:
        result.update(
            code="UNITY_NOT_CONNECTED",
            error="The project MCP Server is reachable but its Unity Bridge is not connected.",
            nextAction="Recover the existing project's Unity Bridge connection, then rerun the compile driver.",
        )
        return result
    if status_data.get("serverReady") is not True:
        result.update(code="SERVER_NOT_READY", error="The official MCP status has not verified service readiness.",
                      nextAction="Wait for the existing service's authenticated bootstrap to complete, then check status.")
        return result
    session = status_data.get("session")
    if (
        not isinstance(session, dict)
        or session.get("identityVerified") is not True
        or not isinstance(session.get("sessionId"), str) or not session["sessionId"]
        or type(session.get("processId")) is not int or session["processId"] <= 0
        or type(session.get("processCreatedAt")) is not int or session["processCreatedAt"] <= 0
    ):
        result.update(code="EDITOR_IDENTITY_UNVERIFIED", error="MCP status lacks a verified current Unity session identity.",
                      nextAction="Inspect the official MCP session identity before requesting a compile.")
        return result
    session_project = session.get("projectPath")
    if not isinstance(session_project, str) or not os.path.isabs(session_project) or _canonical_path(session_project) != _canonical_path(project_root):
        result.update(code="PROJECT_MISMATCH", error="The authenticated Unity session does not match the requested project.",
                      nextAction="Use the exact target project's MCP endpoint.")
        return result
    runtime = status_data.get("runtimeIdentity")
    server = runtime.get("mcpServer") if isinstance(runtime, dict) else None
    result.update(
        serverPid=server.get("processId", 0) if isinstance(server, dict) else 0,
        unityPid=session["processId"],
        unityVersion=str(session.get("unityVersion") or ""),
    )
    try:
        ready = _call_tool(
            mcp_url, 2, "unity_ensure_ready",
            {"timeoutS": min(timeout_s, 30.0), "requiredEditorMode": "edit", "editorModeControl": "observe"},
            min(timeout_s, 30.0),
        )
    except (OSError, ValueError) as ex:
        result.update(code="COMPILE_DRIVER_FAILED", error=str(ex),
                      nextAction="Inspect the official Unity readiness observation before requesting a compile.")
        return result
    checks = ready.get("data") if isinstance(ready, dict) else None
    execution = checks.get("executionState") if isinstance(checks, dict) else None
    if (
        not isinstance(ready, dict) or ready.get("ok") is not True
        or not isinstance(checks, dict) or not isinstance(execution, dict)
        or checks.get("ready") is not True or checks.get("connected") is not True
        or checks.get("contextAuthoritative") is not True or checks.get("contextStale") is not False
        or checks.get("blocked") is not False or checks.get("inEditMode") is not True
        or execution.get("ready") is not True or execution.get("authoritative") is not True
        or execution.get("isStale") is not False or execution.get("blocked") is not False
        or execution.get("playModeState") != "edit"
    ):
        result.update(code="EDITOR_NOT_READY", error=ready,
                      nextAction=(checks.get("nextAction") if isinstance(checks, dict) else None)
                      or "Wait for fresh authoritative EditMode readiness; the CLI does not switch Editor mode.")
        return result
    if (execution.get("sessionId") != session["sessionId"]
            or type(execution.get("processId")) is not int or execution["processId"] != session["processId"]):
        result.update(code="EDITOR_IDENTITY_CHANGED", error="The Unity readiness snapshot does not belong to the verified MCP session.",
                      nextAction="Observe the current project/session identity before making a new compile request.")
        return result
    result.update(ok=True, attachedToExistingEditor=True)
    return result


def run_compile_driver(
    project_path: str,
    *,
    http_port: int | None = None,
    timeout_s: float = 600.0,
) -> dict[str, Any]:
    project_root = Path(project_path).expanduser().resolve()
    result: dict[str, Any] = {
        "ok": False,
        "projectPath": str(project_root),
        "attachedToExistingEditor": False,
        "startedSecondUnityInstance": False,
        "mcpUnavailable": False,
        "verificationBoundary": "Unity compile was not performed.",
    }
    if not (project_root / "Assets").is_dir() or not (project_root / "ProjectSettings" / "ProjectVersion.txt").is_file():
        result.update(
            code="INVALID_UNITY_PROJECT",
            error="projectPath is not a Unity project.",
            nextAction="Pass the Unity project root containing Assets and ProjectSettings/ProjectVersion.txt.",
        )
        return result

    host, port = _load_project_endpoint(project_root, http_port)
    mcp_url = f"http://{host}:{port}/mcp"
    # Retain the existing output field as endpoint metadata; Health is never queried for admission.
    result.update(httpPort=port, healthUrl=f"http://{host}:{port}/health", mcpUrl=mcp_url)
    preflight = _compile_preflight(project_root, mcp_url, timeout_s)
    result.update({key: value for key, value in preflight.items() if key != "ok"})
    if preflight["ok"] is not True:
        return result
    try:
        result["verificationBoundary"] = "Unity sync/compile dispatch was attempted; completion is unverified."
        sync = _call_tool(
            mcp_url,
            3,
            "unity_sync_after_disk_write",
            {"delayS": 0.0, "triggerCompile": True},
            min(timeout_s, 240.0),
        )
        if not sync.get("ok"):
            result.update(
                code="SYNC_FAILED",
                error=sync.get("error"),
                nextAction=(sync.get("context") or {}).get("nextAction") or "Inspect the original sync result before requesting another compile.",
            )
            return result

        compiled = _call_tool(
            mcp_url,
            4,
            "unity_safe_compile_and_wait",
            {"timeoutS": timeout_s, "pollIntervalS": 1.0},
            timeout_s + 60.0,
        )
        compile_data = compiled.get("data") or {}
        result.update(
            compileRequestId=compile_data.get("compileRequestId") or "",
            compileStatus=compile_data.get("status") or "",
            compilePhase=compile_data.get("phase") or "",
            errorCount=int(compile_data.get("errorCount") or 0),
            warningCount=int(compile_data.get("warningCount") or 0),
            reconnectedAfterReload=bool(compile_data.get("reconnectedAfterReload")),
            sessionChangedDuringCompile=bool(compile_data.get("sessionChangedDuringCompile")),
        )
        if not compiled.get("ok") or result["compileStatus"] != "success" or result["errorCount"] != 0:
            result.update(
                code="COMPILE_FAILED",
                error=compiled.get("error") or compile_data.get("errors") or "Unity compile failed.",
                nextAction=(compiled.get("context") or {}).get("nextAction") or "Read unity_compile_errors and fix the reported errors.",
                verificationBoundary="Unity compile ran but did not pass.",
            )
            return result

        result.update(
            ok=True,
            code="OK",
            nextAction="",
            verificationBoundary="Existing Unity Editor attached; real Unity compile completed and errors were verified.",
        )
        return result
    except (OSError, ValueError, RuntimeError) as ex:
        result.update(
            code="COMPILE_DRIVER_FAILED",
            error=str(ex),
            nextAction="Inspect the original sync/compile outcome through MCP status; do not replay an uncertain dispatch or launch another Unity instance.",
        )
        return result
