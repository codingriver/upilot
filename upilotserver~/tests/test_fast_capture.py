import asyncio
from types import SimpleNamespace

from upilot_mcp.domain.fast_capture_service import FastCaptureDomainService
from upilot_mcp.responses import ok, fail
from upilot_mcp.tool_registry import REGISTRY, dispatch_public_tool
from upilot_mcp.mcp_tools import fast_capture_tools  # registration


class Dispatcher:
    def __init__(self, replies):
        self.replies = list(replies)
        self.calls = []

    async def call(self, request_id, command, payload):
        self.calls.append((command, payload))
        assert self.replies, command
        return self.replies.pop(0)


def service(*replies):
    result = FastCaptureDomainService()
    result.dispatcher = Dispatcher(replies)
    result.server = SimpleNamespace(state=SimpleNamespace(_project_path="fixture"))
    result._async_tasks = {}
    result._async_task_handles = {}
    return result


def reply(terminal=False, code="Pending", identity="capture-1"):
    return ok("r", {"captureId": identity, "serviceLifecycleId": "life-1", "terminal": terminal,
        "code": code, "outputPaths": ["reserved.png"],
        "result": {"Files": [{"Path": "reserved.png"}] if code == "Success" else [],
                   "Cleanup": {"ResourcesReleased": True}}})


def test_pending_paths_are_not_saved_and_original_task_observes_completion():
    async def run():
        s = service(reply(), reply(True, "Success"))
        started = await s.fast_capture([{"kind": "camera", "instanceId": "42"}])
        assert started.ok and not started.data["saved"] and not started.data["terminal"]
        assert started.data["outputPaths"] == ["reserved.png"]
        await s._async_task_handles[started.data["taskId"]]
        state = s._async_tasks[started.data["taskId"]]
        assert state["saved"] and state["cleanupSucceeded"] and state["status"] == "completed"
        assert [name for name, _ in s.dispatcher.calls] == ["fastcapture.capture", "fastcapture.status"]
        assert s.dispatcher.calls[1][1] == {"captureId": "capture-1"}
    asyncio.run(run())


def test_path_occupied_is_terminal_without_poll_or_retry():
    async def run():
        s = service(reply(True, "PathOccupied"))
        result = await s.fast_capture([{"kind": "camera", "instanceId": "42"}], output_file_path="existing.png")
        assert result.data["status"] == "failed" and result.data["code"] == "PathOccupied"
        assert not s._async_task_handles and len(s.dispatcher.calls) == 1
        assert s.dispatcher.calls[0][1]["request"]["OutputFilePath"] == "existing.png"
    asyncio.run(run())


def test_lost_start_reply_never_replays_capture():
    async def run():
        s = service(fail("r", "TIMEOUT", "reply unknown"))
        result = await s.fast_capture([{"kind": "camera", "instanceId": "42"}])
        assert not result.ok and len(s.dispatcher.calls) == 1 and not s._async_tasks
    asyncio.run(run())


def test_depth_expands_explicit_camera_list_and_rejects_gameview():
    async def run():
        s = service(reply(True, "Success"))
        await s.fast_capture([{"kind": "camera", "instanceId": str(i)} for i in (1, 2, 3)], include_depth=True)
        targets = s.dispatcher.calls[0][1]["request"]["Targets"]
        assert len(targets) == 3
        assert all(t["Channels"] == ["color", "rawDepth", "linearDepth"] and t["DepthPreview"] for t in targets)
        invalid = await s.fast_capture([{"kind": "gameView"}], include_depth=True)
        assert not invalid.ok and len(s.dispatcher.calls) == 1
    asyncio.run(run())


def test_identity_mismatch_is_not_success_or_a_replay():
    async def run():
        s = service(reply(), reply(True, "Success", "other-capture"))
        result = await s.fast_capture([{"kind": "camera", "instanceId": "42"}])
        await s._async_task_handles[result.data["taskId"]]
        state = s._async_tasks[result.data["taskId"]]
        assert state["status"] == "unverified" and not state["saved"]
        assert len(s.dispatcher.calls) == 2
    asyncio.run(run())


def test_cancel_uses_original_capture_identity():
    async def run():
        s = service(reply())
        state = {"captureId": "capture-1", "serviceLifecycleId": "life-1"}
        result = await s._cancel_fast_capture(state)
        assert result.ok and state["cancelRequested"]
        assert s.dispatcher.calls == [("fastcapture.cancel", {"captureId": "capture-1"})]
    asyncio.run(run())


def test_public_tool_is_non_idempotent_and_strict():
    assert not REGISTRY.resolve("unity_fast_capture").idempotent
    async def run():
        s = service()
        result = await dispatch_public_tool(s, "unity_fast_capture", {"targets": [{"kind": "camera", "unexpected": 1}]})
        assert not result.ok and not s.dispatcher.calls
    asyncio.run(run())
