#!/usr/bin/env python3
"""Verify and stage the release metadata for the Python service shipped in UPM."""

from __future__ import annotations

import argparse
import hashlib
import json
import re
from pathlib import Path

from sync_release_version import sync_release_version


def requirements_body(path: Path) -> list[str]:
    return [
        line.rstrip() for line in path.read_text(encoding="utf-8").splitlines()
        if line.strip() and not line.lstrip().startswith("#")
    ]


def stage_release(repo: Path, version: str, commit: str) -> Path:
    if not re.fullmatch(r"\d+\.\d+\.\d+", version) or not re.fullmatch(r"[0-9a-f]{40}", commit):
        raise ValueError("A stable tag version and full Git commit are required")
    sync_release_version(repo, version, check=True)
    server = repo / "upilotserver~"
    editor_protocol = repo / "Editor" / "Core" / "UPilotMcpUpdateService.cs"
    server_protocol = server / "src/upilot_mcp/mcp_tools/status_tools.py"
    if not re.search(r"\bProtocolVersion\s*=\s*2\s*;", editor_protocol.read_text(encoding="utf-8-sig")) or not re.search(
        r"(?m)^UPILOT_UPDATE_PROTOCOL_VERSION\s*=\s*2\s*$", server_protocol.read_text(encoding="utf-8")
    ):
        raise ValueError("The source release requires update protocol 2 on both endpoints.")
    deploy = server / "deploy"
    lock = deploy / "requirements-runtime.lock"
    if requirements_body(lock) != requirements_body(deploy / "requirements-runtime.candidate"):
        raise ValueError("The shipped runtime lock differs from the locked uv export.")
    if not requirements_body(lock):
        raise ValueError("Empty runtime dependency lock")
    for existing in ("run_upilot_mcp.py", "src/upilot_mcp/mcp_main.py"):
        if not (server / existing).is_file():
            raise FileNotFoundError(existing)
    payload = lock.read_bytes()
    directory = server / "dist"
    directory.mkdir(exist_ok=True)
    filename = "requirements-runtime.lock"
    (directory / filename).write_bytes(payload)
    manifest = {
        "upmVersion": version,
        "serverVersion": version,
        "protocolVersion": "1",
        "channel": "release",
        "commitSha": commit,
        "upilotUpdateProtocolVersion": 2,
        "minCompatibleUpm": version,
        "minCompatibleServer": version,
        "pythonRequirementsSha256": hashlib.sha256(payload).hexdigest(),
        "pythonRequirementsBytes": len(payload),
        "downloads": [],
    }
    result = directory / "manifest.json"
    result.write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    return result


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--version", required=True)
    parser.add_argument("--commit", required=True)
    arguments = parser.parse_args()
    print(stage_release(Path(__file__).resolve().parents[2], arguments.version, arguments.commit))

