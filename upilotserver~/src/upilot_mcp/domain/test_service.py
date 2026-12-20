from __future__ import annotations

from ..output_paths import ACCEPTANCE_REPORTS, output_path
from ..output_retention import record_output
from ..queue_audit import audited, observed_test
from ..flow_journal import journal_request

import asyncio
import base64
import binascii
import hashlib
import hmac
import json
import os
import secrets
import zlib
from dataclasses import replace
from pathlib import Path

from ..config import CONFIG, refresh_config_if_changed
from ..console_evidence import begin_console_evidence, finish_console_evidence
from ..automation_authorization import authorization_status, has_scope
from ..models import ToolResponse
from ..protocol import new_id, now_ms
from ..responses import fail, ok
from ..source_identity import IMPORT_INPUT_SUFFIXES, acceptance_import_inputs, diff_acceptance_import_inputs, source_identity
from ..test_job_context import TEST_JOB_CONTEXT, TEST_RUN_REPORT_CONTEXT, checkpoint
from ..user_settings import SCENE_POLICY_CONTEXT, capture_scene_policy

_TEST_RESULT_CURSOR_KEY = secrets.token_bytes(32)
# A local, lossless test.results transport only; the Bridge frame limit remains
# 4 MiB. Bound decompression independently from compressed input size.
_TEST_RESULT_MAX_DECODED_BYTES = 64 * 1024 * 1024


def _decode_test_result_transfer(data: dict, run_guid: str) -> dict:
    if "resultEncoding" not in data:
        return data  # Small current results use the uncompressed transport.
    size = data.get("uncompressedBytes")
    encoded = data.get("compressedResult")
    if (data.get("resultEncoding") != "gzip+base64"
            or type(size) is not int or not 0 < size <= _TEST_RESULT_MAX_DECODED_BYTES
            or not isinstance(encoded, str) or len(encoded) > 4 * 1024 * 1024):
        raise ValueError("Unsupported or out-of-bounds test result transfer.")
    compressed = base64.b64decode(encoded, validate=True)
    decoder = zlib.decompressobj(16 + zlib.MAX_WBITS)
    raw = decoder.decompress(compressed, size + 1)
    if (len(raw) != size or not decoder.eof
            or decoder.unconsumed_tail or decoder.unused_data):
        raise ValueError("Incomplete, oversized or trailing test result transfer.")
    result = json.loads(raw.decode("utf-8"))
    if (not isinstance(result, dict) or not isinstance(result.get("runGuid"), str)
            or not isinstance(result.get("results"), list) or not isinstance(result.get("events"), list)
            or (run_guid and result["runGuid"] != run_guid)):
        raise ValueError("Test result transfer shape or run identity mismatch.")
    return result


_TEST_SUMMARY_MAX_BYTES = 8192
_TEST_SUMMARY_SCALARS = """
serviceLifecycleId resultStreamVersion runGuid originatingRequestId originatingCommandId
operationId status phase testMode currentTest startedAt lastProgressAt isRunning
cancelRequested cancelAccepted cancelAttemptCount stopRequestedAt stoppingAt cleanupStartedAt
endedAt cleanupPending forceStopAttempted forceStopSucceeded forceStopError
cleanupAttemptDeadlineAt cleanupResourcesReleased total passed failed skipped
completedLeafCount passedSoFar failedSoFar skippedSoFar lastCompletedTest firstFailure
intermediate noTests discoveryStatus selectionDomain selectionSnapshotId
expectedSelectionDomain expectedSelectionSnapshotId discoveredCount matchedCount
outcomeStatus cleanupStatus cleanupSucceeded resultAuthoritative terminalReason
firstProgressDeadlineAt firstProgressObserved suspectedStuck watchdogState failureSignature
nextAction snapshotSequence persistenceError cancelBinding runnerState recoveryDiagnostic
callbackDomain terminal authoritative
""".split()
_TEST_SUMMARY_IDENTITIES = {
    "serviceLifecycleId", "runGuid", "originatingRequestId", "originatingCommandId",
    "operationId", "selectionDomain", "selectionSnapshotId", "expectedSelectionDomain",
    "expectedSelectionSnapshotId", "callbackDomain", "sessionId", "captureSessionId",
}
_TEST_SUMMARY_ARRAYS = (
    "results", "events", "selectors", "selectedLeafIdentities", "discoveredAssemblies",
    "cleanupErrors", "cleanupErrorHistory", "unresolvedResources", "consolePhases",
)


def _project_test_console_evidence(response: ToolResponse) -> ToolResponse:
    """只在响应副本汇总覆盖，不回写持久化的原始范围证据。

    当前范围与阶段证据独立。已有阶段取最弱覆盖
    （complete < pending < partial < unavailable），不补造可选阶段，
    也不根据 Console 覆盖推断测试 outcome。
    """
    if not response.ok or not isinstance(response.data, dict):
        return response
    data = response.data
    evidence = data.get("consoleEvidence")
    phases = data.get("consolePhases")
    if not isinstance(evidence, dict) and not isinstance(phases, list):
        return response
    evidence = dict(evidence) if isinstance(evidence, dict) else {}
    if isinstance(phases, list):
        evidence["phases"] = phases
    ranks = {"complete": 0, "pending": 1, "partial": 2, "unavailable": 3}

    def scope(coverage, reason, fallback):
        coverage = coverage if isinstance(coverage, str) and coverage in ranks else "partial"
        reason = reason if isinstance(reason, str) else ""
        if reason and coverage == "complete":
            coverage = "partial"
        if not reason and coverage in {"partial", "unavailable"}:
            reason = fallback
        return coverage, reason

    range_coverage, range_reason = scope(
        evidence.get("rangeCoverage", evidence.get("coverage", "unavailable")),
        evidence.get("rangeGapReason", evidence.get("gapReason", "")),
        "range_coverage_unverified",
    )
    phases = evidence.get("phases")
    if isinstance(phases, list) and phases:
        facts = [scope(p.get("coverage"), p.get("gapReason"), "phase_coverage_unverified")
                 if isinstance(p, dict) and isinstance(p.get("phase"), str) and p["phase"]
                 else ("partial", "phase_coverage_unverified") for p in phases]
        phase_coverage = max((c for c, _ in facts), key=ranks.__getitem__)
        phase_reason = ";".join(dict.fromkeys(r for _, reason in facts for r in reason.split(";") if r))
        coverage_scope = "range_and_reported_phases"
    elif ("phases" not in evidence and "rangeCoverage" in evidence
          and evidence.get("coverageScope") == "range_and_reported_phases"):
        # 摘要没有阶段数组，保留已汇总事实，避免二次投影把汇总误当原始范围。
        phase_coverage, phase_reason = scope(
            evidence.get("phaseCoverage"), evidence.get("phaseGapReason"), "phase_coverage_unverified")
        coverage_scope = "range_and_reported_phases"
    else:
        phase_coverage, phase_reason = "unavailable", "phase_evidence_unavailable"
        coverage_scope = "range"
    coverage = range_coverage
    gap_reason = range_reason
    if coverage_scope == "range_and_reported_phases":
        coverage = max((range_coverage, phase_coverage), key=ranks.__getitem__)
        gap_reason = ";".join(dict.fromkeys(
            r for reason in (range_reason, phase_reason) for r in reason.split(";") if r))
    evidence.update(coverage=coverage, gapReason=gap_reason, coverageScope=coverage_scope,
                    rangeCoverage=range_coverage, rangeGapReason=range_reason,
                    phaseCoverage=phase_coverage, phaseGapReason=phase_reason)
    return replace(response, data={**data, "consoleEvidence": evidence})


def _test_summary(response: ToolResponse) -> ToolResponse:
    """A final, local data projection; never mutate durable/Bridge results.

    Byte accounting uses the public payload's UTF-8 JSON spacing, not the
    compressed Bridge frame or the MCP envelope. Missing facts stay missing.
    """
    if not response.ok or not isinstance(response.data, dict):
        return response
    response = _project_test_console_evidence(response)
    source = response.data
    summary = {key: source[key] for key in _TEST_SUMMARY_SCALARS
               if key in source and (source[key] is None or isinstance(source[key], (str, bool, int, float)))}
    summary["arrayCounts"] = {key: len(source[key]) for key in _TEST_SUMMARY_ARRAYS
                              if isinstance(source.get(key), list)}
    evidence = source.get("consoleEvidence")
    if isinstance(evidence, dict):
        summary["consoleEvidence"] = {key: evidence[key] for key in (
            "coverage", "gapReason", "source", "sessionId", "captureSessionId",
            "fromSequence", "toSequence", "relation", "attribution",
            "coverageScope", "rangeCoverage", "rangeGapReason", "phaseCoverage", "phaseGapReason",
        ) if key in evidence and (evidence[key] is None or isinstance(evidence[key], (str, bool, int, float)))}
    # Disposition may contain positive cleanup facts not present at the top level.
    disposition = source.get("disposition")
    if isinstance(disposition, dict):
        summary["disposition"] = {key: value for key, value in disposition.items()
                                  if key in {"outcomeStatus", "cleanupStatus", "cleanupSucceeded",
                                             "resultAuthoritative", "terminal", "terminalReason"}
                                  and (value is None or isinstance(value, (str, bool, int, float)))}
    summary.update(detailLevel="summary", summaryMaxBytes=_TEST_SUMMARY_MAX_BYTES,
                   summaryBytes=0, summaryTruncated=True,
                   fullResultAvailable=True)
    # Bound explanatory strings, not run/selection identities. The latter must
    # either fit unchanged or fail explicitly, never masquerade as another run.
    truncated = []
    for cap in (512, 128, 32):
        for container in (summary, summary.get("consoleEvidence", {}), summary.get("disposition", {})):
            for key, value in list(container.items()):
                if key not in _TEST_SUMMARY_IDENTITIES and isinstance(value, str) and len(value) > cap:
                    container[key] = value[:cap]
                    if key not in truncated:
                        truncated.append(key)
        summary["truncatedFields"] = truncated
        # The byte receipt includes itself; converge when its decimal width changes.
        for _ in range(4):
            measured = len(json.dumps(summary, ensure_ascii=False).encode("utf-8"))
            if measured == summary["summaryBytes"]:
                break
            summary["summaryBytes"] = measured
        if summary["summaryBytes"] <= _TEST_SUMMARY_MAX_BYTES:
            return replace(response, data=summary)
    return fail(response.request_id, "TEST_SUMMARY_IDENTITY_TOO_LARGE",
                "The unchanged run/selection identities exceed the summary budget; request detailLevel=full.",
                {"summaryMaxBytes": _TEST_SUMMARY_MAX_BYTES, "sideEffectsMayHaveOccurred": False},
                context=response.context, timing=response.timing)


def _test_detail_error(request_id: str, detail_level: str, cursor: str = "") -> ToolResponse | None:
    if detail_level not in ("summary", "full"):
        return fail(request_id, "TEST_DETAIL_LEVEL_INVALID", "detailLevel must be summary or full.",
                    {"sideEffectsMayHaveOccurred": False})
    if detail_level == "summary" and cursor:
        return fail(request_id, "TEST_DETAIL_CURSOR_CONFLICT", "summary cannot be combined with cursor; use cursor alone.",
                    {"sideEffectsMayHaveOccurred": False})
    return None


def _response_summary(response: ToolResponse) -> dict:
    return {
        "ok": response.ok, "data": response.data or {},
        "error": ({"code": response.error.code, "message": response.error.message, "detail": response.error.detail} if response.error else None),
    }


def _latest_acceptance_import_input_mtime_ms(source_root: Path, project: Path) -> int:
    """Return the newest importer-sensitive input timestamp without asking Unity to import it."""
    candidates = []
    for folder in (source_root / "Editor", source_root / "Runtime", source_root / "Tests", project / "Assets", project / "Packages"):
        if folder.is_dir():
            candidates.extend(
                path for path in folder.rglob("*")
                if path.is_file() and path.suffix.lower() in IMPORT_INPUT_SUFFIXES
            )
    return max((int(path.stat().st_mtime * 1000) for path in candidates), default=0)

class TestDomainService:
    # This is an application service, not a pytest test class.  Its public
    # methods intentionally mirror MCP tool names such as ``test_run``.
    __test__ = False

    async def test_run(
        self, test_mode: str = "EditMode",
        test_names: list[str] | None = None, fixtures: list[str] | None = None,
        assemblies: list[str] | None = None, categories: list[str] | None = None, match_mode: str = "union",
        require_all_selectors_match: bool = True, expected_selection_domain: str = "",
        expected_selection_snapshot_id: str = "",
    ) -> ToolResponse:
        request_id = new_id("req")
        scene_policy = capture_scene_policy()
        try:
            selector_payload = self._test_selector_payload(
                test_names, fixtures, assemblies, categories, match_mode, require_all_selectors_match,
            )
            expected_selection = self._expected_selection_identity(
                expected_selection_domain, expected_selection_snapshot_id,
            )
        except ValueError as exc:
            return fail(request_id, "TEST_SELECTORS_INVALID", str(exc))
        has_selector_arrays = any(key in selector_payload for key in ("testNames", "fixtures", "assemblies", "categories"))
        if has_selector_arrays and require_all_selectors_match:
            discovered = await self.test_list(
                test_mode=test_mode,
                test_names=test_names,
                fixtures=fixtures,
                assemblies=assemblies,
                categories=categories,
                match_mode=match_mode,
                require_all_selectors_match=True,
            )
            if not discovered.ok:
                return fail(
                    request_id,
                    "TEST_SELECTOR_DISCOVERY_FAILED",
                    "Could not verify every requested test selector before starting the Runner.",
                    {
                        "runnerStartAttempted": False,
                        "sourceError": _response_summary(discovered)["error"],
                        "nextAction": "Restore the Unity Bridge connection, call unity_test_list with the same selectors, then retry.",
                    },
                )
            selection = discovered.data or {}
            if selection.get("selectionValid") is not True:
                return fail(
                    request_id,
                    "TEST_SELECTOR_UNMATCHED",
                    "One or more requested test selectors did not match discovery; TestRunnerApi.Execute was not called.",
                    {
                        **selection,
                        "runnerStartAttempted": False,
                        "nextAction": "Call unity_test_list with the same selectors and choose exact discovered values before retrying.",
                    },
                )
            # A selector intersection can be completely valid while resolving to
            # no leaves.  Do not turn that precise request into an unfiltered
            # Runner invocation (or even a scene-preparation write).  The Bridge
            # requires matchedCount for authoritative discovery responses.
            matched_count = selection.get("matchedCount")
            if not isinstance(matched_count, int) or isinstance(matched_count, bool):
                return self._selection_stale_response(request_id, selection, expected_selection,
                    "Discovery did not return an authoritative matchedCount; Runner was not called.")
            if isinstance(matched_count, int) and not isinstance(matched_count, bool) and matched_count == 0:
                return ok(
                    request_id,
                    {
                        **selection,
                        "status": "no_tests",
                        "phase": "no_tests",
                        "noTests": True,
                        "terminal": True,
                        "runnerStartAttempted": False,
                        "terminalReason": "The requested selectors matched no common test leaf; TestRunnerApi.Execute was not called.",
                    },
                )
            snapshot_identity = self._selection_snapshot_identity(selection)
            if snapshot_identity is None:
                return self._selection_stale_response(
                    request_id, selection, expected_selection,
                    "Discovery did not return a complete selection snapshot identity; TestRunnerApi.Execute was not called.",
                )
            if expected_selection is not None and expected_selection != snapshot_identity:
                return self._selection_stale_response(
                    request_id, selection, expected_selection,
                    "The supplied selection snapshot no longer matches discovery; TestRunnerApi.Execute was not called.",
                )
            expected_selection = snapshot_identity
        dirty_scene_policy = scene_policy.policy
        refresh_config_if_changed()
        if dirty_scene_policy != "block" and not has_scope("scenePolicyExecution", CONFIG.automation_authorization_scopes):
            return fail(request_id, "AUTOMATION_AUTHORIZATION_REQUIRED", "The selected scene policy is disabled by User Settings > Agent Authorization.", {
                **scene_policy.evidence(),
                "requiredScope": "scenePolicyExecution", "automationAuthorization": authorization_status(CONFIG.automation_authorization_scopes, CONFIG.automation_authorization_catalog_hash, CONFIG.automation_authorization_scope_version), "runnerStartAttempted": False,
            })
        preparation = await self.dispatcher.call(new_id("req"), "scene.prepareForAutomation", {"policy": dirty_scene_policy}, timeout_ms=45000)
        if not preparation.ok or not bool((preparation.data or {}).get("prepared", False)):
            detail = preparation.data or {}
            if preparation.error and preparation.error.code == "AUTOMATION_AUTHORIZATION_REQUIRED":
                return fail(request_id, preparation.error.code, preparation.error.message, {
                    **preparation.error.detail, **scene_policy.evidence(),
                    "runnerStartAttempted": False, "sourceError": _response_summary(preparation)["error"],
                })
            return fail(request_id, "UNSAVED_SCENES" if preparation.ok else "TEST_PREFLIGHT_FAILED", "Unity tests were not started because scene preparation did not complete.", {
                "blockedReason": "UnsavedScenes" if dirty_scene_policy == "block" and preparation.ok else "ScenePreparationFailed",
                **scene_policy.evidence(), "scenePreparation": detail,
                "runnerStartAttempted": False, "sourceError": _response_summary(preparation)["error"],
            })
        dirty_scene_action = str((preparation.data or {}).get("action") or "none")

        filter_diagnostics: dict[str, object] = {
            **scene_policy.evidence(),
            "dirtySceneAction": dirty_scene_action,
            "initialDirtySceneCount": len((preparation.data or {}).get("items") or []),
            "scenePreparation": preparation.data or {},
        }
        if dirty_scene_action != "none":
            filter_diagnostics["automationAuthorization"] = {
                "scopeKey": "scenePolicyExecution", "source": CONFIG.automation_authorization_source,
                "path": CONFIG.automation_authorization_path,
                "target": {"project": "current", "sceneCount": len((preparation.data or {}).get("items") or [])},
                "preview": {"policy": dirty_scene_policy}, "action": dirty_scene_action, "result": "prepared",
                "sideEffectsMayHaveOccurred": bool((preparation.data or {}).get("sideEffectsMayHaveOccurred", False)),
            }
        payload: dict = {
            "testMode": test_mode,
            "dirtyScenePolicy": dirty_scene_policy,
            **selector_payload,
        }
        if expected_selection is not None:
            payload.update({
                "expectedSelectionDomain": expected_selection[0],
                "expectedSelectionSnapshotId": expected_selection[1],
            })
        # Persist the send boundary before entering the dispatcher.  A thrown
        # transport call leaves this at ``sent_unknown`` so restart recovery
        # observes the original run rather than issuing a second Execute.
        try:
            console_evidence = await begin_console_evidence(self.dispatcher, self.server.state)
        except Exception as exc:
            console_evidence = {
                "source": "unavailable", "coverage": "unavailable",
                "gapReason": f"start_boundary_failed:{type(exc).__name__}", "logs": [],
            }
        # Discovery, scene preparation and evidence observation may suspend;
        # authorization remains current while the accepted policy stays frozen.
        refresh_config_if_changed()
        if dirty_scene_policy != "block" and not has_scope("scenePolicyExecution", CONFIG.automation_authorization_scopes):
            return fail(request_id, "AUTOMATION_AUTHORIZATION_REQUIRED", "Scene-policy authorization was revoked before Runner admission.", {
                **filter_diagnostics, "requiredScope": "scenePolicyExecution", "runnerStartAttempted": False,
                "automationAuthorization": authorization_status(CONFIG.automation_authorization_scopes, CONFIG.automation_authorization_catalog_hash, CONFIG.automation_authorization_scope_version),
            })
        checkpoint("starting", startIntentSent=True, startSendState="sent_unknown")
        filter_diagnostics["runnerStartAttempted"] = True
        result = await self.dispatcher.call(
            request_id, "test.run", payload, timeout_ms=300000
        )
        checkpoint(
            "observing",
            startSendState="response_received",
            runGuid=str((result.data or {}).get("runGuid") or ""),
        )
        if result.data is not None:
            result.data.update(filter_diagnostics)
            result.data["consoleEvidence"] = console_evidence
            run_guid = str(result.data.get("runGuid") or "")
            state_store = getattr(getattr(self, "server", None), "state", None)
            if run_guid and hasattr(state_store, "save_console_evidence"):
                state_store.save_console_evidence("runGuid", run_guid, console_evidence)
        elif result.error is not None:
            result.error.detail.update(filter_diagnostics)
        return result

    @staticmethod
    def _test_selector_payload(test_names, fixtures, assemblies=None, categories=None,
                               match_mode="union", require_all_selectors_match=True) -> dict:
        if match_mode not in ("union", "intersection"):
            raise ValueError("matchMode must be union or intersection.")
        if not isinstance(require_all_selectors_match, bool):
            raise ValueError("requireAllSelectorsMatch must be a boolean.")
        groups = (("testNames", test_names), ("fixtures", fixtures), ("assemblies", assemblies), ("categories", categories))
        if not all(values is None for _, values in groups):
            for _, values in groups:
                if values is not None and (
                    not isinstance(values, list) or not values
                    or any(not isinstance(value, str) or not value.strip() for value in values)
                ):
                    raise ValueError("Selectors must be arrays of non-empty exact names.")
            if not 1 <= sum(len(values or []) for _, values in groups) <= 256:
                raise ValueError("Provide 1 to 256 selectors; empty arrays never mean all tests.")
        return {
            **{key: value for key, value in groups if value is not None},
            "matchMode": match_mode,
            "requireAllSelectorsMatch": require_all_selectors_match,
        }

    @staticmethod
    def _expected_selection_identity(
        expected_selection_domain: str, expected_selection_snapshot_id: str,
    ) -> tuple[str, str] | None:
        values = (expected_selection_domain, expected_selection_snapshot_id)
        if any(not isinstance(value, str) for value in values):
            raise ValueError("expectedSelectionDomain and expectedSelectionSnapshotId must be strings.")
        supplied = tuple(bool(value.strip()) for value in values)
        if supplied[0] != supplied[1]:
            raise ValueError("expectedSelectionDomain and expectedSelectionSnapshotId must be supplied together.")
        return values if supplied[0] else None

    @staticmethod
    def _selection_snapshot_identity(selection: dict) -> tuple[str, str] | None:
        domain = selection.get("selectionDomain")
        snapshot_id = selection.get("selectionSnapshotId")
        if (
            not isinstance(domain, str) or not domain.strip()
            or not isinstance(snapshot_id, str) or not snapshot_id.strip()
        ):
            return None
        return domain, snapshot_id

    @staticmethod
    def _selection_stale_response(
        request_id: str, selection: dict, expected_selection: tuple[str, str] | None,
        message: str,
    ) -> ToolResponse:
        actual = TestDomainService._selection_snapshot_identity(selection)
        return fail(
            request_id,
            "TEST_SELECTION_STALE",
            message,
            {
                **selection,
                "expectedSelectionDomain": expected_selection[0] if expected_selection else "",
                "expectedSelectionSnapshotId": expected_selection[1] if expected_selection else "",
                "actualSelectionDomain": actual[0] if actual else "",
                "actualSelectionSnapshotId": actual[1] if actual else "",
                "runnerStartAttempted": False,
                "nextAction": "Call unity_test_list again and use its current selectionDomain and selectionSnapshotId before retrying.",
            },
        )

    def _test_result_cursor_project(self) -> str:
        return os.path.normcase(os.path.abspath(str(getattr(self.server.state, "_project_path", "") or "")))

    @staticmethod
    def _encode_test_result_cursor(project_path: str, run_guid: str, stream_version: int, sequence: int) -> str:
        payload = json.dumps({"v": 1, "projectPath": project_path, "runGuid": run_guid,
                              "resultStreamVersion": stream_version, "sequence": sequence},
                             separators=(",", ":"), sort_keys=True).encode("utf-8")
        body = base64.urlsafe_b64encode(payload).decode("ascii").rstrip("=")
        signature = hmac.new(_TEST_RESULT_CURSOR_KEY, payload, hashlib.sha256).digest()
        return body + "." + base64.urlsafe_b64encode(signature).decode("ascii").rstrip("=")

    @staticmethod
    def _decode_test_result_cursor(cursor: str) -> dict | None:
        try:
            body, encoded_signature = cursor.split(".", 1)
            padded_body = body + "=" * (-len(body) % 4)
            payload = base64.urlsafe_b64decode(padded_body.encode("ascii"))
            padded_signature = encoded_signature + "=" * (-len(encoded_signature) % 4)
            signature = base64.urlsafe_b64decode(padded_signature.encode("ascii"))
            expected = hmac.new(_TEST_RESULT_CURSOR_KEY, payload, hashlib.sha256).digest()
            if not hmac.compare_digest(signature, expected):
                return None
            value = json.loads(payload.decode("utf-8"))
        except (ValueError, UnicodeDecodeError, binascii.Error, json.JSONDecodeError):
            return None
        if not isinstance(value, dict) or value.get("v") != 1:
            return None
        if (not isinstance(value.get("projectPath"), str) or not isinstance(value.get("runGuid"), str)
                or not isinstance(value.get("resultStreamVersion"), int)
                or not isinstance(value.get("sequence"), int) or value["sequence"] < 0):
            return None
        return value

    @observed_test
    async def test_results(self, run_guid: str = "", cursor: str = "", count: int = 100,
                           detail_level: str = "full") -> ToolResponse:
        request_id = new_id("req")
        detail_error = _test_detail_error(request_id, detail_level, cursor)
        if detail_error is not None:
            return detail_error
        if not isinstance(cursor, str):
            return fail(
                request_id,
                "TEST_RESULT_CURSOR_INVALID",
                "cursor must be a string.",
                {"sideEffectsMayHaveOccurred": False},
            )
        if not cursor:
            payload = {"acceptCompressed": True}
            if run_guid:
                payload["runGuid"] = run_guid
            response = await self.dispatcher.call(request_id, "test.results", payload)
            if detail_level == "summary" and isinstance(response.data, dict):
                # Copy before decoding too: a compressed wire response must
                # remain available unchanged to its owner/full consumers.
                response = replace(response, data=dict(response.data))
            if response.ok and isinstance(response.data, dict):
                try:
                    response.data = _decode_test_result_transfer(response.data, run_guid)
                except (ValueError, zlib.error) as exc:
                    return fail(request_id, "TEST_RESULT_TRANSFER_INVALID", str(exc),
                                {"runGuid": run_guid, "commandSubmitted": True,
                                 "replayAttempted": False, "sideEffectsMayHaveOccurred": False},
                                context=response.context, timing=response.timing)
            resolved_run_guid = str(run_guid or (response.data or {}).get("runGuid") or "")
            await self._attach_test_console_evidence(response, resolved_run_guid)
            return _test_summary(response) if detail_level == "summary" else _project_test_console_evidence(response)
        if not run_guid:
            return fail(request_id, "TEST_RESULT_CURSOR_INVALID",
                        "Incremental test results require runGuid; the cursor never selects a run implicitly.",
                        {"sideEffectsMayHaveOccurred": False})
        if not isinstance(count, int) or isinstance(count, bool) or not 1 <= count <= 1000:
            return fail(request_id, "TEST_RESULT_CURSOR_INVALID", "count must be an integer from 1 through 1000.",
                        {"sideEffectsMayHaveOccurred": False})
        project_path = self._test_result_cursor_project()
        if not project_path:
            return fail(request_id, "TEST_RESULT_CURSOR_PROJECT_UNKNOWN",
                        "Connect the intended Unity project before using an incremental test-result cursor.",
                        {"sideEffectsMayHaveOccurred": False})
        if cursor == "begin":
            after_sequence, stream_version = 0, 0
        else:
            decoded = self._decode_test_result_cursor(cursor)
            if decoded is None or decoded["projectPath"] != project_path or decoded["runGuid"] != run_guid:
                return fail(request_id, "TEST_RESULT_CURSOR_MISMATCH",
                            "The test-result cursor belongs to another project or runGuid.",
                            {"sideEffectsMayHaveOccurred": False})
            after_sequence = decoded["sequence"]
            stream_version = decoded["resultStreamVersion"]
        response = await self.dispatcher.call(request_id, "test.results", {
            "runGuid": run_guid,
            "incremental": True,
            "afterEventSequence": after_sequence,
            "expectedResultStreamVersion": stream_version,
            "eventCount": count,
        })
        if not response.ok:
            # Results are read-only.  Preserve the Bridge's diagnostic while
            # making the no-write contract explicit for cursor callers.
            error = response.error
            if error is None:
                return fail(request_id, "TEST_RESULT_CURSOR_INVALID_RESPONSE",
                            "The Unity Bridge rejected an incremental result request without an error.",
                            {"sideEffectsMayHaveOccurred": False})
            return fail(request_id, error.code, error.message, {
                **(error.detail or {}), "sideEffectsMayHaveOccurred": False,
            })
        data = dict(response.data or {})
        if data.get("runGuid") != run_guid:
            return fail(request_id, "TEST_RESULT_CURSOR_MISMATCH",
                        "The Unity Bridge returned results for a different runGuid.",
                        {**data, "sideEffectsMayHaveOccurred": False})
        if str(data.get("phase") or "").lower() == "not_found":
            return ok(request_id, data)
        actual_version = data.get("resultStreamVersion")
        delivered = data.get("lastDeliveredEventSequence")
        events = data.get("events")
        if (
            not isinstance(actual_version, int) or isinstance(actual_version, bool) or actual_version < 1
            or not isinstance(delivered, int) or isinstance(delivered, bool) or delivered < after_sequence
            or not isinstance(events, list)
        ):
            return fail(request_id, "TEST_RESULT_CURSOR_INVALID_RESPONSE",
                        "The Unity Bridge returned an invalid incremental result cursor state.",
                        {**data, "sideEffectsMayHaveOccurred": False})
        # A cursor is bound to a persisted result-stream version.  Do not
        # silently rebind it when a stale/reloaded Bridge returns a different
        # stream: callers would otherwise have no way to tell a replacement
        # stream from a continuation of the original run.
        if stream_version and actual_version != stream_version:
            return fail(request_id, "TEST_RESULT_CURSOR_STREAM_MISMATCH",
                        "The Unity Bridge returned a different result stream version for this cursor.",
                        {**data, "sideEffectsMayHaveOccurred": False})
        sequences: list[int] = []
        for event in events:
            sequence = event.get("sequence") if isinstance(event, dict) else None
            if not isinstance(sequence, int) or isinstance(sequence, bool):
                return fail(request_id, "TEST_RESULT_CURSOR_INVALID_RESPONSE",
                            "The Unity Bridge returned an incremental event without a valid sequence.",
                            {**data, "sideEffectsMayHaveOccurred": False})
            sequences.append(sequence)
        if (
            any(sequence != after_sequence + index + 1 for index, sequence in enumerate(sequences))
            or (sequences and delivered != sequences[-1])
            or (not sequences and delivered != after_sequence)
        ):
            return fail(request_id, "TEST_RESULT_CURSOR_INVALID_RESPONSE",
                        "The Unity Bridge returned non-contiguous incremental cursor progress.",
                        {**data, "sideEffectsMayHaveOccurred": False})
        data["nextCursor"] = self._encode_test_result_cursor(project_path, run_guid, actual_version, delivered)
        response = ok(request_id, data)
        await self._attach_test_console_evidence(response, run_guid)
        return _project_test_console_evidence(response)

    async def _attach_test_console_evidence(self, response: ToolResponse, run_guid: str) -> None:
        state_store = getattr(getattr(self, "server", None), "state", None)
        if not run_guid or not hasattr(state_store, "get_console_evidence"):
            return
        evidence = state_store.get_console_evidence("runGuid", run_guid)
        data = dict(response.data) if isinstance(response.data, dict) else None
        terminal = bool(data and (
            data.get("terminal")
            or str(data.get("status") or "").lower()
            in {"completed", "failed", "aborted", "cancelled", "canceled", "no_tests"}
        ))
        if evidence and terminal and evidence.get("coverage") == "pending":
            try:
                evidence = await finish_console_evidence(self.dispatcher, self.server.state, evidence)
            except Exception as exc:
                evidence = {
                    **evidence,
                    "coverage": "partial",
                    "gapReason": f"end_boundary_failed:{type(exc).__name__}",
                }
            state_store.save_console_evidence("runGuid", run_guid, evidence)
        if data is not None and isinstance(data.get("consolePhases"), list):
            evidence = {**(evidence or {}), "phases": data["consolePhases"]}
            state_store.save_console_evidence("runGuid", run_guid, evidence)
        if data is not None and evidence:
            data["consoleEvidence"] = evidence
            response.data = data
        elif response.error is not None and evidence:
            response.error.detail["consoleEvidence"] = evidence

    async def test_status(self, detail_level: str = "full") -> ToolResponse:
        request_id = new_id("req")
        detail_error = _test_detail_error(request_id, detail_level)
        if detail_error is not None:
            return detail_error
        response = await self.dispatcher.call(request_id, "test.status", {})
        return _test_summary(response) if detail_level == "summary" else _project_test_console_evidence(response)

    @audited("Test", "cancel", "run_guid")
    async def test_cancel(self, run_guid: str = "") -> ToolResponse:
        request_id = new_id("req")
        payload = {"runGuid": run_guid} if run_guid else {}
        return await self.dispatcher.call(
            request_id, "test.cancel", payload, timeout_ms=30000
        )

    @audited("Test", "cleanup", "run_guid")
    async def test_force_cleanup(self, run_guid: str = "") -> ToolResponse:
        request_id = new_id("req")
        payload = {"runGuid": run_guid} if run_guid else {}
        return await self.dispatcher.call(
            request_id, "test.force_cleanup", payload, timeout_ms=30000
        )

    async def test_list(
        self, test_mode: str = "EditMode",
        test_names: list[str] | None = None, fixtures: list[str] | None = None,
        assemblies: list[str] | None = None, categories: list[str] | None = None, match_mode: str = "union",
        require_all_selectors_match: bool = True,
    ) -> ToolResponse:
        request_id = new_id("req")
        try:
            selectors = self._test_selector_payload(
                test_names, fixtures, assemblies, categories, match_mode, require_all_selectors_match,
            )
        except ValueError as exc:
            return fail(request_id, "TEST_SELECTORS_INVALID", str(exc))
        return await self.dispatcher.call(
            request_id, "test.list", {"testMode": test_mode, **selectors}
        )

    async def upilot_acceptance_run(
        self,
        test_mode: str = "EditMode",
        timeout_sec: float = 900,
        stop_active_captures: bool = True,
        require_tests: bool = True,
        write_artifact: bool = True,
        test_names: list[str] | None = None,
        fixtures: list[str] | None = None,
        assemblies: list[str] | None = None,
        categories: list[str] | None = None,
        match_mode: str = "union",
        require_all_selectors_match: bool = True,
        expected_selection_domain: str = "",
        expected_selection_snapshot_id: str = "",
        preflight_only: bool = False,
    ) -> ToolResponse:
        """Return a durable task identity before starting package acceptance."""
        args = dict(test_mode=test_mode, timeout_sec=timeout_sec,
                    stop_active_captures=stop_active_captures, require_tests=require_tests,
                    write_artifact=write_artifact, test_names=test_names, fixtures=fixtures,
                    assemblies=assemblies, categories=categories, match_mode=match_mode,
                    require_all_selectors_match=require_all_selectors_match,
                    expected_selection_domain=expected_selection_domain,
                    expected_selection_snapshot_id=expected_selection_snapshot_id,
                    preflight_only=preflight_only)
        if preflight_only:
            return await self._execute_upilot_acceptance_run(**args)
        # Task admission validates the public tool schema, then persists the
        # normalized facade arguments for _execute_upilot_acceptance_run.
        task_args = dict(
            testMode=test_mode, timeoutSec=timeout_sec,
            stopActiveCaptures=stop_active_captures, requireTests=require_tests,
            writeArtifact=write_artifact, testNames=test_names, fixtures=fixtures,
            assemblies=assemblies, categories=categories, matchMode=match_mode,
            requireAllSelectorsMatch=require_all_selectors_match,
            expectedSelectionDomain=expected_selection_domain,
            expectedSelectionSnapshotId=expected_selection_snapshot_id,
            preflightOnly=preflight_only,
        )
        return await self.task_start(
            task_name="UPilot package acceptance", tool_name="unity_upilot_acceptance_run",
            tool_args=task_args, timeout_s=timeout_sec, retry_count=0,
        )

    async def _execute_upilot_acceptance_run(
        self,
        test_mode: str = "EditMode", timeout_sec: float = 900,
        stop_active_captures: bool = True, require_tests: bool = True, write_artifact: bool = True,
        test_names: list[str] | None = None, fixtures: list[str] | None = None,
        assemblies: list[str] | None = None, categories: list[str] | None = None,
        match_mode: str = "union", require_all_selectors_match: bool = True,
        expected_selection_domain: str = "", expected_selection_snapshot_id: str = "",
        preflight_only: bool = False,
    ) -> ToolResponse:
        """Execute the original acceptance flow under its persisted Task context."""
        request_id = new_id("req")
        scene_policy = capture_scene_policy()
        started_at = now_ms()
        repository_root = Path(__file__).resolve().parents[4]
        expected_project = (repository_root / "Tests~" / "UPilotTest").resolve()
        accepted_projects = {
            os.path.normcase(str((repository_root / "Tests~" / name).resolve())): name
            for name in ("UPilotTest", "UPilotTest2022")
        }
        report: dict[str, object] = {
            "schemaVersion": 1,
            **scene_policy.evidence(),
            "workflow": "UPilotPackageAcceptance",
            "startedAt": started_at,
            "testMode": test_mode,
            "testNames": test_names,
            "fixtures": fixtures,
            "assemblies": assemblies,
            "categories": categories,
            "matchMode": match_mode,
            "requireAllSelectorsMatch": require_all_selectors_match,
            "expectedSelectionDomain": expected_selection_domain,
            "expectedSelectionSnapshotId": expected_selection_snapshot_id,
            "expectedProject": str(expected_project),
            "stoppedConsoleCaptures": [],
            "steps": {},
            "requestId": request_id,
            "runnerStartAttempted": False,
            "writeArtifact": write_artifact,
            "requireTests": require_tests,
            "preflightOnly": preflight_only,
            "deadlineAt": started_at + int(timeout_sec * 1000),
            "taskId": context[0]["taskId"] if (context := TEST_JOB_CONTEXT.get()) else "",
            "sourceIdentity": source_identity(expected_project.parents[1]),
        }
        if context:
            report["deadlineAt"] = min(report["deadlineAt"], context[0]["deadlineAt"])

        response_summary = _response_summary

        def capture_summary(response: ToolResponse) -> dict:
            """Keep capability/report evidence from ever retaining an owner secret."""
            def redact(value):
                if isinstance(value, dict):
                    return {
                        str(key): redact(child)
                        for key, child in value.items()
                        if "token" not in str(key).lower()
                    }
                if isinstance(value, list):
                    return [redact(item) for item in value]
                return value
            return redact(response_summary(response))

        async def finish(passed: bool, code: str = "", message: str = "") -> ToolResponse:
            return self._finish_acceptance_report(report, passed, code, message)

        checkpoint("preflight", acceptanceReport=report)
        try:
            self._test_selector_payload(
                test_names, fixtures, assemblies, categories, match_mode, require_all_selectors_match,
            )
            expected_selection = self._expected_selection_identity(
                expected_selection_domain, expected_selection_snapshot_id,
            )
        except ValueError as exc:
            return await finish(False, "TEST_SELECTORS_INVALID", str(exc))

        status = await self.mcp_status(force_fresh=True, include_capabilities=False)
        report["steps"]["mcpStatus"] = response_summary(status)
        status_data = status.data or {}
        actual_project_text = str((status_data.get("paths") or {}).get("unityProjectAbsolute") or "")
        try:
            actual_project = Path(actual_project_text).resolve()
        except OSError:
            actual_project = Path(actual_project_text)
        if not status.ok or not status_data.get("connected") or not status_data.get("serverReady"):
            return await finish(False, "UPILOT_ACCEPTANCE_NOT_CONNECTED", "Unity MCP is not connected and ready.")
        project_key = os.path.normcase(str(actual_project))
        if project_key not in accepted_projects:
            report["actualProject"] = str(actual_project)
            return await finish(False, "UPILOT_ACCEPTANCE_PROJECT_MISMATCH", "Connected Unity project is not a supported repository acceptance project.")
        if context and os.path.normcase(str(Path(context[0]["projectPath"]).resolve())) != project_key:
            return await finish(False, "UPILOT_ACCEPTANCE_PROJECT_MISMATCH", "Connected Unity project changed since the Task was queued.")
        if not preflight_only:
            from ..config import CONFIG, refresh_config_if_changed
            refresh_config_if_changed()
            if not CONFIG.write_access_approved:
                return await finish(False, "WRITE_ACCESS_NOT_APPROVED", "Project write access was revoked before acceptance execution.")
        expected_project = actual_project
        report["expectedProject"] = str(expected_project)
        report["acceptanceProject"] = accepted_projects[project_key]
        report["unityVersion"] = str((status_data.get("session") or {}).get("unityVersion") or "")
        report["importInputsBefore"] = acceptance_import_inputs(expected_project.parents[1], expected_project)
        if preflight_only:
            editor = (status_data.get("executionState") or {})
            import_before = report["importInputsBefore"]
            import_after = acceptance_import_inputs(expected_project.parents[1], expected_project)
            import_changes = diff_acceptance_import_inputs(import_before, import_after)
            last_compile_verified_at = editor.get("lastCompileVerifiedAt")
            latest_import_input_mtime = _latest_acceptance_import_input_mtime_ms(
                expected_project.parents[1], expected_project,
            )
            # Hash stability says only that the inputs did not move while this
            # observation ran; it is not import evidence.  Require an already
            # verified terminal compile snapshot as the current Bridge's
            # strongest authoritative import/readiness fact.  preflight never
            # requests a compile to manufacture that evidence.
            import_ready = (
                editor.get("ready") is True
                and editor.get("authoritative") is True
                and editor.get("isStale") is False
                and editor.get("terminal") is True
                and editor.get("errorsVerified") is True
                and str(editor.get("compilePhase") or "").lower() == "completed"
                and isinstance(last_compile_verified_at, int)
                and not isinstance(last_compile_verified_at, bool)
                and last_compile_verified_at >= latest_import_input_mtime > 0
            )
            import_state = "ready" if import_ready and not import_changes["changeCount"] else "unknown"
            blocking_reasons = [] if import_state == "ready" else [
                "ImportInputsChangedDuringPreflight" if import_changes["changeCount"] else "ImportNotVerified"
            ]

            # This path must remain observational: scene.prepareForAutomation
            # can save or discard scenes under non-block policies, while a
            # direct scene.list and capture list are read-only.  Without these
            # observations a preflight could say it was clear even though the
            # real acceptance path would be blocked before TestRunner starts.
            captures = await self.console_capture_list(count=200, include_active=True)
            report["steps"]["consoleCaptureList"] = capture_summary(captures)
            if not captures.ok:
                blocking_reasons.append("CaptureStateUnknown")
            else:
                active_captures = [
                    {
                        "sessionId": str(item.get("sessionId") or ""),
                        "ownerId": str(item.get("ownerId") or ""),
                    }
                    for item in ((captures.data or {}).get("sessions") or [])
                    if isinstance(item, dict) and item.get("active")
                ]
                if active_captures:
                    report["activeConsoleCaptures"] = active_captures
                    blocking_reasons.append("ActiveConsoleCapture")

            scenes = await self.dispatcher.call(new_id("req"), "scene.list", {})
            report["steps"]["sceneList"] = response_summary(scenes)
            if not scenes.ok:
                blocking_reasons.append("DirtySceneStateUnknown")
            else:
                dirty_scenes = [
                    item for item in ((scenes.data or {}).get("scenes") or [])
                    if isinstance(item, dict) and item.get("isDirty")
                ]
                if dirty_scenes:
                    report["dirtyScenes"] = dirty_scenes
                    blocking_reasons.append("DirtyScenes")
            report.update(
                acceptancePassed=False,
                preflightPassed=not blocking_reasons,
                importState=import_state,
                importInputsBefore=import_before,
                importInputsAfter=import_after,
                importInputChanges=import_changes,
                latestImportInputMtime=latest_import_input_mtime,
                blockingReasons=blocking_reasons,
                runnerStartAttempted=False,
                artifactWritten=False,
            )
            return await finish(False, "UPILOT_ACCEPTANCE_PREFLIGHT_ONLY", "Preflight completed without starting compilation, capture cleanup, or TestRunner.")

        ready = await self.ensure_ready(timeout_s=min(120, max(10, timeout_sec)))
        report["steps"]["ensureReady"] = response_summary(ready)
        if not ready.ok or not bool((ready.data or {}).get("ready", False)):
            return await finish(False, "UPILOT_ACCEPTANCE_NOT_READY", "Unity Editor did not become ready for acceptance.")

        captures = await self.console_capture_list(count=200, include_active=True)
        report["steps"]["consoleCaptureList"] = capture_summary(captures)
        if not captures.ok:
            return await finish(False, "UPILOT_ACCEPTANCE_CAPTURE_STATE_UNKNOWN", "Could not verify active Console captures.")
        active_sessions = [
            item for item in ((captures.data or {}).get("sessions") or [])
            if isinstance(item, dict) and item.get("active")
        ]
        if active_sessions:
            report["activeConsoleCaptures"] = [
                {"sessionId": str(item.get("sessionId") or ""), "ownerId": str(item.get("ownerId") or "")}
                for item in active_sessions
            ]
            # This workflow has no human-supplied exact sessionId and therefore
            # must never convert an active-capture listing into force-stop
            # authority.  A user may only recover one exact session via the
            # dedicated capture-stop tool after the persistent User Settings
            # scopes authorize that separately; acceptance observes only.
            report["captureDisposition"] = {
                "stopActiveCapturesRequested": bool(stop_active_captures),
                "automaticForceStop": False,
                "nextAction": "Do not stop these captures from acceptance. Use the dedicated exact-session capture stop only with the required persistent User Settings authorization.",
            }
            return await finish(
                False,
                "UPILOT_ACCEPTANCE_CAPTURE_OWNERSHIP_REQUIRED" if stop_active_captures else "UPILOT_ACCEPTANCE_ACTIVE_CAPTURE",
                "Persistent Console capture is active. Acceptance did not stop it; resolve the exact session through the authorized owner/force-stop workflow before retrying.",
            )

        checkpoint("compile")
        if now_ms() >= report["deadlineAt"]:
            return await finish(False, "UPILOT_ACCEPTANCE_DEADLINE_EXCEEDED", "Acceptance budget elapsed before compilation; no test was started.")
        execution = (ready.data or {}).get("executionState") or {}
        csharp_paths = [
            path
            for folder in (expected_project.parents[1] / "Editor", expected_project.parents[1] / "Runtime",
                           expected_project.parents[1] / "Tests", expected_project / "Assets")
            if folder.exists()
            for path in folder.rglob("*")
            if path.is_file() and path.suffix.lower() in {".cs", ".asmdef", ".asmref", ".rsp"}
        ]
        latest_input_ms = max((int(path.stat().st_mtime * 1000) for path in csharp_paths), default=0)
        if (
            execution.get("authoritative") is True and execution.get("isStale") is False
            and execution.get("terminal") is True and execution.get("errorsVerified") is True
            and execution.get("compilePhase") == "completed" and execution.get("compileErrorCount") == 0
            and int(execution.get("lastCompileVerifiedAt") or 0) >= latest_input_ms > 0
        ):
            compiled = ok(request_id, {**execution, "status": "success", "errorTotal": 0, "reusedVerifiedCompile": True})
        else:
            compiled = await self.safe_compile_and_wait(timeout_s=min(timeout_sec, 600))
        report["steps"]["compile"] = response_summary(compiled)
        compile_data = compiled.data or {}
        if (
            not compiled.ok
            or compile_data.get("errorsVerified") is not True
            or str(compile_data.get("status") or "").lower() not in {"success", "completed"}
            or compile_data.get("errorTotal") != 0
        ):
            return await finish(False, "UPILOT_ACCEPTANCE_COMPILE_FAILED", "UPilot package compilation failed.")

        checkpoint("discovery", acceptanceReport=report)
        if now_ms() >= report["deadlineAt"]:
            return await finish(False, "UPILOT_ACCEPTANCE_DEADLINE_EXCEEDED", "Acceptance budget elapsed during compilation; no test was started.")
        selection_args = {
            "test_mode": test_mode, "test_names": test_names, "fixtures": fixtures,
            "assemblies": assemblies, "categories": categories, "match_mode": match_mode,
            "require_all_selectors_match": require_all_selectors_match,
        }
        listed = await self.test_list(**selection_args)
        report["steps"]["testList"] = response_summary(listed)
        tests = (listed.data or {}).get("tests") or []
        report["discoveredTestCount"] = len(tests)
        if not listed.ok:
            return await finish(False, "UPILOT_ACCEPTANCE_DISCOVERY_FAILED", "Unity Test Runner discovery failed.")
        if require_all_selectors_match and not bool((listed.data or {}).get("selectionValid", True)):
            return await finish(False, "TEST_SELECTOR_UNMATCHED", "One or more requested test selectors did not match discovery; TestRunnerApi.Execute was not called.")
        selection = listed.data or {}
        if test_names is not None or fixtures is not None or assemblies is not None or categories is not None:
            snapshot_identity = self._selection_snapshot_identity(selection)
            if snapshot_identity is None:
                stale = self._selection_stale_response(
                    request_id, selection, expected_selection,
                    "Discovery did not return a complete selection snapshot identity; TestRunnerApi.Execute was not called.",
                )
                report["steps"]["testRun"] = _response_summary(stale)
                return await finish(False, "TEST_SELECTION_STALE", stale.error.message if stale.error else "Test selection is stale.")
            if expected_selection is not None and expected_selection != snapshot_identity:
                stale = self._selection_stale_response(
                    request_id, selection, expected_selection,
                    "The supplied selection snapshot no longer matches discovery; TestRunnerApi.Execute was not called.",
                )
                report["steps"]["testRun"] = _response_summary(stale)
                return await finish(False, "TEST_SELECTION_STALE", stale.error.message if stale.error else "Test selection is stale.")
            expected_selection = snapshot_identity
        if require_tests and not tests:
            return await finish(False, "UPILOT_ACCEPTANCE_NO_TESTS", "No matching tests were discovered.")

        checkpoint("test_preflight", acceptanceReport=report)
        if now_ms() >= report["deadlineAt"]:
            return await finish(False, "UPILOT_ACCEPTANCE_DEADLINE_EXCEEDED", "Acceptance budget elapsed during discovery; no test was started.")
        policy_token = SCENE_POLICY_CONTEXT.set(scene_policy)
        report_token = TEST_RUN_REPORT_CONTEXT.set(report)
        try:
            run = await self.test_run(
                **selection_args,
                expected_selection_domain=expected_selection[0] if expected_selection else "",
                expected_selection_snapshot_id=expected_selection[1] if expected_selection else "",
            )
        finally:
            TEST_RUN_REPORT_CONTEXT.reset(report_token)
            SCENE_POLICY_CONTEXT.reset(policy_token)
        report["steps"]["testRun"] = response_summary(run)
        if not run.ok:
            if run.error and run.error.code in {"TEST_SELECTION_STALE", "AUTOMATION_AUTHORIZATION_REQUIRED"}:
                if run.error.code == "AUTOMATION_AUTHORIZATION_REQUIRED":
                    report["automationAuthorization"] = run.error.detail
                return await finish(False, run.error.code, run.error.message)
            return await finish(False, "UPILOT_ACCEPTANCE_TEST_START_FAILED", "Unity Test Runner could not start.")
        run_guid = str((run.data or {}).get("runGuid") or "")
        report["runGuid"] = run_guid
        if not run_guid:
            return await finish(False, "UPILOT_ACCEPTANCE_RUN_ID_MISSING", "Test start did not return a runGuid; do not retry an uncertain start.")
        checkpoint("observing", runGuid=run_guid, acceptanceReport=report)
        return await self._complete_acceptance_report(report)

    @staticmethod
    def _finish_acceptance_report(report: dict, passed: bool, code: str = "", message: str = "") -> ToolResponse:
        if passed:
            if report.get("failureCode") or report.get("failureMessage"):
                history = report.setdefault("recoveryDiagnostics", [])
                history.append({"code": str(report.get("failureCode") or "")[:120],
                                "message": str(report.get("failureMessage") or "")[:500]})
                report["recoveryDiagnostics"] = history[-8:]
            report.pop("failureCode", None)
            report.pop("failureMessage", None)
            report.pop("nextAction", None)
        report["acceptancePassed"] = bool(passed)
        report["endedAt"] = now_ms()
        report["elapsedMs"] = report["endedAt"] - report["startedAt"]
        if code:
            report["failureCode"], report["failureMessage"] = code, message
        if report.get("writeArtifact"):
            temporary_path = None
            try:
                artifact_dir = output_path(report["expectedProject"], ACCEPTANCE_REPORTS) / (str(report["startedAt"]) + "_" + report["requestId"])
                artifact_dir.mkdir(parents=True, exist_ok=True)
                artifact_path = artifact_dir / "summary.json"
                report.pop("artifact", None)
                report["artifactWritten"] = True
                content = json.dumps(report, ensure_ascii=False, indent=2, default=str).encode("utf-8")
                temporary_path = artifact_path.with_suffix(".json.tmp")
                temporary_path.write_bytes(content)
                os.replace(temporary_path, artifact_path)
                report["artifact"] = {"path": str(artifact_path), "bytes": len(content), "sha256": hashlib.sha256(content).hexdigest()}
                if report.get("cleanupVerified") is True:
                    record_output(report["expectedProject"], "acceptance/" + report["requestId"],
                                  directories=[artifact_dir], completed_at_ms=report["endedAt"])
            except (OSError, ValueError, TypeError) as exc:
                report["artifactWritten"] = False
                report.pop("artifact", None)
                report["artifactError"] = str(exc)
                if not code:
                    code, message = "UPILOT_ACCEPTANCE_ARTIFACT_FAILED", "Acceptance summary could not be written."
                    report["failureCode"], report["failureMessage"] = code, message
                passed = False
                report["acceptancePassed"] = False
            finally:
                if temporary_path is not None:
                    try:
                        temporary_path.unlink(missing_ok=True)
                    except OSError:
                        pass
        else:
            report["artifactWritten"] = False
        checkpoint("finalized", acceptanceReport=report)
        return ok(report["requestId"], report) if passed else fail(report["requestId"], code or "UPILOT_ACCEPTANCE_FAILED", message or "UPilot acceptance failed.", report)

    @staticmethod
    def _test_cleanup_verified(data: dict) -> bool:
        return (
            data.get("cleanupPending") is False and data.get("cleanupSucceeded") is True
            and data.get("cleanupStatus") == "completed" and data.get("cleanupErrors") == []
            and data.get("unresolvedResources") == []
            and not data.get("persistenceError")
        )

    async def _wait_for_test_result(self, run_guid: str, deadline_at: int) -> ToolResponse:
        context = TEST_JOB_CONTEXT.get()
        state = context[0] if context else {}
        cleanup_deadline = int(state.get("cleanupDeadlineAt") or 0)
        while True:
            if context and state.get("projectPath") != self.server.state._project_path:
                return fail(new_id("req"), "TEST_RECOVERY_REQUIRED", "Connected project changed; no cross-project test observation or cancellation was attempted.")
            final_status = await self.test_results(run_guid=run_guid)
            data = final_status.data or {}
            if final_status.ok and data.get("runGuid") != run_guid:
                return fail(new_id("req"), "TEST_RECOVERY_REQUIRED", "Test result identity does not match the established runGuid.", data)
            if final_status.ok and data.get("phase") == "recovery_required":
                return fail(new_id("req"), "TEST_RECOVERY_REQUIRED",
                            "Runner recovery requires evidence; the original run was not restarted or cancelled.", data)
            terminal = str(data.get("status") or "").lower() in {"completed", "failed", "aborted", "no_tests"}
            if final_status.ok and terminal:
                if data.get("resultAuthoritative") is True and self._test_cleanup_verified(data):
                    return final_status
                return fail(new_id("req"), "TEST_RECOVERY_REQUIRED",
                            "Terminal business result lacks authoritative cleanup/commit evidence; no cancellation was sent.", data)
            timed_out = now_ms() >= deadline_at
            if timed_out and (not final_status.ok or data.get("resultAuthoritative") is True
                              or data.get("cleanupStatus") == "committing"):
                return fail(new_id("req"), "TEST_RECOVERY_REQUIRED",
                            "Observation/cleanup remains incomplete; retain the original run without replaying cancellation.", data)
            if (timed_out or state.get("cancelRequested")) and not cleanup_deadline:
                # An interrupted send has no
                # response boundary.  Preserve that uncertainty instead of
                # sending a second cancellation for the established run.
                if state.get("cancelSendState") == "sent_unknown":
                    return fail(new_id("req"), "TEST_RECOVERY_REQUIRED",
                                "Cancellation transport state is unknown; the original cancel was not replayed.", {
                                    "runGuid": run_guid,
                                    "cancelSendState": "sent_unknown",
                                    "sideEffectsMayHaveOccurred": True,
                                })
                cleanup_deadline = now_ms() + 60000
                # As with start, never turn a transport interruption into a
                # retry.  The cleanup deadline also prevents a recovered
                # observer from dispatching a second cancel for this runGuid.
                checkpoint(
                    "cancelling",
                    cleanupDeadlineAt=cleanup_deadline,
                    timedOut=timed_out,
                    cancelSendState="sent_unknown",
                )
                cancelled = await self.test_cancel(run_guid=run_guid)
                checkpoint(
                    "cleaning_up",
                    cancelSendState="response_received",
                    cancelResponse=_response_summary(cancelled),
                )
            if cleanup_deadline and now_ms() >= cleanup_deadline:
                return fail(new_id("req"), "TEST_RECOVERY_REQUIRED", "No authoritative cleaned terminal result before the cleanup deadline.", {
                    "runGuid": run_guid, "lastObservation": _response_summary(final_status), "cleanupDeadlineAt": cleanup_deadline,
                })
            await asyncio.sleep(1.0)

    async def _complete_acceptance_report(self, report: dict, *, final_status: ToolResponse | None = None) -> ToolResponse:
        run_guid = report["runGuid"]
        if final_status is None:
            final_status = await self._wait_for_test_result(run_guid, report["deadlineAt"])
        report["steps"]["testStatus"] = _response_summary(final_status)
        if not final_status.ok:
            return self._finish_acceptance_report(report, False, "UPILOT_ACCEPTANCE_RECOVERY_REQUIRED", "Test outcome or cleanup could not be proven.")
        checkpoint("finalizing", acceptanceReport=report)
        compile_errors = await self.compile_errors()
        console_errors = await self.console_search_logs(count=200, log_type="Error", include_stack_trace=True, exclude_upilot=False, max_message_length=4000)
        report["steps"]["compileErrors"] = _response_summary(compile_errors)
        report["steps"]["consoleErrors"] = _response_summary(console_errors)
        test_data = final_status.data or {}
        cleanup_verified = self._test_cleanup_verified(test_data)
        report["cleanupVerified"] = cleanup_verified
        report["testIdentityVerified"] = (
            test_data.get("runGuid") == run_guid
            and test_data.get("resultAuthoritative") is True
        )
        source_root = Path(report["expectedProject"]).parents[1]
        report["sourceIdentityAfter"] = source_identity(source_root)
        report["importInputsAfter"] = acceptance_import_inputs(source_root, Path(report["expectedProject"]))
        report["importInputChanges"] = diff_acceptance_import_inputs(
            report.get("importInputsBefore") if isinstance(report.get("importInputsBefore"), dict) else {},
            report["importInputsAfter"],
        )
        # Change detection does not establish who wrote the changed files.
        for changed in report["importInputChanges"]["changed"]:
            changed["attribution"] = "unknown/concurrent-unattributed"
        report["sourceChanges"] = {
            "changed": report["sourceIdentityAfter"] != report["sourceIdentity"],
            "attribution": "unknown/concurrent-unattributed" if report["sourceIdentityAfter"] != report["sourceIdentity"] else "none",
        }
        report["importInputsUnchanged"] = report["importInputChanges"]["changeCount"] == 0
        report["sourceUnchanged"] = (
            report["sourceIdentityAfter"] == report["sourceIdentity"]
            and report["importInputsUnchanged"]
        )
        context = TEST_JOB_CONTEXT.get()
        job = context[0] if context else {}
        passed = (
            final_status.ok
            and report["testIdentityVerified"]
            and cleanup_verified
            and str(test_data.get("status") or "").lower() == "completed"
            and test_data.get("failed") == 0
            and (not report["requireTests"] or int(test_data.get("total") or 0) > 0)
            and not bool(test_data.get("noTests"))
            and compile_errors.ok
            and (compile_errors.data or {}).get("total") == 0
            and console_errors.ok
            and report["sourceUnchanged"]
            and not job.get("cancelRequested")
            and not job.get("timedOut")
        )
        if passed:
            return self._finish_acceptance_report(report, True)
        return self._finish_acceptance_report(report, False, "UPILOT_ACCEPTANCE_FAILED", "Compile, test, cleanup, cancellation or source identity acceptance criteria were not met.")

    async def batch_diagnostics(self) -> ToolResponse:
        """Fetch window diagnostics, console summary, and editor state in one call."""
        request_id = new_id("req")
        results = await asyncio.gather(
            self.resource_window_diagnostics(),
            self.resource_console_summary(),
            self.resource_editor_state(),
            return_exceptions=True,
        )
        combined: dict = {}
        labels = ["windowDiagnostics", "consoleSummary", "editorState"]
        for label, r in zip(labels, results):
            if isinstance(r, Exception):
                combined[label] = {"error": str(r)}
            elif not r.ok:
                combined[label] = {"error": r.error.message if r.error else "unknown"}
            else:
                combined[label] = r.data
        return ok(request_id, combined)

    async def verify_window(
        self,
        window_title: str = "",
        include_screenshot: bool = True,
        instance_id: str = "",
        domain_generation: str = "",
        full_type_name: str = "",
    ) -> ToolResponse:
        """Verify one resolved EditorWindow and capture that same exact instance."""
        request_id = new_id("req")

        compile_r = await self.compile_wait(timeout_s=60, poll_interval_s=0.5)
        compile_data = (
            compile_r.data
            if compile_r.ok
            else {"error": compile_r.error.message if compile_r.error else "unknown"}
        )

        explicit_title = window_title.strip()
        explicit_type = full_type_name.strip()
        exact_id = str(instance_id).strip()
        requested_title = explicit_title or ("" if (exact_id or explicit_type) else "upilot")

        if exact_id:
            window_list_result = await self.editor_windows_list()
        elif explicit_type:
            window_list_result = await self.editor_windows_list(type_filter=explicit_type)
        else:
            window_list_result = await self.editor_windows_list(title_filter=requested_title)

        diag_results = await asyncio.gather(
            self.resource_window_diagnostics(),
            self.resource_console_summary(),
            return_exceptions=True,
        )

        window_match: dict = {
            "windowOpen": False,
            "requestedWindowTitle": requested_title,
            "requestedInstanceId": exact_id,
            "requestedDomainGeneration": domain_generation,
            "requestedFullTypeName": explicit_type,
            "identityScope": "domainBound" if domain_generation else "currentDomain",
            "source": "editor.windows.list",
        }
        resolved: dict | None = None
        if isinstance(window_list_result, Exception):
            window_match.update({"error": str(window_list_result)})
        elif not window_list_result.ok:
            window_match.update(
                {
                    "error": window_list_result.error.message if window_list_result.error else "unknown",
                    "code": window_list_result.error.code if window_list_result.error else "",
                }
            )
        else:
            data = window_list_result.data or {}
            windows = [item for item in data.get("windows") or [] if isinstance(item, dict)]
            if exact_id:
                windows = [item for item in windows if str(item.get("instanceId") or "") == exact_id]
            if explicit_type:
                windows = [item for item in windows if str(item.get("fullTypeName") or "") == explicit_type]
            if explicit_title and (exact_id or explicit_type):
                windows = [item for item in windows if str(item.get("title") or "") == explicit_title]

            if len(windows) == 1:
                resolved = windows[0]
                if domain_generation and str(resolved.get("domainGeneration") or "") != domain_generation:
                    window_match.update({
                        "code": "WINDOW_DOMAIN_MISMATCH",
                        "error": "The exact EditorWindow belongs to a different domainGeneration.",
                        "actualDomainGeneration": resolved.get("domainGeneration", ""),
                    })
                    resolved = None
                else:
                    first = resolved
                    window_match.update(
                        {
                            "windowOpen": True,
                            "matchedTitle": first.get("title", ""),
                            "matchedTypeName": first.get("typeName", ""),
                            "matchedFullTypeName": first.get("fullTypeName", ""),
                            "instanceId": first.get("instanceId", 0),
                            "domainGeneration": first.get("domainGeneration", ""),
                            "posX": first.get("posX", 0),
                            "posY": first.get("posY", 0),
                            "width": first.get("width", 0),
                            "height": first.get("height", 0),
                            "docked": first.get("docked", False),
                            "hasFocus": first.get("hasFocus", False),
                            "hasUIToolkit": first.get("hasUIToolkit", False),
                            "multipleMatches": False,
                            "matchCount": 1,
                        }
                    )
            elif len(windows) > 1:
                window_match.update({
                    "code": "WINDOW_AMBIGUOUS",
                    "error": "Multiple Unity EditorWindow instances matched; use instanceId.",
                    "matchCount": len(windows),
                    "multipleMatches": True,
                })
            else:
                mismatch_code = "WINDOW_NOT_FOUND"
                if exact_id and explicit_title:
                    mismatch_code = "EDITORWINDOW_TITLE_MISMATCH"
                elif exact_id and explicit_type:
                    mismatch_code = "EDITORWINDOW_TYPE_MISMATCH"
                window_match.update({"matchCount": 0, "code": mismatch_code})

        screenshot_data = None
        if include_screenshot and resolved is not None:
            try:
                ss_r = await self.fast_capture([{
                    "kind": "editorWindow", "targetId": "verified-window",
                    "instanceId": str(resolved["instanceId"]),
                    "domainGeneration": str(resolved["domainGeneration"]),
                    "fullTypeName": str(resolved["fullTypeName"]),
                }], optional_attachment=True)
                if ss_r.ok:
                    screenshot_data = ss_r.data
                else:
                    screenshot_data = {
                        "error": ss_r.error.message if ss_r.error else "unknown",
                        "code": ss_r.error.code if ss_r.error else "",
                    }
            except Exception as e:
                screenshot_data = {"error": str(e)}
        elif include_screenshot:
            screenshot_data = {
                "code": window_match.get("code", "WINDOW_NOT_FOUND"),
                "error": "Screenshot was not dispatched because exact window selection failed.",
                "sideEffectsMayHaveOccurred": False,
            }

        combined: dict = {"compileWait": compile_data, "windowMatch": window_match}
        labels = ["windowDiagnostics", "consoleSummary"]
        for label, r in zip(labels, diag_results):
            if isinstance(r, Exception):
                combined[label] = {"error": str(r)}
            elif not r.ok:
                combined[label] = {"error": r.error.message if r.error else "unknown"}
            else:
                combined[label] = r.data


        if screenshot_data is not None:
            combined["screenshot"] = screenshot_data

        return ok(request_id, combined)

    @journal_request
    async def flow_validate(self, request: dict) -> ToolResponse:
        # Unity owns parsing, Step discovery and effective argument validation.
        # The request journal redacts credentials; parsing and validation stay in Unity.
        return await self.dispatcher.call(
            new_id("req"), "automation.flow.source.validate",
            {"requestJson": json.dumps(request, ensure_ascii=False, allow_nan=False)}, timeout_ms=60000,
        )

    @journal_request
    async def flow_yaml_import(self, request: dict) -> ToolResponse:
        from ..flow_native_yaml import import_flow_yaml
        return await import_flow_yaml(self, request)

    async def flow_control(self, operation_id: str, run_id: str, command_id: str, command: str) -> ToolResponse:
        if (any(type(value) is not str or not value.strip() for value in (operation_id, run_id, command_id))
                or command not in {"Pause", "Resume", "SingleStep"}):
            return fail(new_id("req"), "FLOW_CONTROL_INVALID", "Exact original identities and a current control kind are required.", {})
        return await self.dispatcher.call(new_id("req"), "automation.flow.control", {
            "operationId": operation_id, "runId": run_id, "commandId": command_id, "command": command}, timeout_ms=30000)

    async def flow_status(self, batch_id: str = "", run_id: str = "", detail_level: str = "summary") -> ToolResponse:
        if (any(type(value) is not str for value in (batch_id, run_id, detail_level))
                or detail_level not in {"summary", "full"}):
            return fail(new_id("req"), "FLOW_STATUS_INVALID", "Use exact optional batchId/runId and summary|full.", {})
        def read():
            return self.dispatcher.call(new_id("req"), "automation.flow.status", {
                "batchId": batch_id, "runId": run_id, "detailLevel": detail_level}, timeout_ms=30000)
        observer = getattr(getattr(getattr(self, "server", None), "state", None), "flow_deadline", None)
        if observer is None:
            return await read()
        expired, reply = await observer.observe_call(read, batch_id, run_id)
        return ok(new_id("req"), expired) if expired is not None else reply

    async def flow_reset(self, expected: dict, reason: str) -> ToolResponse:
        refresh_config_if_changed()
        if not CONFIG.write_access_approved:
            return fail(new_id("req"), "WRITE_ACCESS_NOT_APPROVED", "Flow reset requires project write access.", {})
        fields = {"projectPath", "serviceLifecycleId", "generation", "batchId", "suiteRunId", "pendingIntentIds"}
        if (type(expected) is not dict or set(expected) != fields
                or any(type(expected[key]) is not str for key in fields - {"pendingIntentIds"})
                or any(not expected[key].strip() for key in ("projectPath", "serviceLifecycleId", "generation"))
                or type(expected["pendingIntentIds"]) is not list
                or any(type(value) is not str or not value.strip() for value in expected["pendingIntentIds"])
                or type(reason) is not str or not reason.strip() or len(reason) > 512):
            return fail(new_id("req"), "FLOW_RESET_INVALID", "Supply the original status.resetTarget and a nonblank reason (at most 512 characters).", {})
        return await self.dispatcher.call(new_id("req"), "automation.flow.reset", {
            "expected": expected, "reason": reason}, timeout_ms=30000)

    async def monohook_tracing_status(self) -> ToolResponse:
        return await self.dispatcher.call(
            new_id("req"), "monohook.tracing.status", {}, timeout_ms=30000
        )

    async def monohook_tracing_configure(
        self,
        point_ids: list[str] | None = None,
        update_point_enabled: bool = False,
        enabled: bool = False,
        set_stack_trace_capture_mode: bool = False,
        stack_trace_capture_mode: str = "Disabled",
        update_point_stack_trace_selection: bool = False,
        capture_stack_trace: bool = False,
        update_per_object_rate_limit: bool = False,
        enable_per_object_rate_limit: bool = False,
        max_events_per_object_per_second: int = 100,
        update_duplicate_suppression: bool = False,
        suppress_duplicate_events: bool = False,
        duplicate_event_window_milliseconds: int = 100,
        set_master_enabled: bool = False,
        master_enabled: bool = True,
        update_auto_inject_enabled: bool = False,
        auto_inject_enabled: bool = False,
        set_global_filter_profile: bool = False,
        global_filter_profile_id: str = "",
        update_point_filter_overrides_enabled: bool = False,
        point_filter_overrides_enabled: bool = False,
        update_point_filter_profile: bool = False,
        point_filter_profile_id: str = "",
        replace_filter_profiles: bool = False,
        filter_profiles: list[dict] | None = None,
        reset_filter_statistics: bool = False,
        apply: bool = False,
    ) -> ToolResponse:
        return await self.dispatcher.call(
            new_id("req"),
            "monohook.tracing.configure",
            {
                "pointIds": point_ids or [],
                "updatePointEnabled": update_point_enabled,
                "enabled": enabled,
                "setStackTraceCaptureMode": set_stack_trace_capture_mode,
                "stackTraceCaptureMode": stack_trace_capture_mode,
                "updatePointStackTraceSelection": update_point_stack_trace_selection,
                "captureStackTrace": capture_stack_trace,
                "updatePerObjectRateLimit": update_per_object_rate_limit,
                "enablePerObjectRateLimit": enable_per_object_rate_limit,
                "maxEventsPerObjectPerSecond": max_events_per_object_per_second,
                "updateDuplicateSuppression": update_duplicate_suppression,
                "suppressDuplicateEvents": suppress_duplicate_events,
                "duplicateEventWindowMilliseconds": duplicate_event_window_milliseconds,
                "setMasterEnabled": set_master_enabled,
                "masterEnabled": master_enabled,
                "updateAutoInjectEnabled": update_auto_inject_enabled,
                "autoInjectEnabled": auto_inject_enabled,
                "setGlobalFilterProfile": set_global_filter_profile,
                "globalFilterProfileId": global_filter_profile_id,
                "updatePointFilterOverridesEnabled": update_point_filter_overrides_enabled,
                "pointFilterOverridesEnabled": point_filter_overrides_enabled,
                "updatePointFilterProfile": update_point_filter_profile,
                "pointFilterProfileId": point_filter_profile_id,
                "replaceFilterProfiles": replace_filter_profiles,
                "filterProfiles": filter_profiles or [],
                "resetFilterStatistics": reset_filter_statistics,
                "apply": apply,
            },
            timeout_ms=30000,
        )

    async def monohook_tracing_events(
        self, max_count: int = 100, consume: bool = False, diagnostic_session_id: str = "",
        property_name: str = "", observation_source: str = ""
    ) -> ToolResponse:
        payload = {"maxCount": max_count, "consume": consume}
        # Preserve the original payload for clients that do not request UI filters.
        if diagnostic_session_id:
            payload["diagnosticSessionId"] = diagnostic_session_id
        if property_name:
            payload["propertyName"] = property_name
        if observation_source:
            payload["observationSource"] = observation_source
        return await self.dispatcher.call(
            new_id("req"),
            "monohook.tracing.events",
            payload,
            timeout_ms=30000,
        )

    async def monohook_tracing_ui_start(self, request_id: str, expected_service_lifetime: str,
            target_instance_ids: list[str], property_names: list[str], scope: str = "object",
            capture_calls: bool = True, sample_deltas: bool = False, duration_seconds: float = 30,
            cleanup_seconds: float = 10, only_changed: bool = False, include_unknown: bool = True,
            capture_stack_trace: bool = False, stack_trace_max_frames: int = 16,
            stack_trace_sample_every_n: int = 1) -> ToolResponse:
        from ..monohook_ui_contract import UiTraceStartRequest
        from pydantic import ValidationError
        call_id = new_id("req")
        try:
            payload = UiTraceStartRequest.model_validate({"requestId": request_id,
                "expectedServiceLifetime": expected_service_lifetime, "targetInstanceIds": target_instance_ids,
                "propertyNames": property_names, "scope": scope, "captureCalls": capture_calls,
                "sampleDeltas": sample_deltas, "durationSeconds": duration_seconds, "cleanupSeconds": cleanup_seconds,
                "onlyChanged": only_changed, "includeUnknown": include_unknown, "captureStackTrace": capture_stack_trace,
                "stackTraceMaxFrames": stack_trace_max_frames, "stackTraceSampleEveryN": stack_trace_sample_every_n}).wire()
        except (ValueError, ValidationError):
            return fail(call_id, "TRACER_UI_INVALID_REQUEST", "Invalid UI diagnostic identity, targets, properties or budget.")
        # expectedServiceLifetime is the Unity controller lifetime, not the Python Server lifecycle ID.
        # Unity performs owner admission. No retries, settings changes or session reconstruction here.
        return await self.dispatcher.call(call_id, "monohook.tracing.ui.start", payload, timeout_ms=30000)

    async def monohook_tracing_ui_stop(self, diagnostic_session_id: str) -> ToolResponse:
        from ..assetprobe_contract import OperationIdentity
        from pydantic import TypeAdapter, ValidationError
        call_id = new_id("req")
        try:
            TypeAdapter(OperationIdentity).validate_python(diagnostic_session_id)
        except ValidationError:
            return fail(call_id, "TRACER_UI_INVALID_REQUEST", "Supply the original diagnosticSessionId.")
        return await self.dispatcher.call(call_id, "monohook.tracing.ui.stop",
            {"diagnosticSessionId": diagnostic_session_id}, timeout_ms=30000)
