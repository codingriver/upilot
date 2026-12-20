from __future__ import annotations

import asyncio
import hashlib
import json

import pytest

from upilot_mcp.domain.execution_service import (
    ExecutionDomainService,
    normalize_arguments,
    normalize_variables,
)
from upilot_mcp.domain.reflection_service import ReflectionDomainService
from upilot_mcp.responses import fail, ok
from upilot_mcp.tool_registry import REGISTRY, REGISTRY_VERSION

# Importing the module is the explicit FastMCP + Registry registration point.
from upilot_mcp import mcp_stdio_server as runtime
from upilot_mcp.mcp_tools import execution_tools, reflection_tools


class _Dispatcher:
    def __init__(self):
        self.calls = []

    async def call(self, request_id, command, payload, timeout_ms=30000):
        self.calls.append((command, payload, timeout_ms))
        return ok(request_id, {"command": command})


def _service():
    service = ExecutionDomainService()
    service.dispatcher = _Dispatcher()
    return service


def test_csharp_eval_dispatches_once_with_normalized_contract():
    service = _service()
    result = asyncio.run(service.csharp_eval("return value + 1;", mode="statements", variables={"value": 2}))
    assert result.ok
    assert len(service.dispatcher.calls) == 1
    command, payload, _ = service.dispatcher.calls[0]
    assert command == "csharp.eval"
    assert payload["mode"] == "statements"
    assert json.loads(payload["variablesJson"])["items"][0]["name"] == "value"


def test_csharp_validate_dispatches_read_only_type_shape_without_values():
    service = _service()
    result = asyncio.run(service.csharp_validate(
        "return value + 1;", mode="statements", backend="compiled",
        variable_types={"value": "System.Int32"},
    ))
    assert result.ok
    assert len(service.dispatcher.calls) == 1
    command, payload, _ = service.dispatcher.calls[0]
    assert command == "csharp.validate"
    assert payload["backend"] == "compiled"
    assert payload["variableTypes"] == [{"name": "value", "typeName": "System.Int32"}]


def test_object_dump_requires_explicit_callback_opt_in_and_is_not_retryable():
    service = _service()
    default = asyncio.run(service.csharp_object_dump(session_id="session", handle="handle"))
    assert not default.ok and default.error.code == "OBJECT_DUMP_OPT_IN_REQUIRED"
    for supplied in (False, None, "true", 1):
        result = asyncio.run(service.csharp_object_dump(
            session_id="session", handle="handle", allow_user_code=supplied,
        ))
        assert not result.ok and result.error.code == "OBJECT_DUMP_OPT_IN_REQUIRED"
        assert result.error.detail["sideEffectsMayHaveOccurred"] is False
    assert service.dispatcher.calls == []
    result = asyncio.run(service.csharp_object_dump(
        session_id="session", handle="handle", allow_user_code=True,
    ))
    assert result.ok and len(service.dispatcher.calls) == 1
    command, payload, _ = service.dispatcher.calls[0]
    assert command == "csharp.objectDump" and payload["allowUserCode"] is True
    descriptor = REGISTRY.resolve("csharp_object_dump")
    assert descriptor.destructive and descriptor.requires_write_access
    assert descriptor.idempotent is False


def test_execution_budgets_preserve_valid_values_and_reject_invalid_values_before_dispatch():
    ranges = {
        "timeoutMs": (1, 30000), "maxStatements": (1, 100000),
        "maxLoopIterations": (1, 100000), "maxCalls": (1, 100000),
        "maxAllocations": (1, 100000), "maxRecursion": (1, 256),
        "maxResultBytes": (1024, 1048576), "maxAwaits": (1, 100000),
        "maxArrayElements": (1, 1000000),
    }

    async def run():
        for reflection in (False, True):
            service = ReflectionDomainService() if reflection else _service()
            service.dispatcher = _Dispatcher()
            field = "options" if reflection else "limits"

            async def call(budget):
                if reflection:
                    return await service.reflection_call(expression="1 + 1", options=budget)
                return await service.csharp_eval("1 + 1", mode="expression", limits=budget)

            for valid in (None, {}, {"timeoutMs": 17},
                          {key: bounds[0] for key, bounds in ranges.items()},
                          {key: bounds[1] for key, bounds in ranges.items()}):
                before = len(service.dispatcher.calls)
                result = await call(valid)
                assert result.ok
                assert len(service.dispatcher.calls) == before + 1
                assert json.loads(service.dispatcher.calls[-1][1]["limitsJson"]) == (valid or {})

            before = list(service.dispatcher.calls)
            for name, (minimum, maximum) in ranges.items():
                for invalid in (-1, 0, minimum - 1, maximum + 1, 2 ** 40, 1.5, "1", True, None):
                    result = await call({name: invalid})
                    assert not result.ok and result.error.code == "INVALID_PARAMS"
                    assert result.error.detail["path"] == f"{field}.{name}"
                    assert result.error.detail["sideEffectsMayHaveOccurred"] is False
            for name, value in (("resultMode", "string"), ("unknown", 1)):
                result = await call({name: value})
                assert not result.ok and result.error.detail["path"] == f"{field}.{name}"
            assert service.dispatcher.calls == before

    asyncio.run(run())
