import os
import subprocess
import sys

import pytest

from upilot_mcp.process_identity import classify_unity_process, process_creation_time


@pytest.mark.skipif(sys.platform != "darwin", reason="native Darwin process evidence")
def test_observe_real_process_argv_and_creation(tmp_path):
    from upilot_mcp.darwin_process import process_row

    child = subprocess.Popen([sys.executable, "-c", "import sys; sys.stdin.read()", "space 空", "", "-projectPath",
                              str(tmp_path)], stdin=subprocess.PIPE, env={**os.environ, "FIXTURE_SECRET": "not-an-argument"})
    try:
        row = process_row(child.pid)
        assert row["Arguments"][3:] == ["space 空", "", "-projectPath", str(tmp_path)]
        assert row["ProcessCreatedAt"] == process_creation_time(child.pid) > 116444736000000000
        assert row["ProcessCreatedAt"] % 10 == 0
        assert os.path.samefile(row["ExecutablePath"], sys.executable)
        assert not classify_unity_process(row, tmp_path)["executableVerified"]
        editor = {**row, "ExecutablePath": "/Applications/Unity.app/Contents/MacOS/Unity"}
        assert classify_unity_process(editor, tmp_path)["eligibleMainEditor"]
        assert not classify_unity_process({**editor, "Arguments": row["Arguments"] + ["-batchmode"]},
                                          tmp_path)["eligibleMainEditor"]
    finally:
        child.stdin.close()
        child.wait(timeout=5)
    assert process_creation_time(child.pid) == 0


@pytest.mark.skipif(sys.platform != "darwin", reason="native Darwin process evidence")
def test_identity_change_during_argv_read_is_unknown(monkeypatch):
    from upilot_mcp import darwin_process
    identity = darwin_process.creation_time(os.getpid())
    identities = iter([identity, identity + 10])
    monkeypatch.setattr(darwin_process, "creation_time", lambda _: next(identities))
    with pytest.raises(OSError, match="identity changed"):
        darwin_process.process_row(os.getpid())
