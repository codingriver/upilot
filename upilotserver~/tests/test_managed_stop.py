import asyncio
import hashlib
import hmac
import http.client
import json
import os
import secrets
import select
import signal
import socket
import subprocess
import sys
import time
from pathlib import Path
from types import SimpleNamespace
from urllib.error import HTTPError
from urllib.request import ProxyHandler, Request as HttpRequest, build_opener

import pytest
from starlette.requests import Request

from upilot_mcp.managed_stop import managed_stop_request
from upilot_mcp.server import WsOrchestratorServer
from upilot_mcp.version import server_version, version_payload


def signature(secret, body):
    return "UPilot-HMAC-SHA256 " + hmac.new(secret.encode(), body, hashlib.sha256).hexdigest()


def stop_fields(project, instance, lifetime):
    return {"operationId": "test-stop", "projectPath": str(project),
            "expectedServerInstanceId": instance, "expectedServerLifecycleId": lifetime,
            "deadlineAtUtcMs": time.time_ns() // 1_000_000 + 30_000}


def test_managed_stop_authentication_deadline_and_admission(tmp_path, caplog):
    server = WsOrchestratorServer(expected_project_path=str(tmp_path))
    http = SimpleNamespace(should_exit=False, config=SimpleNamespace())
    token = secrets.token_hex(32)
    args = stop_fields(tmp_path, version_payload()["server_instance_id"], server.state.lifecycle_id)
    clock = [30.0]
    server.connection._clock = lambda: clock[0]
    peer = object()
    controller = server.connection
    candidate = controller.accept_candidate(peer)
    assert controller.begin_hello(candidate, "hello", 10_000)
    connection = controller.promote(candidate, "before-stop", {"projectPath": str(tmp_path)}, "lifetime", "instance")
    assert controller.begin_bootstrap(connection) and controller.acknowledge(connection, {"bootstrapId": "before"})
    assert controller.snapshot().ready
    attempts = []
    stop = server.stop

    def counted_stop():
        attempts.append(True)
        stop()

    server.stop = counted_stop

    def post(fields=None, *, remote="127.0.0.1", key=token, sign_other_body=False):
        body = json.dumps(fields or args).encode()
        signed = signature(key, b"x" if sign_other_body else body)

        async def receive():
            return {"type": "http.request", "body": body}

        req = Request({"type": "http", "client": (remote, 555), "headers": [(b"authorization", signed.encode())]}, receive)
        return asyncio.run(managed_stop_request(req, token=token, orchestrator=server, http_server=http)).status_code

    assert post(remote="192.0.2.1") == post(key="incorrect") == post(sign_other_body=True) == 403
    for name in ("expectedServerInstanceId", "expectedServerLifecycleId", "projectPath"):
        assert post({**args, name: "mismatch"}) == 409
    assert post({**args, "deadlineAtUtcMs": 1}) == 410
    assert post({**args, "deadlineAtUtcMs": True}) == 400
    assert not http.should_exit and not attempts and server.connection.admission_allows("business")
    assert post() == 202
    receipt = server.connection._managed_stop
    assert http.config.timeout_graceful_shutdown == 1
    assert http.should_exit and server.connection.phase == "stopping"
    assert not server.connection.admission_allows("business") and not server.connection.snapshot().business_admission_open
    assert controller.disconnected(peer) and controller.phase == "stopping"
    stale = controller.accept_candidate(object())
    assert not controller.begin_hello(stale, "late", 1000)
    assert not controller.acknowledge(connection, {"bootstrapId": "late"})
    assert not controller.snapshot().ready and not controller.snapshot().business_admission_open
    assert post() == 202
    assert post({**args, "deadlineAtUtcMs": args["deadlineAtUtcMs"] + 999}) == 409
    assert post({**args, "operationId": "replacement"}) == 409
    clock[0] = receipt.deadline
    assert post() == 410
    assert server.connection._managed_stop is receipt and len(attempts) == 1
    assert token not in caplog.text


@pytest.mark.skipif(sys.platform != "darwin", reason="Darwin path semantics")
def test_managed_stop_accepts_project_alias_and_preserves_case(tmp_path):
    from upilot_mcp.managed_stop import _matches_startup_project
    from upilot_mcp.process_identity import paths_equal
    project = tmp_path / "MixedCase"
    project.mkdir()
    alias = tmp_path / "alias"
    alias.symlink_to(project, target_is_directory=True)
    assert paths_equal(alias, project)
    assert _matches_startup_project(str(alias), str(project.resolve()))
    different_case = tmp_path / "mixedcase"
    assert not paths_equal(different_case, project)
    assert not _matches_startup_project(str(different_case), str(project.resolve()))


@pytest.mark.parametrize("delivery", [
    "ack", "abandoned_ack", "pending_http",
    pytest.param("suspended", marks=pytest.mark.skipif(sys.platform != "darwin", reason="test-owned Darwin process gate")),
])
def test_http_worker_self_stop_after_bridge_disconnect(tmp_path, delivery):
    from websockets.sync.client import connect
    project = (tmp_path / "Unity 工程").resolve()
    project.mkdir()
    token = secrets.token_hex(32)
    deadline = time.monotonic() + 25

    def remaining():
        value = deadline - time.monotonic()
        assert value > 0, "Managed stop exceeded the fixed integration-test deadline"
        return value

    with socket.socket() as one, socket.socket() as two:
        one.bind(("127.0.0.1", 0))
        two.bind(("127.0.0.1", 0))
        http_port, ws_port = one.getsockname()[1], two.getsockname()[1]
    base = f"http://127.0.0.1:{http_port}"
    opener = build_opener(ProxyHandler({}))
    script = Path(__file__).resolve().parents[1] / "run_upilot_mcp.py"
    log_path = tmp_path / "worker.log"
    with log_path.open("wb") as log:
        worker = subprocess.Popen([sys.executable, str(script), "--project-path", str(project),
                                   "--transport", "http", "--http-host", "127.0.0.1", "--http-port", str(http_port),
                                   "--host", "127.0.0.1", "--port", str(ws_port)],
                                  cwd=project, env={**os.environ, "UPILOT_CONTROL_TOKEN": token},
                                  stdout=log, stderr=log)
        stalled = None
        try:
            while True:
                try:
                    with opener.open(base + "/health", timeout=min(1, remaining())) as response:
                        health = json.load(response)
                    break
                except OSError:
                    assert worker.poll() is None, log_path.read_text()
                    time.sleep(min(.05, remaining()))
            assert health["server_pid"] == worker.pid
            with connect(f"ws://127.0.0.1:{ws_port}", open_timeout=remaining(), close_timeout=1) as peer:
                peer.send(json.dumps({"id": "hello-test", "sessionId": "temporary", "timestamp": 1,
                                      "type": "hello", "name": "session.hello", "protocolVersion": "1.0",
                                      "payload": {"bridgeVersion": server_version(), "projectPath": str(project),
                                                  "readyBudgetMs": 10000}}))
                hello = json.loads(peer.recv(timeout=remaining()))["payload"]
                assert hello["accepted"]
            body = json.dumps(stop_fields(project, hello["server_instance_id"], hello["serverLifecycleId"])).encode()
            for method, key, status in [("GET", token, 405), ("POST", "wrong", 403)]:
                with pytest.raises(HTTPError) as failure:
                    opener.open(HttpRequest(base + "/control/stop", data=body, method=method,
                                          headers={"Authorization": signature(key, body)}), timeout=remaining())
                assert failure.value.code == status
                failure.value.close()
            if delivery == "pending_http":
                stalled = socket.create_connection(("127.0.0.1", http_port), timeout=remaining())
                headers = ("POST /control/stop HTTP/1.1\r\nHost: 127.0.0.1\r\n"
                           f"Authorization: {signature(token, body)}\r\nContent-Length: {len(body)}\r\n"
                           "Expect: 100-continue\r\n\r\n")
                stalled.sendall(headers.encode("ascii"))
                # 100 Continue proves the production handler is suspended waiting for our body.
                with stalled.makefile("rb") as reader:
                    assert reader.readline().startswith(b"HTTP/1.1 100")
            if delivery == "suspended":
                # Suspend this child and confirm the kernel actually stopped it before sending.
                os.kill(worker.pid, signal.SIGSTOP)
                while True:
                    observed, status = os.waitpid(worker.pid, os.WNOHANG | os.WUNTRACED)
                    if observed == worker.pid:
                        assert os.WIFSTOPPED(status)
                        break
                    time.sleep(min(.01, remaining()))
                fields = json.loads(body)
                fields["deadlineAtUtcMs"] = time.time_ns() // 1_000_000 + 300
                body = json.dumps(fields).encode()
            conn = http.client.HTTPConnection("127.0.0.1", http_port, timeout=remaining())
            try:
                conn.request("POST", "/control/stop", body, {"Authorization": signature(token, body)})
                if delivery == "suspended":
                    # The authenticated bytes reached the socket while the real handler was gated.
                    wait = max(0, (fields["deadlineAtUtcMs"] + 20 - time.time_ns() // 1_000_000) / 1000)
                    assert not select.select([conn.sock], [], [], min(wait, remaining()))[0]
                    assert worker.poll() is None
                    os.kill(worker.pid, signal.SIGCONT)
                    assert conn.getresponse().status == 410
                    assert worker.poll() is None
                elif delivery in ("ack", "pending_http"):
                    with conn.getresponse() as response:
                        assert response.status == 202 and json.load(response)["operationId"] == "test-stop"
                else:
                    # Observe the original OS process without consuming any response bytes.
                    # An immediate client close could discard the request before the handler sees it.
                    assert worker.wait(timeout=remaining()) == 0
            finally:
                conn.close()
            if delivery != "suspended":
                assert worker.wait(timeout=remaining()) == 0
                for port in (http_port, ws_port):
                    with socket.socket() as sock:
                        assert sock.connect_ex(("127.0.0.1", port)) != 0
        finally:
            if stalled is not None:
                stalled.close()
            if worker.poll() is None:  # Cleanup is restricted to this test's own child.
                worker.kill()
                worker.wait(timeout=5)
    assert token not in log_path.read_text()
