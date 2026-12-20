"""Explicit synchronized-connection fixtures for tests of post-bootstrap behavior."""
import json
import time

from upilot_mcp.version import version_payload
from upilot_mcp.server import BRIDGE_READY_CONTRACT_VERSION
from upilot_mcp.state_store import EDITOR_STATE_CONTRACT_VERSION
from upilot_mcp.models import WsMessage


def bootstrap_payload(server, command, *, session=None, epoch=None, project_id=None):
    active = server.session_manager.active
    session = session or active.session_id
    sequence = server.state.sequence + 1 if session == server.state.editor.session_id else 1
    state = snapshot(sequence=sequence,
                     epoch=epoch or server.state.producer_epoch or "fixture-epoch",
                     session=session or active.session_id, pid=active.process_id, created=active.process_created_at)
    state["projectId"] = project_id or server.state.project_id or "fixture-project"
    return {**command["payload"], "state": state, "compileEvidence": diagnostics(state)}


async def synchronize_peer(server, peer, ack, *, session, epoch=None):
    from upilot_mcp.protocol import to_wire
    identity = {"bridgeReadyContractVersion": BRIDGE_READY_CONTRACT_VERSION, "helloId": ack["id"], "serverLifecycleId": ack["payload"]["serverLifecycleId"],
                "serverInstanceId": ack["payload"]["server_instance_id"]}
    await peer.send(json.dumps(to_wire(message("event", "session.ready", identity, session=session))))
    command = json.loads(await peer.recv())
    assert command["name"] == "session.bootstrap"
    await peer.send(json.dumps(to_wire(message("result", "session.bootstrap",
        bootstrap_payload(server, command, session=session, epoch=epoch), identity=command["id"], session=session))))
    bootstrap_ack = json.loads(await peer.recv())
    assert bootstrap_ack["name"] == "session.bootstrap.ack"


def message(kind, name, payload, *, identity="message", session="bridge"):
    return WsMessage(id=identity, type=kind, name=name, payload=payload,
                     timestamp=int(time.time() * 1000), session_id=session)

def snapshot(*, sequence=1, epoch="epoch", session="bridge", pid=101, created=202):
    now = int(time.time() * 1000)
    return dict(stateContractVersion=EDITOR_STATE_CONTRACT_VERSION, projectId="project", producerEpoch=epoch,
                sequence=sequence, snapshotId=f"{session}:{sequence}", sessionId=session,
                processId=pid, processCreatedAt=created, observedAt=now, updatedAt=now,
                lastMainThreadPumpAt=now, connected=True, authoritative=True, isStale=False,
                playModeState="edit", isCompiling=False, isUpdating=False,
                compileStatus="idle", compilePhase="idle", compileRequestId="", compileOperationId="",
                writeBatchId="", writeBatchCreatedAt=0, compileOrigin="", terminal=False,
                verificationPending=False, errorsVerified=False, lastCompileRequestedAt=0,
                lastCompileStartedAt=0, lastCompilerFinishedAt=0, lastCompileVerifiedAt=0,
                lastTerminalCompileAt=0, errorCount=0, warningCount=0, transition="bootstrap")

def diagnostics(state):
    mappings = {"compileRequestId": "requestId", "compilePhase": "phase", "compileStatus": "status",
                "errorCount": "total"}
    fields = ("compileRequestId", "compileOperationId", "writeBatchId", "writeBatchCreatedAt", "compileOrigin",
              "compileStatus", "compilePhase", "terminal", "verificationPending", "errorsVerified",
              "lastCompileRequestedAt", "lastCompileStartedAt", "lastCompilerFinishedAt",
              "lastCompileVerifiedAt", "lastTerminalCompileAt", "errorCount", "warningCount")
    result = {mappings.get(key, key): state[key] for key in fields}
    result.update(errors=[], warnings=[])
    return result
