"""Source-runtime handshake facts; no live Unity/service is stopped or restarted."""
import asyncio
from dataclasses import replace

from upilot_mcp import mcp_stdio_server  # Populate the actual public registry.
from upilot_mcp import tool_registry
from upilot_mcp.version import SOURCE_RUNTIME_CORE_TOOLS, source_runtime_contract_payload
from test_bridge_frame_boundaries import loopback


def test_contract_contains_actual_native_yaml_and_core_registrations():
    payload = source_runtime_contract_payload()
    assert payload["sourceRuntimeContractVersion"] == 1
    assert payload["registryVersion"] >= 11
    assert set(payload["coreTools"]) == set(SOURCE_RUNTIME_CORE_TOOLS)
    for name in payload["coreTools"]:
        assert tool_registry.REGISTRY.resolve(name).feature == "core"


def test_missing_native_tool_is_not_claimed_by_matching_version(monkeypatch):
    registry = tool_registry.ToolRegistry()
    for descriptor in tool_registry.REGISTRY.list():
        if descriptor.name != "unity_flow_yaml_import":
            registry.register(descriptor)
    monkeypatch.setattr(tool_registry, "REGISTRY", registry)
    payload = source_runtime_contract_payload()
    assert "unity_flow_yaml_import" not in payload["coreTools"]
    assert payload["registryVersion"] >= 11


def test_optional_registration_cannot_claim_core_contract(monkeypatch):
    registry = tool_registry.ToolRegistry()
    for descriptor in tool_registry.REGISTRY.list():
        registry.register(replace(descriptor, feature="flow") if descriptor.name == "unity_flow_yaml_import" else descriptor)
    monkeypatch.setattr(tool_registry, "REGISTRY", registry)
    assert "unity_flow_yaml_import" not in source_runtime_contract_payload()["coreTools"]


def test_real_hello_carries_runtime_contract_before_bootstrap(tmp_path, monkeypatch):
    from upilot_mcp.server import WsOrchestratorServer
    original_send = WsOrchestratorServer._send_candidate_ack
    observations = []

    async def observe(self, candidate, message, payload):
        observations.append(payload.copy())
        return await original_send(self, candidate, message, payload)

    monkeypatch.setattr(WsOrchestratorServer, "_send_candidate_ack", observe)

    async def scenario():
        async with loopback(tmp_path) as (server, connect, dispatch):
            await connect("source-runtime-contract-fixture")
            assert len(observations) == 1
            assert set(observations[0]["coreTools"]) == set(SOURCE_RUNTIME_CORE_TOOLS)
            assert observations[0]["sourceRuntimeContractVersion"] == 1
            assert observations[0]["server_module_root"]
            assert observations[0]["server_entry_path"]
            assert server.connection.snapshot().ready

    asyncio.run(scenario())
