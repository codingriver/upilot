"""Real loopback transport/production handler; simulated Bridge and OS identity only."""
from __future__ import annotations

import asyncio
from contextlib import asynccontextmanager
from dataclasses import asdict
import hashlib
import json
import os
import sys

import pytest
import websockets
from websockets.exceptions import ConnectionClosed
from bridge_readiness_helpers import synchronize_peer

from upilot_mcp.dispatcher import CommandDispatcher
from upilot_mcp.models import WsMessage
from upilot_mcp.protocol import to_wire
from upilot_mcp.server import IDENTITY_CONTRACT_VERSION, WsOrchestratorServer

LIMIT = 4 * 1024 * 1024


def wire(session, kind, name, payload, command_id="fixture"):
    return json.dumps(to_wire(WsMessage(
        id=command_id, type=kind, name=name, payload=payload,
        timestamp=1, session_id=session,
    )), ensure_ascii=False, separators=(",", ":"))


async def receive(peer):
    return json.loads(await asyncio.wait_for(peer.recv(), 3))


@asynccontextmanager
async def loopback(project, compression="deflate"):
    server = WsOrchestratorServer(port=0, expected_project_path=str(project))
    server._probe_candidate_identity = lambda payload: {
        **payload, "accepted": True, "identityVerified": True,
        "verificationLevel": "test-verified",
    }
    peers, calls = [], []
    sent_commands = []
    actual_send = server.send_command

    async def observe_send(**kwargs):
        sent_commands.append((kwargs["command_id"], kwargs["name"]))
        return await actual_send(**kwargs)

    server.send_command = observe_send
    serving = asyncio.create_task(server.start())

    async def connect(session):
        port = server._server.sockets[0].getsockname()[1]
        peer = await websockets.connect(f"ws://127.0.0.1:{port}", close_timeout=1, compression=compression)
        peers.append(peer)
        assert peer.protocol.extensions == [], "Internal Bridge transport must not negotiate compression."
        await peer.send(wire(session, "hello", "session.hello", {
            "identityContractVersion": IDENTITY_CONTRACT_VERSION,
            "unityVersion": "6000.0", "projectPath": str(project),
            "platform": "windows", "processId": 101, "processCreatedAt": 202,
            "processRole": "mainEditor",
            "readyBudgetMs": 300000,
        }))
        ack = await receive(peer)
        assert ack["payload"]["accepted"] is True
        assert ack["payload"]["python_version"] == ".".join(map(str, sys.version_info[:3]))
        assert ack["payload"]["python_executable"] == os.path.abspath(sys.executable)
        base_executable = sys._base_executable if sys.prefix != sys.base_prefix else sys.executable
        assert ack["payload"]["python_base_executable"] == os.path.abspath(base_executable)
        assert ack["payload"]["python_venv_path"] == (
            os.path.abspath(sys.prefix) if sys.prefix != sys.base_prefix else ""
        )
        await synchronize_peer(server, peer, ack, session=session)
        return peer

    dispatcher = CommandDispatcher(server, server.state)

    def dispatch(name):
        call = asyncio.create_task(dispatcher.call(
            "frame-fixture", name, {}, timeout_ms=5000,
        ))
        calls.append(call)
        return call

    try:
        await server.wait_until_listening(timeout_s=5)
        yield server, connect, dispatch
    finally:
        for call in calls:
            if not call.done():
                call.cancel()
        await asyncio.gather(*calls, return_exceptions=True)
        for peer in peers:
            await peer.close()
        server.stop()
        await asyncio.wait_for(serving, 5)
        # Observe the actual send path across reconnection, not only command records.
        mutation_ids = [command_id for command_id, name in sent_commands if name == "console.capture.start"]
        assert len(mutation_ids) <= 1


async def disconnected(server):
    async def observe():
        while server._ws is not None:
            await asyncio.sleep(0.01)
    await asyncio.wait_for(observe(), 3)


async def reject_and_reconnect(server, connect, dispatch, peer, raw, record, frozen=None):
    with pytest.raises(ConnectionClosed) as caught:
        # A peer can reject a continuation frame before send() emits its final
        # empty fragment. Observe the same real 1009 whether send or recv sees it.
        await peer.send(raw)
        await asyncio.wait_for(peer.recv(), 3)
    assert caught.value.rcvd.code == 1009
    await disconnected(server)
    assert server._oversize_count == 1
    observation, = server._oversize_observations
    assert observation["sessionId"] == "before"
    assert observation["limitBytes"] == LIMIT and observation["closeCode"] == 1009
    assert observation["sentCloseCode"] == 1009
    assert observation["commandId"] == "unknown" and observation["observedAt"] > 0
    if frozen is not None:
        assert asdict(record) == frozen
    frozen = asdict(record)
    assert not server._pending and not server._suspended
    peer = await connect("after")
    successor = dispatch("test.status")
    command = await receive(peer)
    assert command["name"] == "test.status" and command["id"] != record.command_id
    # An old response cannot finish the successor or alter the original first error.
    await peer.send(wire("after", "result", "console.capture.start", {"late": True}, record.command_id))
    await peer.send(wire("after", "result", "test.status", {"runGuid": "successor"}, command["id"]))
    result = await asyncio.wait_for(successor, 3)
    assert result.ok and result.data == {"runGuid": "successor"}
    assert asdict(record) == frozen
    assert len(server.state.commands) == 2
    assert not server._pending and not server._suspended


@pytest.mark.parametrize("compression", [None])
@pytest.mark.parametrize("delta,shape", [
    pytest.param(-1, "fragmented_unicode", id="fragmented_unicode--1"),
    pytest.param(1, "fragmented_unicode", id="fragmented_unicode-1"),
    pytest.param(1, "fragmented_unicode_send_close", id="fragmented_unicode_send_close-1"),
])
def test_production_handler_utf8_message_boundary(tmp_path, delta, shape, compression):
    async def scenario():
        async with loopback(tmp_path, compression) as (server, connect, dispatch):
            peer = await connect("before")
            # This is a simulated mutation. No Unity or real Capture is contacted.
            call = dispatch("console.capture.start")
            command = await receive(peer)
            assert command["name"] == "console.capture.start"
            record = server.state.commands[command["id"]]
            envelope = wire("before", "result", command["name"], {"text": ""}, command["id"])
            available = LIMIT + delta - len(envelope.encode("utf-8"))
            unit = "x" if shape == "ascii" else "中🙂"
            count, remainder = divmod(available, len(unit.encode("utf-8")))
            text = unit * count + "x" * remainder
            raw = wire("before", "result", command["name"], {"text": text}, command["id"])
            assert len(raw.encode("utf-8")) == LIMIT + delta
            if shape != "ascii":
                assert len(raw) < LIMIT
            # Fragment in the middle of the text, not between separate JSON messages.
            sent = [raw[:len(raw)//2], raw[len(raw)//2:]] if shape.startswith("fragmented_unicode") else raw
            if shape == "fragmented_unicode_send_close":
                fragments = sent

                async def finish_after_peer_rejection():
                    for fragment in fragments:
                        yield fragment
                    # Hold the final frame until the real production transport
                    # rejects these LIMIT+1 bytes, exercising close during send
                    # without manufacturing a ConnectionClosed exception.
                    await asyncio.wait_for(peer.wait_closed(), 3)

                sent = finish_after_peer_rejection()
            if delta > 0:
                await reject_and_reconnect(server, connect, dispatch, peer, sent, record)
                result = await asyncio.wait_for(call, 3)
                assert not result.ok and result.error.code == "CONNECTION_LOST"
            else:
                await peer.send(sent)
                result = await asyncio.wait_for(call, 3)
                assert result.ok and record.status == "success"
                assert hashlib.sha256(result.data["text"].encode("utf-8")).digest() == hashlib.sha256(text.encode("utf-8")).digest()
                assert getattr(server, "_oversize_count", 0) == 0
                assert len(server.state.commands) == 1 and not server._pending
    asyncio.run(scenario())


def test_session_order_survives_reconnect_and_resets_only_after_new_bootstrap(tmp_path, monkeypatch):
    monkeypatch.setattr("upilot_mcp.server.process_exists", lambda pid: pid == 101)
    monkeypatch.setattr("upilot_mcp.server.process_creation_time", lambda pid: 202 if pid == 101 else 0)
    from bridge_readiness_helpers import message, snapshot

    async def observed(server, sequence):
        async def wait():
            while server.state.sequence != sequence:
                await asyncio.sleep(0.01)
        await asyncio.wait_for(wait(), 3)

    async def scenario():
        async with loopback(tmp_path) as (server, connect, _dispatch):
            peer = await connect("before")
            first_socket = server._ws
            high = snapshot(sequence=467, epoch=server.state.producer_epoch, session="before")
            await peer.send(wire("before", "heartbeat", "heartbeat", high))
            await observed(server, 467)
            await peer.close()
            await disconnected(server)
            peer = await connect("before")  # Same session, ordinary reconnect.
            assert server.state.sequence == 468 and server.is_ready()
            assert server.connection.snapshot().ready

            # A separate authoritative reload event, not the sequence value, creates lifecycle evidence.
            starting = snapshot(sequence=469, epoch=server.state.producer_epoch, session="before")
            starting.update(transition="domain_reload_starting", reloadId="")
            await peer.send(wire("before", "heartbeat", "heartbeat", starting))
            await observed(server, 469)
            assert server._editor_lifecycle["phase"] == "domain_reload"
            await peer.close()
            await disconnected(server)
            peer = await connect("after")
            assert server.state.sequence == 1 and server.is_ready()
            assert server._editor_lifecycle is not None, "A new session alone cannot prove reload recovery."
            recovered = snapshot(sequence=2, epoch=server.state.producer_epoch, session="after")
            recovered.update(transition="connected_snapshot", reloadId="")
            await peer.send(wire("after", "heartbeat", "heartbeat", recovered))
            await observed(server, 2)
            assert server._editor_lifecycle is None
            assert server._editor_lifecycle_recovery["phase"] == "domain_reload"

            # The old socket and old payload session cannot overwrite current state.
            stale = snapshot(sequence=1000, epoch=server.state.producer_epoch, session="before")
            await server._handle_message(message("heartbeat", "heartbeat", stale, session="before"), ["before"], first_socket)
            await server._handle_message(message("heartbeat", "heartbeat", stale, session="after"), ["after"], server._ws)
            assert server.state.editor.session_id == "after" and server.state.sequence == 2
            assert not server.state.execution_state()["errorsVerified"], "Session recovery never fabricates compile verification."
    asyncio.run(scenario())
