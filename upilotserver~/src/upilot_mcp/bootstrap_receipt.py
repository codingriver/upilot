"""The last committed Bridge handshake. Only a fresh handshake can admit work."""
from __future__ import annotations

import json
import os
from pathlib import Path

from .output_paths import SERVER_BOOTSTRAP


def load_bootstrap(project: Path) -> dict | None:
    path = project / SERVER_BOOTSTRAP
    if path.resolve() != path:
        raise ValueError(f"Unsafe bootstrap path: {path}")
    if not path.exists():
        return None
    document = json.loads(path.read_bytes())
    if (not isinstance(document, dict) or document.get("schemaVersion") != 1
            or document.get("projectPath") != str(project)):
        raise ValueError("Bootstrap record identity mismatch")
    state = document.get("state")
    if not isinstance(state, dict) or not all(state.get(k) for k in ("sessionId", "producerEpoch", "snapshotId", "sequence")):
        raise ValueError("Incomplete bootstrap snapshot")
    return state


def save_bootstrap(project: Path, identity: dict, state: dict) -> None:
    path = project / SERVER_BOOTSTRAP
    stage = path.with_suffix(".json.tmp")
    if path.resolve() != path or stage.resolve() != stage:
        raise ValueError(f"Unsafe bootstrap path: {path}")
    document = {**identity, "schemaVersion": 1, "projectPath": str(project), "state": state}
    data = json.dumps(document, ensure_ascii=False, separators=(",", ":"), allow_nan=False).encode("utf-8")
    path.parent.mkdir(parents=True, exist_ok=True)
    with stage.open("wb") as stream:
        stream.write(data)
        stream.flush()
        os.fsync(stream.fileno())
    os.replace(stage, path)
