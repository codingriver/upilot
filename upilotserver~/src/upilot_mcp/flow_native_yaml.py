"""Explicit native YAML /3 input adapter; Unity remains the only YAML parser/compiler."""
from __future__ import annotations
import base64
import hashlib
import json
from .protocol import new_id
from .responses import fail, ok

CONTRACT = "upilot.flow.yaml-import/3"
UI_CONTRACT = "upilot.flow.yaml-import/4"


async def import_flow_yaml(service, request: dict):
    if type(request) is dict and request.get("contract") == UI_CONTRACT:
        return await _import_ui_yaml(service, request)
    return await import_native_yaml(service, request)


def _source_bytes(source: object) -> bytes:
    if (type(source) is not dict or not {"sourcePath", "rawBase64", "expectedSha256"} <= set(source)
            or any(type(source.get(key)) is not str for key in ("sourcePath", "rawBase64", "expectedSha256"))
            or len(source["rawBase64"]) > 5592408):
        raise ValueError("FLOW_YAML_SOURCE_INVALID")
    raw = base64.b64decode(source["rawBase64"], validate=True)
    if (len(raw) > 4 * 1024 * 1024 or base64.b64encode(raw).decode("ascii") != source["rawBase64"]
            or hashlib.sha256(raw).hexdigest() != source["expectedSha256"]):
        raise ValueError("FLOW_YAML_SOURCE_HASH_MISMATCH")
    return raw


async def _import_ui_yaml(service, request: dict):
    request_id = new_id("req")
    try:
        if (set(request) != {"contract", "sources", "options"} or type(request["sources"]) is not list
                or not 1 <= len(request["sources"]) <= 1000 or type(request["options"]) is not dict):
            raise ValueError("FLOW_YAML_REQUEST_INVALID")
        sources = request["sources"]
        size = 0
        for source in sources:
            if type(source) is not dict or set(source) - {"sourcePath", "rawBase64", "expectedSha256", "externalData"}:
                raise ValueError("FLOW_YAML_SOURCE_INVALID")
            size += len(_source_bytes(source))
            if "externalData" in source:
                external = source["externalData"]
                if type(external) is not dict or set(external) != {"resolvedPath", "rawBase64", "expectedSha256"}:
                    raise ValueError("FLOW_YAML_EXTERNAL_DATA_INVALID")
                size += len(_source_bytes({"sourcePath": external["resolvedPath"],
                    "rawBase64": external["rawBase64"], "expectedSha256": external["expectedSha256"]}))
        if size > 4 * 1024 * 1024 or len({source["sourcePath"].casefold() for source in sources}) != len(sources):
            raise ValueError("FLOW_YAML_INPUT_LIMIT_OR_DUPLICATE")
        project = service._project_root().resolve()
        wire = json.dumps(request, ensure_ascii=False, allow_nan=False, separators=(",", ":"))
        if len(wire.encode("utf-8")) > 4 * 1024 * 1024 - 4096:
            raise ValueError("FLOW_YAML_INPUT_LIMIT")
        response = await service.dispatcher.call(request_id, "automation.flow.yaml.import",
            {"requestJson": wire}, timeout_ms=180000)
        if not response.ok:
            return response
        data = response.data
        if (type(data) is not dict or data.get("contract") != UI_CONTRACT or data.get("started") is not False
                or service._project_root().resolve() != project):
            raise ValueError("FLOW_YAML_RECEIPT_INVALID")
        if data.get("ok") is not True:
            return fail(request_id, "FLOW_YAML_REJECTED", "YAML failed parsing or semantic compilation.", data)
        receipts = data.get("sources")
        if (type(receipts) is not list or len(receipts) != len(sources)
                or type(data.get("flowValidation")) is not dict or data["flowValidation"].get("ok") is not True
                or data.get("emptySelection") is not False or data.get("selection") != request["options"].get("selection")):
            raise ValueError("FLOW_YAML_RECEIPT_INVALID")
        plan = json.loads(data["authoredPlanJson"])
        identities = [{"sourcePath": source["sourcePath"], "sha256": source["expectedSha256"]} for source in sources]
        source_hash = hashlib.sha256(json.dumps(identities, sort_keys=True, ensure_ascii=False,
                                                separators=(",", ":")).encode("utf-8")).hexdigest()
        if (type(plan) is not dict or plan.get("format") != "upilot.flow" or plan.get("schemaVersion") != 2
                or plan.get("source") != {"format": "upilot.flow.yaml-aggregate", "schemaVersion": "2", "sha256": source_hash}):
            raise ValueError("FLOW_YAML_PLAN_RECEIPT_INVALID")
        case_ids, selection_ids = [], []
        for source, receipt in zip(sources, receipts):
            if (type(receipt) is not dict or receipt.get("sourcePath") != source["sourcePath"]
                    or receipt.get("sourceSha256") != source["expectedSha256"]):
                raise ValueError("FLOW_YAML_SOURCE_RECEIPT_INVALID")
            normalized = json.loads(receipt["normalizedSourceJson"])
            rows = json.loads(receipt["frozenDataJson"])
            if (type(normalized) is not dict or normalized.get("contract") != "upilot.flow.yaml-normalized/1"
                    or normalized.get("sourcePath") != source["sourcePath"] or normalized.get("sourceSha256") != source["expectedSha256"]
                    or normalized.get("sourceText") != _source_bytes(source).decode("utf-8-sig")
                    or normalized.get("externalDataUnresolved") is not False or type(rows) is not list or not rows
                    or normalized.get("rows") != rows
                    or hashlib.sha256(receipt["frozenDataJson"].encode("utf-8")).hexdigest() != receipt.get("frozenDataSha256")):
                raise ValueError("FLOW_YAML_FROZEN_DATA_RECEIPT_INVALID")
            expected_external = source.get("externalData")
            observed_external = receipt.get("externalData")
            if expected_external is None:
                # JsonUtility emits the declared receipt object with empty fields, never JSON null.
                if (observed_external != {"resolvedPath": "", "rawSha256": "", "rawBase64": "", "byteLength": 0}
                        or normalized.get("externalData") is not None):
                    raise ValueError("FLOW_YAML_EXTERNAL_RECEIPT_INVALID")
            elif (type(observed_external) is not dict or observed_external != {
                    "resolvedPath": expected_external["resolvedPath"], "rawBase64": expected_external["rawBase64"],
                    "rawSha256": expected_external["expectedSha256"],
                    "byteLength": len(base64.b64decode(expected_external["rawBase64"], validate=True))}):
                raise ValueError("FLOW_YAML_EXTERNAL_RECEIPT_INVALID")
            elif (type(normalized.get("externalData")) is not dict
                    or normalized["externalData"].get("contract") != "upilot.flow.frozen-external-data/1"
                    or any(normalized["externalData"].get(key) != value for key, value in observed_external.items())):
                raise ValueError("FLOW_YAML_EXTERNAL_RECEIPT_INVALID")
            for field, collected in (("caseIds", case_ids), ("selectionIds", selection_ids)):
                values = receipt.get(field)
                if type(values) is not list or not values or any(type(value) is not str or not value for value in values):
                    raise ValueError("FLOW_YAML_SELECTION_RECEIPT_INVALID")
                collected.extend(values)
        if (len(case_ids) != len(set(case_ids)) or len(selection_ids) != len(set(selection_ids))
                or [case["caseId"] for case in plan["caseDefinitions"]] != case_ids
                or [row["selectionId"] for row in plan["selection"]] != selection_ids
                or any(row["caseId"] not in case_ids for row in plan["selection"])):
            raise ValueError("FLOW_YAML_SELECTION_RECEIPT_INVALID")
        return ok(request_id, data)
    except (ValueError, TypeError, KeyError):
        return fail(request_id, "FLOW_YAML_INVALID", "Current YAML contract or source receipt is invalid.", {"started": False})

async def import_native_yaml(service, request: dict):
    request_id = new_id("req")
    try:
        if (type(request) is not dict or set(request) != {"contract", "sourceFormat", "source"}
                or request["contract"] != CONTRACT or request["sourceFormat"] != "native-yaml"):
            raise ValueError("FLOW_NATIVE_YAML_CONTRACT_INVALID")
        source = request["source"]
        if type(source) is not dict or set(source) != {"sourcePath", "rawBase64", "expectedSha256"}:
            raise ValueError("FLOW_NATIVE_YAML_SOURCE_INVALID")
        if any(type(source[key]) is not str for key in source) or len(source["rawBase64"]) > 5592408:
            raise ValueError("FLOW_NATIVE_YAML_SOURCE_INVALID")
        raw = base64.b64decode(source["rawBase64"], validate=True)
        if (len(raw) > 4 * 1024 * 1024 or base64.b64encode(raw).decode("ascii") != source["rawBase64"]
                or hashlib.sha256(raw).hexdigest() != source["expectedSha256"]):
            raise ValueError("FLOW_YAML_SOURCE_HASH_MISMATCH")
        project = service._project_root().resolve()
        response = await service.dispatcher.call(request_id, "automation.flow.yaml.import", {
            "requestJson": json.dumps(request, ensure_ascii=False, separators=(",", ":"))}, timeout_ms=180000)
        if not response.ok:
            return response
        data = response.data
        if (type(data) is not dict or data.get("contract") != CONTRACT or data.get("sourceFormat") != "native-yaml"
                or data.get("started") is not False or data.get("sourceSha256") != source["expectedSha256"]
                or service._project_root().resolve() != project):
            return fail(request_id, "FLOW_NATIVE_YAML_RECEIPT_INVALID", "Native import identity/contract mismatch.", {"started": False})
        if data.get("ok") is not True:
            return fail(request_id, "FLOW_NATIVE_YAML_REJECTED", "Native YAML failed parsing or semantic compilation.", data)
        plan = json.loads(data["authoredPlanJson"])
        if (plan.get("source", {}).get("sha256") != source["expectedSha256"]
                or plan.get("source", {}).get("path") != source["sourcePath"] or not data.get("flowValidation", {}).get("ok")):
            raise ValueError("FLOW_NATIVE_YAML_RECEIPT_INVALID")
        return ok(request_id, data)
    except (ValueError, TypeError, KeyError) as error:
        return fail(request_id, "FLOW_NATIVE_YAML_INVALID", str(error), {"started": False})
