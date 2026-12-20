import pytest
from upilot_mcp.flow_ci import _ClientTiming


def test_client_timing_exception_snapshot_and_new_segment(monkeypatch):
    values = iter([0, 1, 1.25, 2, 2.5, 3, 4, 5])
    monkeypatch.setattr("upilot_mcp.flow_ci.time.perf_counter", lambda: next(values))
    timing = _ClientTiming()
    with timing.measure("rpc"):
        pass
    with pytest.raises(ValueError):
        with timing.measure("rpc"):
            raise ValueError("controlled")
    frozen = timing.snapshot()
    assert frozen["samples"]["rpc"] == {"count": 2, "totalMs": 750, "maxMs": 500}
    timing.samples["rpc"]["count"] = 100
    assert frozen["samples"]["rpc"]["count"] == 2
    resumed = _ClientTiming()
    assert resumed.snapshot()["samples"] == {}
