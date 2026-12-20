from __future__ import annotations

import copy
import json
import os
from pathlib import Path
import subprocess
import sys

import pytest

import upilot_mcp.config as config


@pytest.mark.parametrize("inline", [False])
def test_explicit_project_path_controls_first_config_state_and_output_root(tmp_path, inline):
    project = tmp_path / "current project"
    other = tmp_path / "other"
    for root, port in ((project, 9022), (other, 9033)):
        (root / ".upilot").mkdir(parents=True)
        (root / ".upilot" / "config.json").write_text(json.dumps({"mcp": {"httpPort": port}}), encoding="utf-8")
    environment = dict(os.environ, UPILOT_CONFIG=str(other / ".upilot" / "config.json"),
                       PYTHONPATH=str(Path(config.__file__).resolve().parent.parent))
    environment.pop("UPILOT_HTTP_PORT", None)
    code = "\n".join([
        "import json",
        "from upilot_mcp.config import CONFIG, configured_project_root",
        "from upilot_mcp.state_store import StateStore",
        "from upilot_mcp.output_paths import output_path, SERVER_LOG",
        "root = configured_project_root()",
        "state = StateStore(); state.configure_project(str(root))",
        "print(json.dumps(dict(root=str(root), port=CONFIG.http_port, stateProject=state.project_path, log=str(output_path(root, SERVER_LOG)))))",
    ])
    arguments = ["--project-path=" + str(project)] if inline else ["--project-path", str(project)]
    result = subprocess.run([sys.executable, "-c", code, *arguments], cwd=other, env=environment,
                            capture_output=True, text=True, check=True, timeout=20)
    actual = json.loads(result.stdout)
    assert actual == dict(root=str(project.resolve()), port=9022,
        stateProject=str(project.resolve()),
        log=str(project / "Logs" / "UPilot" / "mcp-server.log"))
    assert not (project / "Library/UPilot").exists()
    assert not (other / ".upilot/temp").exists()
