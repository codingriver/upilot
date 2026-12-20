import base64
import hashlib
from pathlib import Path

import pytest

from upilot_mcp.flow_artifacts import console_range
from upilot_mcp.flow_ci import _same_export_source, export_artifacts
from upilot_mcp.domain.task_service import _read_stable_artifact


def _case(owner, session, offset, line):
    msg, stack = '中文\r\n@Error 0\n🌕'.encode(), b'stack\r'
    data = (b'@capture/1 ' + session.encode() + b' ' + base64.b64encode(owner.encode()) + b'\n'
            + f'@Error 0 123 3 1 {len(msg)} {len(stack)} \n'.encode() + msg + b'\n' + stack + b'\n')
    lines = data.count(b'\n') + data.count(b'\r') - data.count(b'\r\n')
    return data, dict(kind='file', artifactKind='consoleCapture.range', referenceVersion=2, recordId=session, runId=owner,
                      path='unity.log', offset=offset, bytes=len(data), sha256=hashlib.sha256(data).hexdigest(), firstLine=line, lastLine=line+lines-1)


def test_capture_read_warning_describes_the_open_file_and_empty_is_silent(tmp_path, caplog):
    data, ref = _case('case1', 'first', 0, 1)
    tail, ref2 = _case('case2', 'next', len(data), ref['lastLine'] + 1)
    path = tmp_path / 'unity.log'
    path.write_bytes(data)
    console_range(path, ref)
    with pytest.raises(ValueError, match="FLOW_UNITY_LOG_IDENTITY"):
        console_range(path, dict(ref, recordId='wrong'))  # rejected at the header, no body pass
    path.write_bytes(data + tail)
    console_range(path, ref2)
    console_range(path, dict(ref, bytes=0, firstLine=0, lastLine=0, sha256=hashlib.sha256(b'').hexdigest()))
    notices = [r.getMessage() for r in caplog.records if r.levelname == 'WARNING' and '[CaptureRead]' in r.getMessage()]
    assert len(notices) == 2
    assert 'scope=file ' in notices[0] and f'offset=0 plannedBytes={len(data)} ' in notices[0]
    assert 'scope=capture ' in notices[1] and f'offset={len(data)} plannedBytes={len(tail)} ' in notices[1]


def test_two_growing_ranges_export_without_cross_case_bytes(tmp_path):
    a, one = _case('case#1','session1',0,1); b, two = _case('case#2','session2',len(a),one['lastLine']+1)
    src=tmp_path/'unity.log'; src.write_bytes(a+b)
    assert _read_stable_artifact(src,one)[0]['sha256'] == one['sha256']
    exported=export_artifacts({'A':one,'B':two},tmp_path,tmp_path/'export')
    assert [Path(i['path']).read_bytes() for i in exported.values()] == [a,b]
    for ref in exported.values(): assert console_range(Path(ref['path']),ref,exported=True)[0] == 1
    src.write_bytes(a+b[:-1]); assert console_range(src,one)[0] == 1
    with pytest.raises(ValueError): console_range(src,two)


@pytest.mark.parametrize('field,value',[('recordId','wrong'),('runId','wrong'),('firstLine',2),('sha256','0'*64),('offset',1)])
def test_range_integrity(tmp_path,field,value):
    raw,r=_case('owner','session',0,1); p=tmp_path/'unity.log'; p.write_bytes(raw); r[field]=value
    with pytest.raises(ValueError): console_range(p,r)


def test_declared_range_uses_the_source_filesystems_case_rules():
    path = "Logs/UPilot/Flow-test/unity.log"
    assert _same_export_source({"sourceRelativePath":path.lower(), "sourcePathComparison":"windows"},path)
    assert not _same_export_source({"sourceRelativePath":path.lower(), "sourcePathComparison":"ordinal"},path)


def test_sealed_empty_needs_no_file(tmp_path):
    _, r=_case('o','s',0,1); r.update(bytes=0,firstLine=0,lastLine=0,sha256=hashlib.sha256(b'').hexdigest())
    assert console_range(tmp_path/'unity.log',r) == (0,0)
    r['lastLine']=1
    with pytest.raises(ValueError): console_range(tmp_path/'unity.log',r)


def test_cost_report_verifies_only_its_declared_slice(tmp_path, monkeypatch):
    import runpy
    verify = runpy.run_path(str(Path(__file__).resolve().parents[2] / "scripts" / "flow_execution_cost_report.py"))["verify_artifact"]
    first, a = _case("one", "first", 0, 1)
    second, b = _case("two", "second", len(first), a["lastLine"] + 1)
    src = tmp_path / "unity.log"
    src.write_bytes(b"X" * len(first) + second + b"unrelated later Case")
    monkeypatch.setattr(Path, "read_bytes", lambda p: pytest.fail("whole-file read"))
    verify(src, b)
    with pytest.raises(ValueError):
        verify(src, {**b, "sha256": "0" * 64})
    for version in (None, 1, 99):
        with pytest.raises(ValueError, match="Invalid capture range reference"):
            verify(src, {**b, "referenceVersion": version})
    verify(tmp_path / "absent" / "unity.log", {**a, "bytes": 0, "firstLine": 0, "lastLine": 0,
                                              "sha256": hashlib.sha256(b"").hexdigest()})


def test_cost_shape_uses_frozen_plan_and_original_slim_occurrence():
    import runpy
    report = runpy.run_path(str(Path(__file__).resolve().parents[2] / "scripts" / "flow_execution_cost_report.py"))
    action = {"kind": "Action", "nodeId": "n", "stepId": "probe", "arguments": {"op": "eq"}}
    actions = report["plan_actions"]({"caseDefinitions": [{"caseId": "c", "normal": {"children": [action]}, "finally": {"children": []}}]})
    case = {"caseId": "c", "rowId": "r"}; item = {"id": "i", "nodeId": "n", "stepId": "probe", "phaseId": "Normal"}
    shape = report["action_shape"]
    assert shape(actions, case, item, {"inputs": {}})[-2:] == [{"op": "eq"}, {}]
    with pytest.raises(KeyError):
        shape(actions, case, item, {})
    with pytest.raises(ValueError, match="mismatch"):
        shape(actions, case, {**item, "boundInputsJson": "{}"}, {"inputs": {"actual": True}})
