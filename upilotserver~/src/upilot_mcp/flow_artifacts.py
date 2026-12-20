"""Versioned immutable report ranges. A growing file is never a Case identity."""
from __future__ import annotations

import hashlib
import json
import logging
import os
from pathlib import Path

RECORD_FIELDS = ("referenceVersion", "offset", "recordId", "recordType", "suiteRunId", "runId", "executionCommit")
MAX_RECORD_BYTES = 64 * 1024 * 1024


def _open_report(path: Path):
    # These two names can be atomically renamed while a reader holds the original bytes.
    if os.name != "nt" or path.name not in ("report.pending", ".summary-publishing.json"):
        return path.open("rb")
    import _winapi
    import msvcrt
    share_read_write_delete = 1 | 2 | 4
    handle = _winapi.CreateFile(str(path), _winapi.GENERIC_READ, share_read_write_delete, 0, _winapi.OPEN_EXISTING, 0, 0)
    try:
        fd = msvcrt.open_osfhandle(handle, os.O_RDONLY | os.O_BINARY)
    except OSError:
        _winapi.CloseHandle(handle)
        raise
    return os.fdopen(fd, "rb")


def published_record_path(path: Path, reference: dict) -> Path:
    """Resolve only a batch's original Suite stream, through its declared publication index."""
    if path.name != "report.pending" or path.exists():
        return path
    if path.parent.name != reference.get("suiteRunId") or path.parent.parent.name != "execution":
        raise ValueError("FLOW_REPORT_ROUTE_IDENTITY")
    root = path.parents[2].resolve()
    # Publication moves this index in one direction. Open first so a concurrent rename cannot leave a gap.
    for name in (".summary-publishing.json", "summary.json"):
        index = root / name
        if index.resolve().parent != root:
            raise ValueError("FLOW_REPORT_ROUTE_INVALID")
        try:
            stream = _open_report(index)
        except FileNotFoundError:
            continue
        with stream:
            if os.fstat(stream.fileno()).st_size > MAX_RECORD_BYTES:
                raise ValueError("FLOW_REPORT_ROUTE_INVALID")
            doc = json.load(stream)
        rows = [row for row in doc["items"] if row.get("suiteRunId") == reference["suiteRunId"]]
        file = rows[0].get("reportFile") if len(rows) == 1 else None
        if (not isinstance(file, str) or not file.startswith("report-") or not file.endswith(".jsonl")
                or any(ord(c) < 32 or c in '<>:"/\\|?*' for c in file)):
            raise ValueError("FLOW_REPORT_ROUTE_INVALID")
        target = (root / file).resolve()
        if target.parent != root:
            raise ValueError("FLOW_REPORT_ROUTE_INVALID")
        return target
    return path


def console_range(path: Path, ref: dict, sink=None, *, exported=False) -> tuple[int, int]:
    """Verify the immutable Case slice, even while a later Capture appends to the same file."""
    import base64
    offset, size = ref.get("offset"), ref.get("bytes")
    first, last = ref.get("firstLine"), ref.get("lastLine")
    if (not exported and path.name != "unity.log" or ref.get("referenceVersion") != 2
            or ref.get("artifactKind") != "consoleCapture.range"
            or any(not isinstance(ref.get(key), str) or not ref[key] for key in ("recordId", "runId"))
            or any(type(v) is not int or v < 0 for v in (offset, size, first, last))):
        raise ValueError("FLOW_UNITY_LOG_REFERENCE")
    digest = hashlib.sha256()
    if size == 0:
        if first or last or ref.get("sha256") != digest.hexdigest() or exported and path.stat().st_size:
            raise ValueError("FLOW_UNITY_LOG_EMPTY")
        return 0, 0
    with _open_report(path) as stream:
        stat = os.fstat(stream.fileno()); start = 0 if exported else offset
        if first == 0 or start + size > stat.st_size or exported and size != stat.st_size:
            raise ValueError("FLOW_UNITY_LOG_LENGTH")
        stream.seek(start); available = size; seen = 0; line = first - 1; cr = False
        def consume(data):
            nonlocal available, line, cr
            if not data or len(data) > available: raise ValueError("FLOW_UNITY_LOG_FRAME")
            available -= len(data); digest.update(data)
            if sink is not None: sink.write(data)
            line += data.count(b"\n") + data.count(b"\r") - data.count(b"\r\n") - int(cr and data.startswith(b"\n")); cr = data.endswith(b"\r")
            return data
        def header():
            data = consume(stream.readline(min(4096, available)))
            if not data.endswith(b"\n"): raise ValueError("FLOW_UNITY_LOG_HEADER")
            return data[:-1]
        if header() != b"@capture/1 " + ref["recordId"].encode() + b" " + base64.b64encode(ref["runId"].encode()):
            raise ValueError("FLOW_UNITY_LOG_IDENTITY")
        if available:
            # The offline verifier has its own log sink. Never inject its warning into Unity or a Case.
            whole = start == 0 and size == stat.st_size
            target = "已导出的 Capture 副本" if exported else "整份 unity.log" if whole else "本 Capture 的完整日志段（非整份 unity.log）"
            logging.getLogger(__name__).warning("[UPilot][Flow][CaptureRead] 正在读取%s。stage=exportVerify scope=%s reason=independentAudit run=%s session=%s offset=%d plannedBytes=%d fileBytes=%d。独立取证无需调整用例。",
                                                target, "export" if exported else "file" if whole else "capture", ref["runId"], ref["recordId"], start, size, stat.st_size)
        while available:
            h = header().split(b" ")
            if len(h) != 8 or not h[0].startswith(b"@") or int(h[1]) != seen or h[4] not in (b"0",b"1"):
                raise ValueError("FLOW_UNITY_LOG_SEQUENCE")
            seen += 1
            for field in h[5:7]:
                n = int(field)
                if not 0 <= n < available: raise ValueError("FLOW_UNITY_LOG_LENGTH")
                while n:
                    block=consume(stream.read(min(n, 65536))); n -= len(block)
                if consume(stream.read(1)) != b"\n": raise ValueError("FLOW_UNITY_LOG_FRAME")
        if not seen or last != line or ref.get("sha256") != digest.hexdigest(): raise ValueError("FLOW_UNITY_LOG_INTEGRITY")
        return seen, stat.st_mtime_ns // 1_000_000


def read_record(path: Path, reference: dict) -> bytes:
    return read_record_snapshot(path, reference)[0]


def read_record_snapshot(path: Path, reference: dict) -> tuple[bytes, int]:
    offset, size = reference.get("offset"), reference.get("bytes")
    if (reference.get("referenceVersion") != 1 or type(offset) is not int or offset < 0
            or type(size) is not int or not 0 < size <= MAX_RECORD_BYTES):
        raise ValueError("FLOW_REPORT_RECORD_REFERENCE_INVALID")
    try:
        stream = _open_report(path)
    except FileNotFoundError:
        if path.name != "report.pending":
            raise
        stream = _open_report(published_record_path(path, reference))
    with stream:
        stream.seek(offset)
        content = stream.read(size)
        modified_at = os.fstat(stream.fileno()).st_mtime_ns // 1_000_000
    if len(content) != size or hashlib.sha256(content).hexdigest() != reference.get("sha256"):
        raise ValueError("FLOW_REPORT_RECORD_HASH_MISMATCH")
    decode_record(content, reference)
    return content, modified_at


def decode_record(content: bytes, reference: dict):
    record = json.loads(content)
    if (not isinstance(record, dict) or record.get("recordVersion") != 1
            or any(record.get(key) != reference.get(key) for key in RECORD_FIELDS[2:])):
        raise ValueError("FLOW_REPORT_RECORD_IDENTITY_MISMATCH")
    return record["value"]


def exported_value(item: dict, path: Path):
    content = path.read_bytes()
    return decode_record(content, item) if item.get("referenceVersion") == 1 else json.loads(content)
