import asyncio
import json
from types import SimpleNamespace

import pytest
from pydantic import ValidationError

from upilot_mcp import mcp_stdio_server as runtime
from upilot_mcp.asset_operation_contract import parameters_json
from upilot_mcp.domain.assetprobe_service import AssetProbeDomainService
from upilot_mcp.responses import ok, fail
from upilot_mcp.tool_registry import REGISTRY, _normalize_proxy_arguments, task_target_retryable


GUID = "a" * 32
SOURCE = {"guid": GUID, "localFileId": "21300000"}
TARGET = {"guid": "b" * 32, "localFileId": "21300001"}
MAPPING = {"source": SOURCE, "target": TARGET}
FIELD = {"assetPath": "Assets/Fixture.prefab", "objectId": "component-original", "propertyPath": "m_Material"}
EDITING_INPUTS = {
    "prefab_fields": {"paths": ["Assets"], "changes": {"setLayer": True, "layer": 2}},
    "collider_trigger_off": {"paths": ["Assets"], "selectedItemIds": [], "fields": [{**FIELD, "propertyPath": "m_IsTrigger"}]},
    "reference_replace": {"paths": ["Assets"], "fieldAdapter": "material", "mappings": [MAPPING]},
    "prefab_override": {"paths": ["Assets"], "action": "revert", "fields": [FIELD]},
    "missing_reference": {"paths": ["Assets"], "assignments": [{**FIELD, "target": TARGET}]},
    "missing_script": {"paths": ["Assets"], "targets": [{"assetPath": "Assets/Fixture.prefab", "objectId": "object-original"}]},
    "scene_fields": {"objectIds": ["object-original"], "changes": {"setActive": True, "active": False}},
    "scene_reference_replace": {"objectIds": ["component-original"], "fieldAdapter": "sprite", "mappings": [MAPPING], "propertyPaths": ["m_Sprite"]},
    "scene_save": {"scenePaths": ["Assets/Fixture.unity"]},
    "component_edit": {"scope": "scene", "action": "add", "componentType": "UnityEngine.BoxCollider", "targets": [{"objectId": "object-original"}]},
    "texture_importer": {"paths": ["Assets"], "changes": {"setMaxSize": True, "maxSize": 1024},
                         "platforms": [{"platform": "Android", "setCompressionQuality": True, "compressionQuality": 25}]},
    "texture_platform_clear": {"paths": ["Assets"], "platforms": ["Android"]},
    "model_importer": {"paths": ["Assets"], "setMaterialImportMode": True, "materialImportMode": "None"},
}


def service(response=None):
    value = AssetProbeDomainService()
    calls = []

    async def call(request_id, command, payload):
        calls.append((command, payload))
        return response or ok(request_id, {"requestId": payload.get("requestId"), "operationTaskId": "operation"})

    value.dispatcher = SimpleNamespace(call=call)
    value.server = SimpleNamespace(state=SimpleNamespace(lifecycle_id="current"))
    return value, calls


@pytest.mark.parametrize("parameters", [
    {"paths": ["Assets"]},
    {"paths": ["Assets/Fixture.prefab"], "mode": "sprite_replacement", "source": SOURCE, "target": TARGET},
])
def test_asset_verify_is_one_read_only_task_dispatch_with_no_apply_alias(parameters):
    async def run():
        s, calls = service()
        name = "unity_assetprobe_asset_verify"
        args, error = _normalize_proxy_arguments(s.assetprobe_asset_verify,
            {"requestId": "verify-original", "expectedServerLifecycleId": "current", "parameters": parameters}, name)
        assert error is None
        assert (await s.assetprobe_asset_verify(**args)).ok
        assert len(calls) == 1 and calls[0][0] == "assetprobe.operations.preview"
        payload = calls[0][1]
        assert payload["operationId"] == "asset_verify" and payload["requestId"] == "verify-original"
        assert json.loads(payload["parametersJson"]) == json.loads(parameters_json("asset_verify", parameters))
        metadata = REGISTRY.resolve(name)
        assert not metadata.idempotent and not metadata.destructive and not metadata.requires_write_access
        assert metadata.required_editor_mode == "edit"
        tools = {tool.name for tool in await runtime.mcp.list_tools()}
        assert name in tools and "unity_assetprobe_asset_verify_apply" not in tools
        assert not task_target_retryable(name, args)
    asyncio.run(run())


@pytest.mark.parametrize("parameters", [
    {"paths": ["Assets"], "mode": "unknown"},
    {"paths": ["Assets"], "mode": "sprite_replacement"},
    {"paths": ["Assets"], "mode": "sprite_replacement", "source": SOURCE, "target": SOURCE},
    {"paths": ["Assets"], "recursive": "true"},
    {"paths": ["Assets/../Elsewhere"]},
    {"paths": ["Assets"], "retry": True},
])
def test_asset_verify_invalid_parameters_never_dispatch(parameters):
    async def run():
        s, calls = service()
        result = await s.assetprobe_asset_verify("verify-original", "current", parameters)
        assert not result.ok and result.error.code == "ASSETPROBE_INVALID_REQUEST" and not calls
    asyncio.run(run())


@pytest.mark.parametrize("family,args,expected", [
    ("asset_create", {"template_id": "material", "template_version": "1", "asset_path": "Assets/New.mat",
                      "parameters": {"shader": "Universal Render Pipeline/Lit"}},
                     {"templateId": "material", "templateVersion": "1", "assetPath": "Assets/New.mat",
                      "parametersJson": '{"shader": "Universal Render Pipeline/Lit"}'}),
    ("asset_copy", {"mappings": [{"sourceGuid": GUID, "targetPath": "Assets/Copy"}]},
                   {"mappings": [{"sourceGuid": GUID, "targetPath": "Assets/Copy"}]}),
    ("asset_move", {"mappings": [{"sourceGuid": GUID, "targetPath": "Assets/Moved"}]},
                   {"mappings": [{"sourceGuid": GUID, "targetPath": "Assets/Moved"}]}),
    ("asset_delete", {"asset_guids": [GUID]}, {"assetGuids": [GUID]}),
    ("asset_reimport", {"asset_guids": [GUID]}, {"assetGuids": [GUID]}),
    ("atlas_pack", {"atlas_guids": [GUID], "build_target": "StandaloneWindows64"},
                   {"atlasGuids": [GUID], "buildTarget": "StandaloneWindows64"}),
    ("project_action", {"action_id": "project.export", "action_version": "2", "parameters": {"nested": {"count": 2}}},
                       {"actionId": "project.export", "actionVersion": "2", "parametersJson": '{"nested": {"count": 2}}'}),
])
def test_typed_family_dispatches_one_frozen_operation_and_no_python_resource_loop(family, args, expected):
    async def run():
        s, calls = service()
        response = await getattr(s, "assetprobe_" + family + "_preview")("original", "current", **args)
        assert response.ok and len(calls) == 1
        command, payload = calls[0]
        assert command == "assetprobe.operations.preview"
        assert payload["requestId"] == "original" and payload["operationId"] == family
        assert payload["serverLifecycleId"] == payload["expectedServerLifecycleId"] == "current"
        assert json.loads(payload["parametersJson"]) == expected
    asyncio.run(run())


@pytest.mark.parametrize("family,parameters", [
    ("asset_copy", {"mappings": []}),
    ("asset_move", {"mappings": [{"sourceGuid": GUID, "targetPath": "Assets/../Elsewhere"}]}),
    ("asset_copy", {"mappings": [{"sourceGuid": GUID, "targetPath": "Assets/Copy", "overwrite": True}]}),
    ("asset_delete", {"assetGuids": ["unknown"]}),
    ("asset_reimport", {"assetGuids": [GUID], "retry": True}),
    ("atlas_pack", {"atlasGuids": [GUID]}),
    ("asset_create", {"templateId": "material", "templateVersion": "1", "assetPath": "Packages/Thing.mat"}),
    ("project_action", {"actionId": "export", "actionVersion": "1", "methodName": "Anything"}),
    ("project_action", {"actionId": "export", "actionVersion": "1", "parameters": {"value": float("nan")}}),
])
def test_invalid_typed_parameters_rejected_before_dispatch(family, parameters):
    async def run():
        s, calls = service()
        response = await s._assetprobe_typed_preview(family, "original", "current", parameters)
        assert not response.ok and response.error.code == "ASSETPROBE_INVALID_REQUEST"
        assert not calls
    asyncio.run(run())


def test_generic_apply_has_only_frozen_plan_identity_and_never_probes_after_failure():
    async def run():
        original = fail("wire", "SAVE_FAILED", "file may have changed", {"fileMayHaveChanged": True})
        s, calls = service(original)
        response = await s.assetprobe_operation_apply("apply", "current", "plan", "token")
        assert response is original
        assert calls == [("assetprobe.operations.apply", {"requestId": "apply", "expectedServerLifecycleId": "current",
            "serverLifecycleId": "current", "planId": "plan", "token": "token"})]
        s.server.state.lifecycle_id = "replacement"
        response = await s.assetprobe_operation_apply("apply", "current", "plan", "token")
        assert response.error.code == "ASSETPROBE_SERVER_LIFETIME_MISMATCH" and len(calls) == 1
    asyncio.run(run())


def test_public_family_schemas_do_not_accept_raw_dispatch_or_flow_authorization():
    tools = {tool.name: tool for tool in asyncio.run(runtime.mcp.list_tools())}
    s, calls = service()
    name = "unity_assetprobe_asset_copy_preview"
    method = s.assetprobe_asset_copy_preview
    arguments = {"requestId": "original", "expectedServerLifecycleId": "current",
        "mappings": [{"sourceGuid": GUID, "targetPath": "Assets/Copy"}]}
    normalized, error = _normalize_proxy_arguments(method, arguments, name)
    assert error is None and normalized["mappings"] == arguments["mappings"]
    for key in ("operationId", "parametersJson", "runId", "authorization", "retry"):
        _, error = _normalize_proxy_arguments(method, {**arguments, key: "untrusted"}, name)
        assert error["unknownArguments"] == [key]
    apply = REGISTRY.resolve("unity_assetprobe_operation_apply")
    assert apply.destructive and apply.requires_write_access and not apply.idempotent
    assert not task_target_retryable(name, arguments)
    assert set(tools["unity_assetprobe_operation_apply"].inputSchema["properties"]) == {
        "requestId", "expectedServerLifecycleId", "planId", "token"}
    assert "unity_assetprobe_asset_copy_apply" not in tools


@pytest.mark.parametrize("family,parameters", EDITING_INPUTS.items())
def test_editing_family_uses_exact_adapter_and_strict_public_parameters(family, parameters):
    async def run():
        s, calls = service()
        method = getattr(s, "assetprobe_" + family + "_preview")
        name = "unity_assetprobe_" + family + "_preview"
        public = {"requestId": "original", "expectedServerLifecycleId": "current", "parameters": parameters}
        args, error = _normalize_proxy_arguments(method, public, name)
        assert error is None
        assert (await method(**args)).ok and len(calls) == 1
        assert calls[0][1]["operationId"] == family
        wire = json.loads(calls[0][1]["parametersJson"])
        for field, value in parameters.items():
            if not isinstance(value, (dict, list)):
                assert wire[field] == value
        if family == "collider_trigger_off":
            assert wire["selectedItemIds"] == []
            assert wire["fields"] == parameters["fields"]
        elif family == "texture_importer":
            assert wire["changes"]["setReadWrite"] is False
            assert wire["platforms"][0]["setFormat"] is False
        elif family == "model_importer":
            assert wire["setReadWrite"] is False and wire["setImportAnimation"] is False
        elif family == "scene_reference_replace":
            assert wire["objectIds"] == parameters["objectIds"] and wire["propertyPaths"] == ["m_Sprite"]
            assert wire["mappings"] == [MAPPING]
        _, error = _normalize_proxy_arguments(method, {**public, "parameters": {**parameters, "retry": True}}, name)
        assert error is not None
        assert len(calls) == 1
    asyncio.run(run())


@pytest.mark.parametrize("family,args", [
    ("animation_sprite_replace", {"curves": [{"assetPath": "Assets/Clip.anim", "path": "", "typeName": "UnityEngine.SpriteRenderer", "propertyName": "m_Sprite"}], "mappings": [MAPPING]}),
    ("selectable_sprite_replace", {"targets": [{"assetPath": "Assets/UI.prefab", "objectId": "component-original", "states": ["pressedSprite"]}], "mappings": [MAPPING]}),
    ("tilemap_replace", {"targets": [{"objectId": "tilemap-original", "cells": [{"x": -1, "y": 2, "z": 0}]}], "mappings": [MAPPING]}),
])
def test_specialized_mapping_previews_preserve_explicit_binding_or_cell_scope(family, args):
    async def run():
        s, calls = service()
        result = await getattr(s, "assetprobe_" + family + "_preview")("original", "current", **args)
        assert result.ok and len(calls) == 1
        assert json.loads(calls[0][1]["parametersJson"]) == args
        duplicate = {**args, "mappings": [MAPPING, MAPPING]}
        result = await getattr(s, "assetprobe_" + family + "_preview")("original", "current", **duplicate)
        assert not result.ok and len(calls) == 1
    asyncio.run(run())


@pytest.mark.parametrize("family,parameters", [
    ("texture_importer", {"paths": ["Assets"], "changes": {"setMaxSize": True, "maxSize": 1000}}),
    ("texture_importer", {"paths": ["Assets"], "changes": {"compression": "Unknown"}}),
    ("model_importer", {"paths": ["Assets"], "materialImportMode": "Invalid"}),
    ("scene_save", {"scenePaths": ["Assets/Fixture.prefab"]}),
    ("scene_reference_replace", {"objectIds": ["component", "component"], "mappings": [MAPPING]}),
    ("scene_reference_replace", {"objectIds": ["component"], "mappings": [MAPPING, MAPPING]}),
    ("scene_reference_replace", {"objectIds": ["component"], "mappings": [MAPPING], "propertyPaths": ["m_Sprite", "m_Sprite"]}),
    ("scene_reference_replace", {"objectIds": ["component"], "mappings": [MAPPING], "fieldAdapter": "arbitrary"}),
    ("scene_save", {"scenePaths": ["Assets/Fixture.unity", "Assets/Fixture.unity"]}),
    ("component_edit", {"scope": "prefab", "action": "add", "componentType": "UnityEngine.BoxCollider", "targets": [{"objectId": "object-original"}]}),
    ("prefab_fields", {"paths": ["Assets"], "changes": {"setLayer": True, "layer": 32}}),
    ("reference_replace", {"paths": ["Assets"], "fieldAdapter": "arbitraryField", "mappings": [MAPPING]}),
    ("animation_sprite_replace", {"curves": [{"assetPath": "Assets/Model.fbx", "path": "", "typeName": "Renderer", "propertyName": "m_Sprite"}], "mappings": [MAPPING]}),
    ("selectable_sprite_replace", {"targets": [{"assetPath": "Assets/UI.prefab", "objectId": "component", "states": ["pressedSprite", "pressedSprite"]}], "mappings": [MAPPING]}),
    ("tilemap_replace", {"targets": [{"objectId": "tilemap", "cells": [{"x": 1, "y": 2, "z": 3}, {"x": 1, "y": 2, "z": 3}]}], "mappings": [MAPPING]}),
])
def test_typed_boundaries_do_not_turn_unsupported_values_into_generic_reflection(family, parameters):
    with pytest.raises((ValidationError, ValueError)):
        parameters_json(family, parameters)


def test_collider_explicit_fields_cannot_target_unrelated_properties():
    with pytest.raises(ValidationError):
        parameters_json("collider_trigger_off", {"paths": ["Assets"], "fields": [FIELD]})
    assert json.loads(parameters_json("collider_trigger_off", {"paths": ["Assets"]}))["fields"] is None


def test_scene_reference_null_and_empty_field_selection_remain_distinct():
    value = {"objectIds": ["scene-original"], "mappings": [MAPPING]}
    assert json.loads(parameters_json("scene_reference_replace", value))["propertyPaths"] is None
    assert json.loads(parameters_json("scene_reference_replace", {**value, "propertyPaths": []}))["propertyPaths"] == []
