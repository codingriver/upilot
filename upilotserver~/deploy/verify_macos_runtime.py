#!/usr/bin/env python3
"""Verify the final Mac archive on Darwin, using only this run's isolated children.

The Bridge peer is simulated. This is neither Unity acceptance nor verification of
the future C# installer or Manager stop implementation. No installed service is used.
"""
from __future__ import annotations

import argparse
import asyncio
import ctypes
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import platform
import posixpath
import queue
import re
import shutil
import signal
import socket
import subprocess
import sys
import tempfile
import threading
import time
import traceback
import urllib.error
import urllib.request
import uuid


ROOT = Path(__file__).resolve().parents[2]
TOTAL_SECONDS = 300.0
CLEANUP_SECONDS = 20.0


class Deadline:
    """One fixed budget, with a reserved cleanup tail; individual calls cannot renew it."""

    def __init__(self, seconds=TOTAL_SECONDS, *, reserve=CLEANUP_SECONDS, clock=time.monotonic):
        if seconds <= reserve or reserve < 0:
            raise ValueError("The total budget must exceed the cleanup reserve")
        self.clock, self.started, self.reserve = clock, clock(), reserve
        self.ends = self.started + seconds

    def remaining(self, cap=None, *, cleanup=False):
        value = self.ends - self.clock() - (0 if cleanup else self.reserve)
        if value <= 0:
            raise TimeoutError("The original Mac runtime verification deadline elapsed")
        return min(value, cap) if cap is not None else value


def load_module(name, path):
    spec = importlib.util.spec_from_file_location(name, path)
    module = importlib.util.module_from_spec(spec)
    assert spec.loader
    spec.loader.exec_module(module)
    return module


def digest(path):
    value = hashlib.sha256()
    with Path(path).open("rb") as stream:
        for block in iter(lambda: stream.read(1024 * 1024), b""):
            value.update(block)
    return value.hexdigest()


def validate_asset_identity(archive, manifest_path, architecture, commit, metadata):
    """Bind the tested bytes to the requested source and one exact manifest target."""
    manifest = json.loads(Path(manifest_path).read_text(encoding="utf-8"))
    if not re.fullmatch(r"[0-9a-f]{40}", commit):
        raise ValueError("Expected commit must be a full lowercase Git SHA")
    if metadata.get("platform") != "macos" or metadata.get("architecture") != architecture:
        raise ValueError("Bundle platform/architecture differs from the requested target")
    for key in ("serverVersion", "upmVersion", "channel", "commitSha", "protocolVersion"):
        if not metadata.get(key) or manifest.get(key) != metadata[key]:
            raise ValueError(f"Manifest and bundle {key} differ or are missing")
    for key, expected in (("signing", "ad-hoc"), ("notarized", False), ("candidate", True)):
        if (type(metadata.get(key)) is not type(expected) or type(manifest.get(key)) is not type(expected)
                or metadata[key] != expected or manifest[key] != expected):
            raise ValueError(f"P0/P1 candidate {key} declaration differs from the supported verification mode")
    if metadata["commitSha"] != commit or metadata["serverVersion"] != metadata["upmVersion"]:
        raise ValueError("Bundle commit/version differs from the requested release identity")
    downloads = manifest.get("downloads")
    if not isinstance(downloads, list):
        raise ValueError("Manifest downloads must be an array")
    entries = [item for item in downloads if isinstance(item, dict)
               and item.get("platform") == "macos" and item.get("architecture") == architecture]
    if len(entries) != 1:
        raise ValueError("Manifest must contain exactly one matching Mac target")
    entry = entries[0]
    actual_hash = digest(archive)
    if (entry.get("fileName") != archive.name or entry.get("format") != "zip-directory-v1"
            or entry.get("sizeBytes") != archive.stat().st_size or entry.get("sha256") != actual_hash
            or entry.get("minOsVersion") != metadata.get("minOsVersion")):
        raise ValueError("Manifest filename/format/size/hash/minimum OS does not match the archive")
    checksum = archive.with_name(archive.name + ".sha256").read_text(encoding="utf-8")
    if checksum != f"{actual_hash}  {archive.name}\n":
        raise ValueError("Archive SHA256 sidecar does not match its final bytes and filename")
    return {"archiveSha256": actual_hash, "sizeBytes": archive.stat().st_size, "download": entry}


def isolated_environment(root):
    excluded = {"VIRTUAL_ENV", "LD_LIBRARY_PATH", "PYTHONHOME", "PYTHONPATH"}
    environment = {key: value for key, value in os.environ.items()
                   if key not in excluded and not key.startswith(("UPILOT_", "PYTHON", "DYLD_", "CONDA_"))}
    home, temporary = root / "home", root / "tmp"
    home.mkdir()
    temporary.mkdir()
    environment.update(HOME=str(home), TMPDIR=str(temporary), PATH="/usr/bin:/bin:/usr/sbin:/sbin",
                       PYINSTALLER_RESET_ENVIRONMENT="1", PYTHONDONTWRITEBYTECODE="1",
                       LANG="en_US.UTF-8", LC_ALL="en_US.UTF-8")
    return environment


def validate_loaded_libraries(stderr, worker, bundle_root):
    """Validate dyld's actual --version startup loads, not unexercised lazy imports.

    Apple dyld Loader::logLoad emits '<UUID> path'; older dyld uses 'loaded: path'.
    Raw stderr is retained by the caller, including non-library diagnostics.
    """
    paths = []
    for line in stderr.splitlines():
        match = re.match(r"^dyld(?:\[\d+\])?:\s*(.*)$", line)
        if not match:
            continue
        message = match.group(1)
        image = re.fullmatch(r"<(?:[0-9A-Fa-f-]+)> (.+)", message)
        if message.startswith("loaded: "):
            value = message[len("loaded: "):]
        elif image:
            value = image.group(1)
        elif message.startswith(("<", "loaded:")):
            raise ValueError("Malformed dyld loaded-library observation")
        else:
            continue
        normalized = posixpath.normpath(value)
        if any(normalized.startswith(prefix + "/") for prefix in ("/System/Library", "/usr/lib")):
            paths.append({"path": value, "scope": "system"})
            continue
        actual = Path(value)
        if not actual.is_absolute():
            raise ValueError("dyld reported a non-absolute image path")
        actual = actual.resolve()
        if not actual.is_relative_to(bundle_root.resolve()) or not actual.is_file():
            raise ValueError("dyld loaded an image outside the verified bundle/system roots: " + value)
        paths.append({"path": value, "resolvedPath": str(actual), "scope": "bundle"})
    bundled = {item["resolvedPath"] for item in paths if item["scope"] == "bundle"}
    if str(worker.resolve()) not in bundled or not any(
            re.fullmatch(r"(?:Python|libpython[0-9.]+\.dylib)", Path(path).name) for path in bundled):
        raise ValueError("dyld evidence must include the actual worker and bundled Python runtime")
    if not any(item["scope"] == "system" for item in paths):
        raise ValueError("dyld evidence did not include system-library loads")
    return {"scope": "version_startup_only", "images": paths, "outsideBundleOrSystem": False,
            "lazyToolDependencies": "not_exercised"}


def free_ports():
    with socket.socket() as first, socket.socket() as second:
        first.bind(("127.0.0.1", 0))
        second.bind(("127.0.0.1", 0))
        return first.getsockname()[1], second.getsockname()[1]


class Children:
    """Only direct Popen children may be signalled, never a PID found by inspection.

    On POSIX, an exited unreaped child retains its PID. Popen owns the wait/reap
    path here; no other thread or signal handler calls waitpid for these children.
    """

    def __init__(self, deadline):
        self.deadline, self.processes = deadline, []

    def start(self, args, **kwargs):
        self.deadline.remaining()
        process = subprocess.Popen(args, **kwargs)
        self.processes.append(process)
        return process

    def command(self, args, *, env=None, cwd=None, timeout=30, expected=0):
        process = self.start(args, env=env, cwd=cwd, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
        stdout, stderr = process.communicate(timeout=self.deadline.remaining(timeout))
        result = {"exitCode": process.returncode, "stdout": stdout.decode("utf-8", "replace"),
                  "stderr": stderr.decode("utf-8", "replace")}
        if expected is not None and process.returncode != expected:
            raise ValueError(f"{Path(str(args[0])).name} exited {process.returncode}: {result['stderr'][-4000:]}")
        return result

    def stop(self, process):
        observation = {"pid": process.pid, "forcedKill": False, "terminationRequested": False}
        try:
            if process.poll() is None:
                self.deadline.remaining(cleanup=True)
                process.terminate()
                observation["terminationRequested"] = True
                try:
                    process.wait(timeout=self.deadline.remaining(5, cleanup=True))
                except subprocess.TimeoutExpired:
                    self.deadline.remaining(cleanup=True)
                    process.kill()
                    observation["forcedKill"] = True
                    process.wait(timeout=self.deadline.remaining(5, cleanup=True))
            observation.update(exited=process.poll() is not None, exitCode=process.returncode)
        except Exception as error:
            observation.update(exited=process.poll() is not None, error=f"{type(error).__name__}: {error}")
        return observation

    def cleanup(self):
        return [self.stop(process) for process in reversed(self.processes)]


class DarwinProcesses:
    """Read-only executable identity, plus lsof's actual TCP listener ownership."""

    def __init__(self, children):
        self.children = children
        self.lib = ctypes.CDLL("/usr/lib/libproc.dylib", use_errno=True)
        self.lib.proc_pidpath.argtypes = [ctypes.c_int, ctypes.c_void_p, ctypes.c_uint32]
        self.lib.proc_pidpath.restype = ctypes.c_int
        self.lib.proc_listallpids.argtypes = [ctypes.c_void_p, ctypes.c_int]
        self.lib.proc_listallpids.restype = ctypes.c_int

    def path(self, pid):
        buffer = ctypes.create_string_buffer(4096)
        size = self.lib.proc_pidpath(pid, buffer, len(buffer))
        return Path(os.fsdecode(buffer.value)).resolve() if size > 0 else None

    def matching(self, executable):
        count = self.lib.proc_listallpids(None, 0)
        if count <= 0:
            raise OSError("proc_listallpids could not obtain the process count")
        pids = (ctypes.c_int * (count + 1024))()
        written = self.lib.proc_listallpids(pids, ctypes.sizeof(pids))
        if written <= 0 or written >= len(pids):
            raise OSError("proc_listallpids returned no or truncated evidence")
        return sorted(pid for pid in pids[:written] if pid > 0 and self.path(pid) == executable.resolve())

    def listeners(self, *, cleanup=False):
        # subprocess.run owns/reaps this short read-only helper; it never targets a service.
        result = subprocess.run(["/usr/sbin/lsof", "-nP", "-iTCP", "-sTCP:LISTEN", "-Fpn"],
                                capture_output=True, timeout=self.children.deadline.remaining(5, cleanup=cleanup))
        if result.returncode not in (0, 1) or result.stderr.strip():
            raise OSError("lsof TCP ownership query failed: " + result.stderr.decode("utf-8", "replace")[-2000:])
        if result.returncode == 1 and result.stdout.strip():
            raise OSError("lsof returned incomplete TCP ownership evidence")
        return parse_lsof_listeners(result.stdout.decode("utf-8", "strict"))


def parse_lsof_listeners(text):
    result, pid = {}, None
    for line in text.splitlines():
        if line.startswith("p"):
            if not line[1:].isdigit() or int(line[1:]) <= 0:
                raise ValueError("Invalid lsof process identity")
            pid = int(line[1:])
        elif line.startswith("n"):
            match = re.search(r":([0-9]+)$", line[1:])
            if pid is None or match is None or not 0 < int(match[1]) < 65536:
                raise ValueError("Invalid lsof listener identity")
            result.setdefault(int(match[1]), set()).add(pid)
        elif line and not line.startswith("f"):
            raise ValueError("Unexpected lsof machine-readable field")
    return result


def read_health(port, deadline):
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    with opener.open(f"http://127.0.0.1:{port}/health", timeout=deadline.remaining(2)) as response:
        return json.load(response)


async def wait_health(port, deadline, predicate, process):
    while True:
        deadline.remaining()
        if process.poll() is not None:
            raise ValueError(f"HTTP worker exited before expected observation: {process.returncode}")
        try:
            value = await asyncio.to_thread(read_health, port, deadline)
        except (OSError, urllib.error.URLError):
            value = None
        if value is not None and predicate(value):
            return value
        await asyncio.sleep(min(0.05, deadline.remaining()))


def decode_rpc(raw):
    text = raw.decode("utf-8")
    if text.lstrip().startswith("{"):
        return json.loads(text)
    for block in text.replace("\r", "").split("\n\n"):
        value = "\n".join(line[6:] for line in block.splitlines() if line.startswith("data: "))
        if value:
            return json.loads(value)
    raise ValueError("MCP response contains no JSON or SSE data")


def http_rpc(port, message, deadline):
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    request = urllib.request.Request(f"http://127.0.0.1:{port}/mcp", method="POST",
        data=json.dumps(message).encode(), headers={"Accept": "application/json, text/event-stream",
                                                  "Content-Type": "application/json"})
    with opener.open(request, timeout=deadline.remaining(10)) as response:
        value = decode_rpc(response.read())
    if value.get("id") != message["id"] or "error" in value or "result" not in value:
        raise ValueError("MCP HTTP request failed or returned a different request identity")
    return value["result"]


def initialize_message():
    return {"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {
        "protocolVersion": "2024-11-05", "capabilities": {},
        "clientInfo": {"name": "upilot-macos-isolated-verifier", "version": "1"}}}


def bridge_fixture():
    # Reuse the repository's frozen snapshot/diagnostic schema; the production
    # binary is a separate process and is never patched or loaded from source.
    source = str(ROOT / "upilotserver~" / "src")
    if source not in sys.path:
        sys.path.insert(0, source)
    return load_module("macos_bridge_readiness_fixture", ROOT / "upilotserver~/tests/bridge_readiness_helpers.py")


async def exercise_bridge(ws_port, http_port, project, metadata, process, deadline, output):
    import websockets
    fixture = bridge_fixture()
    peers, records = [], []
    epoch, project_id = uuid.uuid4().hex, uuid.uuid4().hex
    created = time.time_ns() // 100 + 116444736000000000
    wire_log = (output / "bridge-protocol.jsonl").open("w", encoding="utf-8")

    async def send(peer, kind, name, payload, session, identity=None):
        message = {"id": identity or uuid.uuid4().hex, "type": kind, "name": name, "payload": payload,
                   "sessionId": session, "timestamp": int(time.time() * 1000), "protocolVersion": "1.0"}
        wire_log.write(json.dumps({"direction": "send", **message}, ensure_ascii=False) + "\n")
        wire_log.flush()
        await asyncio.wait_for(peer.send(json.dumps(message)), deadline.remaining(10))

    async def receive(peer):
        message = json.loads(await asyncio.wait_for(peer.recv(), deadline.remaining(10)))
        wire_log.write(json.dumps({"direction": "receive", **message}, ensure_ascii=False) + "\n")
        wire_log.flush()
        return message

    async def connect(session, *, candidate_project=None, candidate_version=None):
        peer = await asyncio.wait_for(websockets.connect(f"ws://127.0.0.1:{ws_port}", close_timeout=1,
                                                        compression=None), deadline.remaining(10))
        peers.append(peer)
        await send(peer, "hello", "session.hello", {
            "identityContractVersion": 1, "bridgeReadyContractVersion": fixture.BRIDGE_READY_CONTRACT_VERSION,
            "bridgeVersion": candidate_version or metadata["serverVersion"], "unityVersion": "simulated",
            "projectPath": str(candidate_project or project), "platform": "macos", "processRole": "mainEditor",
            "processId": os.getpid(), "processCreatedAt": created, "readyBudgetMs": 30000,
        }, session)
        ack = await receive(peer)
        if ack.get("name") != "session.hello" or ack.get("sessionId") != session:
            raise ValueError("Bridge Hello reply identity differs from the candidate")
        return peer, ack

    async def synchronize(session):
        peer, hello = await connect(session)
        payload = hello["payload"]
        if (payload.get("accepted") is not True or payload.get("server_pid") != process.pid
                or payload.get("build_commit") != metadata["commitSha"]
                or payload.get("server_version") != metadata["serverVersion"]):
            raise ValueError("Bridge Hello did not bind the actual worker release")
        identity = {"helloId": hello["id"], "serverLifecycleId": payload["serverLifecycleId"],
                    "serverInstanceId": payload["server_instance_id"]}
        await send(peer, "event", "session.ready", {
            **identity, "bridgeReadyContractVersion": fixture.BRIDGE_READY_CONTRACT_VERSION}, session)
        command = await receive(peer)
        if command.get("name") != "session.bootstrap" or command.get("type") != "command":
            raise ValueError("Server did not request the production bootstrap exchange")
        state = fixture.snapshot(sequence=1, epoch=epoch, session=session, pid=os.getpid(), created=created)
        state["projectId"] = project_id
        await send(peer, "result", "session.bootstrap", {**command["payload"], "state": state,
                   "compileEvidence": fixture.diagnostics(state)}, session, command["id"])
        ack = await receive(peer)
        if (ack.get("name") != "session.bootstrap.ack" or ack.get("id") != command["id"]
                or any(ack["payload"].get(key) != value for key, value in identity.items())
                or ack["payload"].get("nonce") != command["payload"].get("nonce")):
            raise ValueError("Bootstrap acknowledgement lost its accepted identity/nonce")
        persisted = json.loads((project / ".upilot/temp/server/bootstrap.json").read_text(encoding="utf-8"))
        if (persisted.get("projectPath") != str(project) or persisted.get("bootstrapId") != command["id"]
                or persisted.get("state", {}).get("snapshotId") != state["snapshotId"]):
            raise ValueError("Bootstrap ACK was not backed by the matching persisted receipt")
        (output / f"bootstrap-{session}.json").write_text(json.dumps(persisted, indent=2), encoding="utf-8")
        ready = await wait_health(http_port, deadline, lambda item: item.get("bridge_ready") is True
                                 and item.get("bootstrap_receipt", {}).get("bootstrapId") == command["id"], process)
        records.append({"sessionId": session, **identity, "bootstrapId": command["id"],
                        "snapshotId": state["snapshotId"], "workerPid": ready["server_pid"],
                        "persistedReceiptMatchesAck": True})
        return peer

    try:
        first = await synchronize("first")
        rejections = []
        for label, options, code in (
            ("wrong-project", {"candidate_project": project.parent / "different-project"}, "PROJECT_IDENTITY_MISMATCH"),
            ("wrong-version", {"candidate_version": "0.0.0-verifier-mismatch"}, "BRIDGE_VERSION_MISMATCH"),
        ):
            peer, ack = await connect(label, **options)
            if ack["payload"].get("accepted") is not False or ack["payload"].get("rejectionCode") != code:
                raise ValueError(f"Bridge did not reject {label} with {code}")
            await asyncio.wait_for(peer.wait_closed(), deadline.remaining(5))
            health = await asyncio.to_thread(read_health, http_port, deadline)
            if health.get("bridge_ready") is not True or health.get("bridge_session_id") != "first":
                raise ValueError("Rejected candidate replaced the already admitted session")
            rejections.append({"candidate": label, "code": code, "activeSessionPreserved": True})
        await asyncio.wait_for(first.close(), deadline.remaining(5))
        await wait_health(http_port, deadline, lambda item: item.get("bridge_ready") is False, process)
        await synchronize("reconnected")
        if (records[0]["serverLifecycleId"] != records[1]["serverLifecycleId"]
                or records[0]["serverInstanceId"] != records[1]["serverInstanceId"]
                or records[0]["bootstrapId"] == records[1]["bootstrapId"]):
            raise ValueError("Ordinary reconnect changed service lifetime or reused bootstrap identity")
        return {"bridge": "simulated", "unityAcceptance": "not_run", "sessions": records,
                "rejections": rejections, "reconnectPreservedServiceLifetime": True}
    finally:
        for peer in reversed(peers):
            try:
                await asyncio.wait_for(peer.close(), deadline.remaining(2, cleanup=True))
            except Exception:
                # The primary failure remains authoritative; worker teardown owns
                # all outstanding sockets and is verified separately in finally.
                pass
        wire_log.close()


def verify_http(worker, project, env, metadata, children, os_processes, output, observations):
    http, ws = free_ports()
    observations.update(httpPort=http, wsPort=ws, bridge="simulated", unityAcceptance="not_run")
    with (output / "http-worker.log").open("wb") as log:
        process = children.start([str(worker), "--transport", "http", "--http-host", "127.0.0.1",
            "--host", "127.0.0.1", "--http-port", str(http), "--port", str(ws), "--project-path", str(project),
            "--log-level", "WARNING"], cwd=project, env=env, stdout=log, stderr=subprocess.STDOUT)
        observations["pid"] = process.pid
        try:
            health = asyncio.run(wait_health(http, children.deadline, lambda value: value.get("status") == "ok", process))
            if (health.get("server_pid") != process.pid or health.get("configured_project_path") != str(project)
                    or health.get("server_entry_path") != str(worker) or health.get("build_commit") != metadata["commitSha"]
                    or health.get("server_version") != metadata["serverVersion"]):
                raise ValueError("HTTP release/process/project identity does not match the launched child")
            image, owners = os_processes.path(process.pid), os_processes.listeners()
            matching = os_processes.matching(worker)
            if image != worker or owners.get(http) != {process.pid} or owners.get(ws) != {process.pid} or matching != [process.pid]:
                raise ValueError("OS path, both TCP listeners and sole worker PID do not match the child")
            observations.update(executablePath=str(image), sameListenerPid=True, matchingWorkerPids=matching,
                                beforeBridgeReady=health.get("bridge_ready"))
            if health.get("bridge_ready") is not False:
                raise ValueError("Fresh server was admitted before a Bridge handshake")
            initialized = http_rpc(http, initialize_message(), children.deadline)
            if not initialized.get("serverInfo"):
                raise ValueError("MCP initialize response omitted serverInfo")
            http_rpc(http, {"jsonrpc": "2.0", "id": 2, "method": "ping"}, children.deadline)
            observations["mcpInitializeAndPing"] = True
            # The forced status read includes an OS process scan. Bound it by
            # the existing child deadline, with enough time for a busy Mac host.
            preflight_seconds = min(15, children.deadline.remaining() / 2)
            compile_result = children.command([str(worker), "compile", "--project", str(project),
                "--http-port", str(http), "--timeout", str(preflight_seconds)], env=env, cwd=project, expected=1)
            rejected = json.loads(compile_result["stdout"])
            observations["compilePreflightResponse"] = rejected
            if rejected.get("code") != "UNITY_NOT_CONNECTED" or rejected.get("startedSecondUnityInstance") is not False:
                raise ValueError("Compile preflight did not refuse an absent Unity Bridge: " + str(rejected.get("code")))
            observations["compilePreflight"] = {"code": rejected["code"], "exitCode": compile_result["exitCode"],
                "startedSecondUnityInstance": False, "unityCompile": "not_run"}
            observations["protocol"] = asyncio.run(exercise_bridge(ws, http, project, metadata, process,
                                                                     children.deadline, output))
        finally:
            observations["cleanup"] = children.stop(process)
            try:
                owners = os_processes.listeners(cleanup=True)
                observations["cleanup"]["portsReleased"] = http not in owners and ws not in owners
            except Exception as error:
                observations["cleanup"].update(portsReleased=False,
                    observationError=f"{type(error).__name__}: {error}")
        if (not observations["cleanup"].get("exited") or observations["cleanup"].get("forcedKill")
                or not observations["cleanup"]["portsReleased"]
                or observations["cleanup"].get("exitCode") not in (0, -signal.SIGTERM)):
            raise ValueError("HTTP child did not terminate and release its listeners after harness SIGTERM")


def verify_stdio(worker, project, env, children, os_processes, output, observations):
    _, ws = free_ports()
    observations.update(wsPort=ws, unityAcceptance="not_run")
    with (output / "stdio-stderr.log").open("wb") as log, (output / "stdio-protocol.jsonl").open("wb") as transcript:
        process = children.start([str(worker), "--transport", "stdio", "--host", "127.0.0.1", "--port", str(ws),
            "--project-path", str(project), "--log-level", "WARNING"], env=env, cwd=project,
            stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=log)
        messages, eof = queue.Queue(), threading.Event()

        def reader():
            try:
                for line in process.stdout:
                    messages.put(line)
            finally:
                eof.set()
                messages.put(None)

        thread = threading.Thread(target=reader, daemon=True)
        thread.start()

        def request(value):
            raw = (json.dumps(value) + "\n").encode()
            process.stdin.write(raw)
            process.stdin.flush()
            transcript.write(b"> " + raw)
            if "id" not in value:
                return None
            while True:
                line = messages.get(timeout=children.deadline.remaining(15))
                if line is None:
                    raise ValueError("Stdio reached EOF before its response")
                transcript.write(b"< " + line)
                result = json.loads(line)
                if result.get("id") == value["id"]:
                    if "error" in result or "result" not in result:
                        raise ValueError("Stdio JSON-RPC failed")
                    return result["result"]

        try:
            initialized = request(initialize_message())
            if not initialized.get("serverInfo"):
                raise ValueError("Stdio initialize did not identify its server")
            request({"jsonrpc": "2.0", "method": "notifications/initialized"})
            request({"jsonrpc": "2.0", "id": 2, "method": "ping"})
            if (os_processes.path(process.pid) != worker or os_processes.matching(worker) != [process.pid]
                    or os_processes.listeners().get(ws) != {process.pid}):
                raise ValueError("Stdio worker image/process/listener identity differs")
            process.stdin.close()
            code = process.wait(timeout=children.deadline.remaining(15))
            thread.join(timeout=children.deadline.remaining(2))
            if code != 0 or thread.is_alive() or not eof.is_set():
                raise ValueError("Stdio did not exit naturally with code zero and stdout EOF")
            observations.update(pid=process.pid, initializeAndPing=True, eofNaturalExit=True, exitCode=code)
        finally:
            observations["cleanup"] = children.stop(process)
            try:
                process.stdin.close()
                thread.join(timeout=children.deadline.remaining(2, cleanup=True))
                if not thread.is_alive():
                    process.stdout.close()
                observations["cleanup"]["stdoutReaderEnded"] = not thread.is_alive()
                observations["cleanup"]["portsReleased"] = ws not in os_processes.listeners(cleanup=True)
            except Exception as error:
                observations["cleanup"].update(portsReleased=False, stdoutReaderEnded=not thread.is_alive(),
                    observationError=f"{type(error).__name__}: {error}")
        if not observations["cleanup"]["portsReleased"] or not observations["cleanup"]["stdoutReaderEnded"]:
            raise ValueError("Stdio teardown left a listener or reader alive")


def select_verified_worker(bundle, archive, metadata, temporary, prepared_worker=None):
    """Read an installer-owned tree without extracting into or cleaning that tree."""
    if prepared_worker is None:
        worker = bundle.extract_bundle(archive, temporary / "解包 package")
        root = temporary / "解包 package" / "upilot-mcp-server"
    else:
        worker = Path(prepared_worker)
        if not worker.is_absolute():
            raise ValueError("Prepared worker must be an absolute path")
        parts = metadata["workerPath"].split("/")
        root = worker.parents[len(parts) - 1]
        if root.joinpath(*parts) != worker:
            raise ValueError("Prepared worker path differs from the bundle entry")
    bundle.verify_directory(root, metadata)
    return worker.resolve(strict=True), root.resolve(strict=True)


def verify_with_report(archive, manifest, architecture, commit, output_dir, prepared_worker=None):
    output_dir = output_dir.resolve()
    if not output_dir.is_relative_to((ROOT / "artifacts~").resolve()):
        raise ValueError("Runtime reports must remain inside this checkout's artifacts~ directory")
    output = output_dir / ("run-" + uuid.uuid4().hex)
    output.mkdir(parents=True, exist_ok=False)
    deadline = Deadline()
    children = Children(deadline)
    report = {"passed": False, "bridge": "simulated", "unityAcceptance": "not_run",
              "installer": "externally_prepared_runtime" if prepared_worker is not None else
                  "python_archive_verifier_not_unity_installer", "notarization": "not_run",
              "archive": str(archive.resolve()), "manifest": str(manifest.resolve()), "commitSha": commit,
              "architecture": architecture, "totalDeadlineSeconds": TOTAL_SECONDS, "artifacts": str(output),
              "github": {key: os.environ.get(key, "") for key in
                         ("GITHUB_RUN_ID", "GITHUB_RUN_ATTEMPT", "GITHUB_JOB", "ImageOS", "ImageVersion")}}
    temporary, first_error = None, None
    try:
        if sys.platform != "darwin":
            raise OSError("Actual Mac archive/runtime verification requires Darwin")
        actual_arch = {"arm64": "arm64", "x86_64": "x64"}.get(platform.machine())
        report["environment"] = {"osVersion": platform.mac_ver()[0], "machine": platform.machine(),
                                 "python": sys.version, "pythonExecutable": sys.executable}
        if actual_arch != architecture:
            raise ValueError("Verifier process architecture does not match the requested target")
        bundle = load_module("macos_bundle_verification", Path(__file__).with_name("macos_bundle.py"))
        metadata = bundle.read_bundle(archive)
        report["asset"] = validate_asset_identity(archive, manifest, architecture, commit, metadata)
        report["metadata"] = metadata
        deadline.remaining()
        temporary = Path(tempfile.mkdtemp(prefix="upilot macOS 验证 ")).resolve()
        env = isolated_environment(temporary)
        worker, bundle_root = select_verified_worker(bundle, archive, metadata, temporary, prepared_worker)
        deadline.remaining()
        minimum = tuple(int(part) for part in metadata["minOsVersion"].split("."))
        actual = tuple(int(part) for part in platform.mac_ver()[0].split("."))
        if actual < minimum:
            raise ValueError("Runner OS is below the bundle minimum")
        report["worker"] = {"path": str(worker), "sha256": digest(worker),
                            "unicodeAndSpacePath": " " in str(worker) and not str(worker).isascii(),
                            "preparedInput": prepared_worker is not None}
        codesign = children.command(["/usr/bin/codesign", "--verify", "--strict", str(worker)])
        signature = children.command(["/usr/bin/codesign", "--display", "--verbose=4", str(worker)])
        if "Signature=adhoc" not in signature["stderr"]:
            raise ValueError("This P0/P1 verifier requires the declared ad-hoc candidate signature")
        report["signing"] = {"mode": "ad-hoc", "verified": codesign["exitCode"] == 0, "notarized": False}
        machine = children.command(["/usr/bin/lipo", "-archs", str(worker)])["stdout"].strip()
        if machine != {"arm64": "arm64", "x64": "x86_64"}[architecture]:
            raise ValueError("Final worker Mach-O architecture differs from the requested target")
        report["worker"]["machOArchitecture"] = machine
        (output / "codesign.log").write_text(signature["stderr"], encoding="utf-8")
        version = children.command([str(worker), "--version"],
                                   env={**env, "DYLD_PRINT_LIBRARIES": "1"}, cwd=temporary, expected=None)
        (output / "dyld-version.log").write_text(version["stderr"], encoding="utf-8")
        if version["exitCode"] != 0:
            raise ValueError("Final worker --version failed; see dyld-version.log")
        report["loadedLibraries"] = validate_loaded_libraries(version["stderr"], worker, bundle_root)
        expected = (f"upilot-mcp {metadata['serverVersion']} channel={metadata['channel']} "
                    f"commit={metadata['commitSha']} protocol={metadata['protocolVersion']}")
        if version["stdout"].strip() != expected:
            raise ValueError("Final worker --version differs from the archive/manifest identity")
        report["versionOutput"] = version["stdout"].strip()
        help_result = children.command([str(worker), "compile", "--help"], env=env, cwd=temporary)
        invalid = children.command([str(worker), "compile"], env=env, cwd=temporary, expected=2)
        if "--project" not in help_result["stdout"] or "--project" not in invalid["stderr"]:
            raise ValueError("Compile CLI help or required-argument diagnostics are missing")
        report["compileCli"] = {"helpExitCode": 0, "argumentErrorExitCode": 2, "unityCompile": "not_run"}
        project = temporary / "project 工程 space"
        (project / "Assets").mkdir(parents=True)
        (project / "ProjectSettings").mkdir()
        (project / "ProjectSettings/ProjectVersion.txt").write_text("m_EditorVersion: 6000.4.0f1\n", encoding="utf-8")
        os_processes = DarwinProcesses(children)
        report["http"] = {}
        verify_http(worker, project, env, metadata, children, os_processes, output, report["http"])
        report["stdio"] = {}
        verify_stdio(worker, project, env, children, os_processes, output, report["stdio"])
        bundle.verify_directory(bundle_root, metadata)
        if os_processes.matching(worker):
            raise ValueError("An observed private worker process remained after service verification")
        if digest(archive) != report["asset"]["archiveSha256"]:
            raise ValueError("The input archive changed during verification")
        report["passed"] = True
    except Exception as error:
        first_error = error
        report["error"] = {"type": type(error).__name__, "message": str(error), "traceback": traceback.format_exc()}
        print(f"ERROR Mac runtime verification failed: {type(error).__name__}: {error}", file=sys.stderr)
    finally:
        report["childCleanup"] = children.cleanup()
        released = all(item.get("exited") for item in report["childCleanup"])
        if not released:
            report["passed"] = False
            report["cleanupError"] = "At least one owned child was not confirmed exited within the original deadline"
        if temporary is not None and released:
            try:
                shutil.rmtree(temporary)
                report["temporaryDirectoryRemoved"] = True
            except OSError as error:
                report["passed"] = False
                report["cleanupError"] = f"{type(error).__name__}: {error}"
        elif temporary is not None:
            report["unreleasedTemporaryDirectory"] = str(temporary)
        report["elapsedSeconds"] = round(time.monotonic() - deadline.started, 3)
        (output / "summary.json").write_text(json.dumps(report, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    if first_error is not None or not report["passed"]:
        print(f"ERROR Runtime evidence: {output / 'summary.json'}", file=sys.stderr)
    return report


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--archive", type=Path, required=True)
    parser.add_argument("--manifest", type=Path, required=True)
    parser.add_argument("--architecture", choices=("arm64", "x64"), required=True)
    parser.add_argument("--commit", required=True)
    parser.add_argument("--output-dir", type=Path, required=True)
    parser.add_argument("--prepared-worker", type=Path,
                        help="Verify this already prepared entry; its tree is read-only and owned by the caller")
    args = parser.parse_args()
    report = verify_with_report(args.archive.resolve(), args.manifest.resolve(), args.architecture,
                                args.commit, args.output_dir, args.prepared_worker)
    print(json.dumps({key: report.get(key) for key in
                     ("passed", "artifacts", "archive", "architecture", "commitSha", "error", "cleanupError")},
                     ensure_ascii=True))
    return 0 if report["passed"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
