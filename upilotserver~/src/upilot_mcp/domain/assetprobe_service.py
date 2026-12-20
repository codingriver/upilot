"""Stateless AssetProbe dispatch. Unity owns scans, deduplication and deadlines."""
from __future__ import annotations

import asyncio
import logging

from pydantic import TypeAdapter, ValidationError

from ..assetprobe_contract import (AuditScanRequest, AuditResultsRequest, canonical_scan_id,
    SpriteReplacePreviewRequest, SpriteReplaceApplyRequest, AssetOperationQuery, AssetOperationResultsRequest, OperationIdentity)
from ..asset_operation_contract import parameters_json
from ..protocol import new_id, now_ms
from ..responses import fail

logger = logging.getLogger(__name__)


def _invalid(request_id: str, error: Exception, field: str = "scanId"):
    # Pydantic's formatted error includes input values; return locations/messages only.
    errors = ([{"path": ".".join(map(str, item["loc"])), "message": item["msg"]}
               for item in error.errors(include_url=False, include_input=False)]
              if isinstance(error, ValidationError) else [{"path": field, "message": str(error)}])
    return fail(request_id, "ASSETPROBE_INVALID_REQUEST", "AssetProbe request validation failed.", {"errors": errors})


def _identity(server) -> tuple:
    session = getattr(getattr(server, "session_manager", None), "active", None)
    return (server.state.lifecycle_id, getattr(server.state, "_project_path", ""),
            getattr(session, "session_id", ""), id(session))


async def observe_assetprobe_capabilities(owner) -> dict:
    """Bounded, identity-bound observation; never starts/enables/repairs the plugin."""
    result = {"protocolVersion": 1, "observationStatus": "unknown", "compiled": None,
              "enabled": None, "callableNow": False, "reason": "ASSETPROBE_CAPABILITY_UNKNOWN",
              "observedAtUtcMs": 0, "supportedAudits": []}
    if not owner.server.is_ready():
        result.update(observationStatus="unavailable", reason="UNITY_NOT_CONNECTED")
        return result
    identity = _identity(owner.server)
    try:
        response = await asyncio.wait_for(owner.dispatcher.call(new_id("req"), "assetprobe.status", {"scanId": ""}, timeout_ms=5000), 5)
        if identity != _identity(owner.server) or not owner.server.is_ready():
            result["reason"] = "ASSETPROBE_CAPABILITY_IDENTITY_CHANGED"
        elif not response.ok:
            code = response.error.code if response.error else "ASSETPROBE_CAPABILITY_UNKNOWN"
            if code == "COMMAND_NOT_FOUND":
                result.update(observationStatus="unavailable", compiled=False, reason="ASSETPROBE_MODULE_UNAVAILABLE")
            else:
                result["reason"] = code
        else:
            data = response.data or {}
            contract = data.get("assetProbe", data)
            if (not isinstance(contract, dict) or type(contract.get("protocolVersion")) is not int
                    or contract["protocolVersion"] != 1
                    or any(type(contract.get(field)) is not bool for field in ("compiled", "enabled", "callableNow"))
                    or not isinstance(contract.get("supportedAudits"), list)):
                result["reason"] = "ASSETPROBE_CAPABILITY_CONTRACT_INVALID"
            else:
                result.update(contract, observationStatus="observed", observedAtUtcMs=now_ms())
                result["callableNow"] = bool(contract["compiled"] and contract["enabled"] and contract["callableNow"])
        result["identity"] = {"serverLifecycleId": identity[0], "projectPath": identity[1], "bridgeSessionId": identity[2]}
    except asyncio.TimeoutError:
        result["reason"] = "ASSETPROBE_CAPABILITY_TIMEOUT"
        logger.error("AssetProbe capability observation exceeded its fixed five-second budget.")
    except Exception:
        result["reason"] = "ASSETPROBE_CAPABILITY_QUERY_FAILED"
        logger.exception("AssetProbe capability observation failed.")
    return result


class AssetProbeDomainService:
    async def assetprobe_asset_verify(self, request_id: str, expected_server_lifecycle_id: str, parameters: dict):
        return await self._assetprobe_typed_preview("asset_verify", request_id, expected_server_lifecycle_id, parameters)

    async def _assetprobe_typed_preview(self, operation_id: str, request_id: str,
                                       expected_server_lifecycle_id: str, parameters: dict):
        call_id = new_id("req")
        try:
            # Reuse strict identities without accepting a caller-selected arbitrary operation ID.
            identity = TypeAdapter(OperationIdentity)
            payload = {"requestId": identity.validate_python(request_id),
                "expectedServerLifecycleId": identity.validate_python(expected_server_lifecycle_id),
                "operationId": operation_id, "parametersJson": parameters_json(operation_id, parameters)}
        except (ValueError, ValidationError) as error:
            return _invalid(call_id, error, "parameters")
        return await self._assetprobe_generic_dispatch(call_id, "preview", payload)

    async def assetprobe_operation_apply(self, request_id: str, expected_server_lifecycle_id: str,
                                        plan_id: str, token: str):
        call_id = new_id("req")
        try:
            payload = SpriteReplaceApplyRequest(requestId=request_id, expectedServerLifecycleId=expected_server_lifecycle_id,
                planId=plan_id, token=token).model_dump()
        except (ValueError, ValidationError) as error:
            return _invalid(call_id, error)
        return await self._assetprobe_generic_dispatch(call_id, "apply", payload)

    async def _assetprobe_generic_dispatch(self, call_id, action, payload):
        lifetime = self.server.state.lifecycle_id
        if payload["expectedServerLifecycleId"] != lifetime:
            return fail(call_id, "ASSETPROBE_SERVER_LIFETIME_MISMATCH", "The operation was not dispatched: Server lifetime changed.",
                {"requestId": payload["requestId"], "started": False, "serverLifecycleId": lifetime})
        payload["serverLifecycleId"] = lifetime
        return await self.dispatcher.call(call_id, "assetprobe.operations." + action, payload)

    async def assetprobe_asset_create_preview(self, request_id: str, expected_server_lifecycle_id: str,
            template_id: str, template_version: str, asset_path: str, parameters: dict | None = None):
        return await self._assetprobe_typed_preview("asset_create", request_id, expected_server_lifecycle_id,
            {"templateId": template_id, "templateVersion": template_version, "assetPath": asset_path,
             "parameters": {} if parameters is None else parameters})

    async def assetprobe_asset_copy_preview(self, request_id: str, expected_server_lifecycle_id: str, mappings: list[dict]):
        return await self._assetprobe_typed_preview("asset_copy", request_id, expected_server_lifecycle_id, {"mappings": mappings})

    async def assetprobe_asset_move_preview(self, request_id: str, expected_server_lifecycle_id: str, mappings: list[dict]):
        return await self._assetprobe_typed_preview("asset_move", request_id, expected_server_lifecycle_id, {"mappings": mappings})

    async def assetprobe_asset_delete_preview(self, request_id: str, expected_server_lifecycle_id: str, asset_guids: list[str]):
        return await self._assetprobe_typed_preview("asset_delete", request_id, expected_server_lifecycle_id, {"assetGuids": asset_guids})

    async def assetprobe_asset_reimport_preview(self, request_id: str, expected_server_lifecycle_id: str, asset_guids: list[str]):
        return await self._assetprobe_typed_preview("asset_reimport", request_id, expected_server_lifecycle_id, {"assetGuids": asset_guids})

    async def assetprobe_atlas_pack_preview(self, request_id: str, expected_server_lifecycle_id: str,
                                         atlas_guids: list[str], build_target: str):
        return await self._assetprobe_typed_preview("atlas_pack", request_id, expected_server_lifecycle_id,
            {"atlasGuids": atlas_guids, "buildTarget": build_target})

    async def assetprobe_project_action_preview(self, request_id: str, expected_server_lifecycle_id: str,
            action_id: str, action_version: str, parameters: dict | None = None):
        return await self._assetprobe_typed_preview("project_action", request_id, expected_server_lifecycle_id,
            {"actionId": action_id, "actionVersion": action_version, "parameters": {} if parameters is None else parameters})

    async def assetprobe_animation_sprite_replace_preview(self, request_id: str, expected_server_lifecycle_id: str,
                                                         curves: list[dict], mappings: list[dict]):
        return await self._assetprobe_typed_preview("animation_sprite_replace", request_id, expected_server_lifecycle_id,
            {"curves": curves, "mappings": mappings})

    async def assetprobe_selectable_sprite_replace_preview(self, request_id: str, expected_server_lifecycle_id: str,
                                                          targets: list[dict], mappings: list[dict]):
        return await self._assetprobe_typed_preview("selectable_sprite_replace", request_id, expected_server_lifecycle_id,
            {"targets": targets, "mappings": mappings})

    async def assetprobe_tilemap_replace_preview(self, request_id: str, expected_server_lifecycle_id: str,
                                               targets: list[dict], mappings: list[dict]):
        return await self._assetprobe_typed_preview("tilemap_replace", request_id, expected_server_lifecycle_id,
            {"targets": targets, "mappings": mappings})

    async def assetprobe_prefab_fields_preview(self, request_id: str, expected_server_lifecycle_id: str, parameters: dict):
        return await self._assetprobe_typed_preview("prefab_fields", request_id, expected_server_lifecycle_id, parameters)

    async def assetprobe_collider_trigger_off_preview(self, request_id: str, expected_server_lifecycle_id: str, parameters: dict):
        return await self._assetprobe_typed_preview("collider_trigger_off", request_id, expected_server_lifecycle_id, parameters)

    async def assetprobe_reference_replace_preview(self, request_id: str, expected_server_lifecycle_id: str, parameters: dict):
        return await self._assetprobe_typed_preview("reference_replace", request_id, expected_server_lifecycle_id, parameters)

    async def assetprobe_prefab_override_preview(self, request_id: str, expected_server_lifecycle_id: str, parameters: dict):
        return await self._assetprobe_typed_preview("prefab_override", request_id, expected_server_lifecycle_id, parameters)

    async def assetprobe_missing_reference_preview(self, request_id: str, expected_server_lifecycle_id: str, parameters: dict):
        return await self._assetprobe_typed_preview("missing_reference", request_id, expected_server_lifecycle_id, parameters)

    async def assetprobe_missing_script_preview(self, request_id: str, expected_server_lifecycle_id: str, parameters: dict):
        return await self._assetprobe_typed_preview("missing_script", request_id, expected_server_lifecycle_id, parameters)

    async def assetprobe_scene_fields_preview(self, request_id: str, expected_server_lifecycle_id: str, parameters: dict):
        return await self._assetprobe_typed_preview("scene_fields", request_id, expected_server_lifecycle_id, parameters)

    async def assetprobe_scene_reference_replace_preview(self, request_id: str, expected_server_lifecycle_id: str, parameters: dict):
        return await self._assetprobe_typed_preview("scene_reference_replace", request_id, expected_server_lifecycle_id, parameters)

    async def assetprobe_scene_save_preview(self, request_id: str, expected_server_lifecycle_id: str, parameters: dict):
        return await self._assetprobe_typed_preview("scene_save", request_id, expected_server_lifecycle_id, parameters)

    async def assetprobe_component_edit_preview(self, request_id: str, expected_server_lifecycle_id: str, parameters: dict):
        return await self._assetprobe_typed_preview("component_edit", request_id, expected_server_lifecycle_id, parameters)

    async def assetprobe_texture_importer_preview(self, request_id: str, expected_server_lifecycle_id: str, parameters: dict):
        return await self._assetprobe_typed_preview("texture_importer", request_id, expected_server_lifecycle_id, parameters)

    async def assetprobe_texture_platform_clear_preview(self, request_id: str, expected_server_lifecycle_id: str, parameters: dict):
        return await self._assetprobe_typed_preview("texture_platform_clear", request_id, expected_server_lifecycle_id, parameters)

    async def assetprobe_model_importer_preview(self, request_id: str, expected_server_lifecycle_id: str, parameters: dict):
        return await self._assetprobe_typed_preview("model_importer", request_id, expected_server_lifecycle_id, parameters)

    async def assetprobe_operations_catalog(self):
        return await self.dispatcher.call(new_id("req"), "assetprobe.operations.catalog", {})

    async def assetprobe_operation_status(self, task_id_or_request_id: str):
        return await self._assetprobe_operation_query("status", AssetOperationQuery,
            {"taskIdOrRequestId": task_id_or_request_id})

    async def assetprobe_operation_results(self, task_id_or_request_id: str, offset: int = 0, limit: int = 100):
        return await self._assetprobe_operation_query("results", AssetOperationResultsRequest,
            {"taskIdOrRequestId": task_id_or_request_id, "offset": offset, "limit": limit})

    async def assetprobe_operation_cancel(self, task_id_or_request_id: str):
        return await self._assetprobe_operation_query("cancel", AssetOperationQuery,
            {"taskIdOrRequestId": task_id_or_request_id})

    async def _assetprobe_operation_query(self, action, model, args):
        request_id = new_id("req")
        try:
            payload = model.model_validate(args).model_dump()
        except (ValueError, ValidationError) as error:
            return _invalid(request_id, error)
        return await self.dispatcher.call(request_id, "assetprobe.operations." + action, payload)

    async def assetprobe_sprite_replace_preview(self, request_id: str, expected_server_lifecycle_id: str,
            source: dict, target: dict, paths: list[str], recursive: bool = True, include_inactive: bool = True,
            include_sprite_renderer: bool = True, include_image: bool = True, selected_item_ids: list[str] | None = None):
        return await self._assetprobe_sprite_replace("preview", SpriteReplacePreviewRequest, {
            "requestId": request_id, "expectedServerLifecycleId": expected_server_lifecycle_id,
            "source": source, "target": target, "paths": paths, "recursive": recursive,
            "includeInactive": include_inactive, "includeSpriteRenderer": include_sprite_renderer,
            "includeImage": include_image, "selectedItemIds": selected_item_ids})

    async def assetprobe_sprite_replace_apply(self, request_id: str, expected_server_lifecycle_id: str,
                                             plan_id: str, token: str):
        return await self._assetprobe_sprite_replace("apply", SpriteReplaceApplyRequest, {
            "requestId": request_id, "expectedServerLifecycleId": expected_server_lifecycle_id,
            "planId": plan_id, "token": token})

    async def _assetprobe_sprite_replace(self, action, model, args):
        call_id = new_id("req")
        try:
            payload = model.model_validate(args).model_dump()
        except (ValueError, ValidationError) as error:
            return _invalid(call_id, error)
        lifetime = self.server.state.lifecycle_id
        if payload["expectedServerLifecycleId"] != lifetime:
            return fail(call_id, "ASSETPROBE_SERVER_LIFETIME_MISMATCH",
                "The expected Server lifetime changed; this operation was not dispatched.",
                {"requestId": payload["requestId"], "started": False, "serverLifecycleId": lifetime})
        payload["serverLifecycleId"] = lifetime
        # Dispatch once. Unity owns the current-domain plan, consumed token and fixed deadline.
        # Failure returns directly: no automatic query, retry, fresh preview or reconstruction.
        return await self.dispatcher.call(call_id, "assetprobe.sprite_replace." + action, payload)

    async def assetprobe_scan(self, scan_id: str, expected_server_lifecycle_id: str, audit_type: str,
                             scope: dict, options: dict | None = None, rules: dict | None = None,
                             timeout_sec: int = 600):
        request_id = new_id("req")
        try:
            request = AuditScanRequest.model_validate({"scanId": scan_id,
                "expectedServerLifecycleId": expected_server_lifecycle_id, "auditType": audit_type,
                "scope": scope, "options": {} if options is None else options,
                "rules": {} if rules is None else rules, "timeoutSec": timeout_sec})
        except (ValueError, ValidationError) as error:
            return _invalid(request_id, error)
        lifetime = self.server.state.lifecycle_id
        if request.expectedServerLifecycleId != lifetime:
            return fail(request_id, "ASSETPROBE_SERVER_LIFETIME_MISMATCH",
                        "The original Server lifetime changed; this scan was not dispatched.",
                        {"scanId": request.scanId, "started": False, "serverLifecycleId": lifetime})
        payload = request.wire()
        payload["serverLifecycleId"] = lifetime
        # Exactly one dispatch. A lost receipt is observed by the original scanId.
        response = await self.dispatcher.call(request_id, "assetprobe.scan", payload)
        if not response.ok and response.error:
            response.error.detail = {**(response.error.detail or {}), "scanId": request.scanId,
                "nextAction": "Observe this scanId with unity_assetprobe_status; do not create a replacement scan."}
        return self._assetprobe_check_identity(response, request.scanId)

    async def assetprobe_status(self, scan_id: str = ""):
        request_id = new_id("req")
        try:
            if scan_id != "":
                scan_id = canonical_scan_id(scan_id)
        except (ValueError, TypeError) as error:
            return _invalid(request_id, error)
        response = await self.dispatcher.call(request_id, "assetprobe.status", {"scanId": scan_id})
        return self._assetprobe_check_identity(response, scan_id)

    async def assetprobe_results(self, scan_id: str, page_size: int = 200, view: str = "detail",
                                filters: dict | None = None, search: str = "", sort_by: str = "Default",
                                descending: bool = False, continuation_token: str = ""):
        request_id = new_id("req")
        try:
            request = AuditResultsRequest.model_validate({"scanId": scan_id, "pageSize": page_size,
                "view": view, "filters": {} if filters is None else filters, "search": search,
                "sortBy": sort_by, "descending": descending, "continuationToken": continuation_token})
        except (ValueError, ValidationError) as error:
            return _invalid(request_id, error)
        response = await self.dispatcher.call(request_id, "assetprobe.results", request.model_dump())
        return self._assetprobe_check_identity(response, request.scanId)

    async def assetprobe_cancel(self, scan_id: str):
        request_id = new_id("req")
        try:
            scan_id = canonical_scan_id(scan_id)
        except (ValueError, TypeError) as error:
            return _invalid(request_id, error)
        response = await self.dispatcher.call(request_id, "assetprobe.cancel", {"scanId": scan_id})
        return self._assetprobe_check_identity(response, scan_id)

    @staticmethod
    def _assetprobe_check_identity(response, scan_id):
        if response.ok and scan_id and (not isinstance(response.data, dict) or response.data.get("scanId") != scan_id):
            logger.error("AssetProbe reply did not match the requested scan identity.")
            return fail(response.request_id, "ASSETPROBE_IDENTITY_MISMATCH",
                        "AssetProbe returned an unexpected scan identity; no replay was attempted.", {"scanId": scan_id})
        return response
