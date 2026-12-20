"""Current YAML inputs freeze exact bytes and never start business work."""
from __future__ import annotations

import asyncio
import base64
import copy
import hashlib
import json
from types import SimpleNamespace

from upilot_mcp.flow_native_yaml import import_flow_yaml
from upilot_mcp.responses import ok


def test_ui_yaml_import_preserves_sources_and_rejects_old_or_mismatched_receipts(tmp_path):
    raw = b"schemaVersion: 2\nname: smoke\nsteps: [{action: wait, duration: 0s}]\n"
    source = {"sourcePath": "smoke.yaml", "rawBase64": base64.b64encode(raw).decode(),
              "expectedSha256": hashlib.sha256(raw).hexdigest()}
    request = {"contract": "upilot.flow.yaml-import/4", "sources": [source], "options": {
        "configurationPolicy": "project-defaults", "runOptions": {},
        "selection": {"batchSize": 0, "batchOffset": 0, "totalAll": 1,
                      "selectedCount": 1, "hasMore": False, "nextOffset": 1}}}
    calls = []
    frozen = "[{}]"
    normalized = {"contract": "upilot.flow.yaml-normalized/1", "sourcePath": source["sourcePath"],
                  "sourceSha256": source["expectedSha256"], "sourceText": raw.decode(),
                  "rows": [{}], "externalDataUnresolved": False, "externalData": None}
    receipt = {"sourcePath": source["sourcePath"], "sourceSha256": source["expectedSha256"],
               "normalizedSourceJson": json.dumps(normalized), "frozenDataJson": frozen,
               "frozenDataSha256": hashlib.sha256(frozen.encode()).hexdigest(),
               "externalData": {"resolvedPath": "", "rawSha256": "", "rawBase64": "", "byteLength": 0},
               "caseIds": ["src_0000_case"], "selectionIds": ["src_0000_row"]}
    identities = [{"sourcePath": source["sourcePath"], "sha256": source["expectedSha256"]}]
    plan = {"format": "upilot.flow", "schemaVersion": 2, "source": {"format": "upilot.flow.yaml-aggregate",
            "schemaVersion": "2", "sha256": hashlib.sha256(json.dumps(identities, sort_keys=True,
            separators=(",", ":")).encode()).hexdigest()}, "caseDefinitions": [{"caseId": "src_0000_case"}],
            "selection": [{"caseId": "src_0000_case", "selectionId": "src_0000_row"}]}
    receipts = [copy.deepcopy(receipt)]

    async def dispatch(request_id, route, payload, **kwargs):
        calls.append(route)
        assert route == "automation.flow.yaml.import"
        assert json.loads(payload["requestJson"]) == request
        return ok(request_id, {"contract": request["contract"], "ok": True, "started": False,
                               "sources": copy.deepcopy(receipts), "flowValidation": {"ok": True},
                               "emptySelection": False, "selection": request["options"]["selection"],
                               "authoredPlanJson": json.dumps(plan)})

    service = SimpleNamespace(_project_root=lambda: tmp_path, dispatcher=SimpleNamespace(call=dispatch))
    result = asyncio.run(import_flow_yaml(service, request))
    assert result.ok and len(calls) == 1
    for field, invalid in (("sourceSha256", "0" * 64), ("frozenDataSha256", "0" * 64),
                           ("selectionIds", ["other"]), ("normalizedSourceJson", "{}"), ("externalData", None)):
        receipts[0] = {**receipt, field: invalid}
        assert not asyncio.run(import_flow_yaml(service, request)).ok, field
    for contract in ("upilot.flow.yaml-import/1", "upilot.flow.yaml-import/2"):
        old = {**request, "contract": contract}
        assert not asyncio.run(import_flow_yaml(service, old)).ok
    assert len(calls) == 6, "Old requests must be rejected before dispatch."


def test_flow_control_uses_exact_current_owner_and_command():
    from upilot_mcp.domain.test_service import TestDomainService

    calls = []

    async def dispatch(request_id, route, payload, **kwargs):
        calls.append((route, payload))
        return ok(request_id, {"pendingCommit": True})

    service = SimpleNamespace(dispatcher=SimpleNamespace(call=dispatch))
    result = asyncio.run(TestDomainService.flow_control(service, "operation", "run", "command", "SingleStep"))
    assert result.ok
    assert calls == [("automation.flow.control", {"operationId": "operation", "runId": "run",
                                                "commandId": "command", "command": "SingleStep"})]
    assert not asyncio.run(TestDomainService.flow_control(service, "", "run", "command", "Resume")).ok
    assert len(calls) == 1
