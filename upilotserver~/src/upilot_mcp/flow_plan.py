"""Flow request wire checks only. Unity Core owns compilation and execution."""
from __future__ import annotations

import math
import json
import hashlib
import re

PLAN_FIELDS = ("stepPlan", "suitePlan", "flowPlan")
FLOW_HASH_FORMAT = "upilot-flow-plan-json/1"
_SHA256 = re.compile(r"[0-9a-f]{64}\Z")
_FLOW_FIELDS = frozenset({
    "format", "schemaVersion", "name", "subtitle", "budget", "requirements", "caseDefinitions",
    "suite", "selection", "fixtureGroups", "source", "sourceMap", "executionPolicy", "continueOnCaseFailure",
    "timeoutDefaults",
})


def _positive_finite(value: object) -> bool:
    if type(value) not in (int, float):
        return False
    try:
        return value > 0 and math.isfinite(value)
    except OverflowError:
        return False


def is_utf8_text(value: str) -> bool:
    """Reject surrogate code points without replacing or normalizing the input."""
    try:
        value.encode("utf-8")
        return True
    except UnicodeEncodeError:
        return False


def present_plan_fields(job: dict) -> tuple[str, ...]:
    """Presence, including null, selects a contract; truthiness never does."""
    return tuple(field for field in PLAN_FIELDS if field in job)


def _fixture_request_errors(groups: object, error) -> None:
    """Closed wire shapes only; provider support, schema and execution semantics belong to Core."""
    def fields(value, path, required, optional=()):
        if type(value) is not dict:
            error(path, "Expected an object.")
            return False
        missing = set(required) - set(value)
        unknown = set(value) - set(required) - set(optional)
        for name in sorted(missing):
            error(path + "." + name, "Required fixture wire field is missing.")
        for name in sorted(unknown):
            error(path + "." + name, "Unknown fixture wire field.")
        return not missing and not unknown

    def text(value, path):
        if type(value) is not str or not value.strip():
            error(path, "Expected a non-empty string.")

    def positive_integer(value, path):
        if type(value) is not int or value <= 0:
            error(path, "Expected a positive integer.")

    if type(groups) is not list:
        error("flowPlan.fixtureGroups", "Expected an array of fixture declarations.")
        return
    for index, group in enumerate(groups):
        path = f"flowPlan.fixtureGroups[{index}]"
        if not fields(group, path, ("contractVersion", "groupId", "selectionIds", "host", "uiSession",
                                    "sharedStateSchema", "sharedStateDefaults"), ("budget", "lifecyclePolicy")):
            continue
        contract = group["contractVersion"]
        if type(contract) is not int or contract not in (1, 2):
            error(path + ".contractVersion", "Expected fixture declaration contractVersion 1 or 2.")
        text(group["groupId"], path + ".groupId")
        rows = group["selectionIds"]
        if type(rows) is not list or not rows:
            error(path + ".selectionIds", "Expected a non-empty array of selection identity strings.")
        else:
            for ordinal, row in enumerate(rows):
                text(row, f"{path}.selectionIds[{ordinal}]")
        host = group["host"]
        if fields(host, path + ".host", ("kind", "typeName", "acquisitionPolicy", "closePolicy"), ("windowHandle",)):
            for field, value in host.items():
                text(value, path + ".host." + field)
        session = group["uiSession"]
        if fields(session, path + ".uiSession", ("providerId",)):
            text(session["providerId"], path + ".uiSession.providerId")
        for field in ("sharedStateSchema", "sharedStateDefaults"):
            if type(group[field]) is not dict:
                error(path + "." + field, "Expected an object; Core validates fixture shared-state schema/default semantics.")
        if "budget" in group:
            budget = group["budget"]
            if fields(budget, path + ".budget", (), ("acquireMs", "releaseMs")):
                for field, value in budget.items():
                    positive_integer(value, path + ".budget." + field)
        if contract == 1:
            if "lifecyclePolicy" in group:
                error(path + ".lifecyclePolicy", "Definition-only fixture contract 1 cannot declare runtime operations.")
            continue
        if contract != 2:
            continue
        lifecycle = group.get("lifecyclePolicy")
        lifecycle_path = path + ".lifecyclePolicy"
        if not fields(lifecycle, lifecycle_path, ("version", "providerId", "acquire", "release")):
            continue
        if type(lifecycle["version"]) is not int or lifecycle["version"] != 1:
            error(lifecycle_path + ".version", "Expected fixture lifecycle wire version 1.")
        text(lifecycle["providerId"], lifecycle_path + ".providerId")
        for phase in ("acquire", "release"):
            sequence = lifecycle[phase]
            phase_path = lifecycle_path + "." + phase
            if type(sequence) is not list or (phase == "acquire" and not sequence):
                error(phase_path, "Expected an operation array; acquisition must contain at least one operation.")
                continue
            for ordinal, operation in enumerate(sequence):
                operation_path = f"{phase_path}[{ordinal}]"
                if not fields(operation, operation_path, ("key", "resource", "operation", "arguments")):
                    continue
                for field in ("key", "resource", "operation"):
                    text(operation[field], operation_path + "." + field)
                if type(operation["arguments"]) is not dict:
                    error(operation_path + ".arguments", "Expected an opaque JSON arguments object; Core/provider validates semantics.")


def flow_execution_policy_errors(value: object) -> list[dict]:
    """Typed wire validation only. Core owns policy semantics and execution."""
    errors = []
    def error(path, message):
        errors.append({"path": "flowPlan.executionPolicy" + path, "code": "FLOW_EXECUTION_POLICY_INVALID", "message": message})
    if type(value) is not dict or set(value) != {"contract", "configurationPolicy", "configurationIdentity", "runOptions", "sourceGroups"}:
        error("", "Expected the complete execution-policy/2 object.")
        return errors
    if value.get("contract") not in {"upilot.flow.execution-policy/2", "upilot.flow.execution-policy/3"} or value.get("configurationPolicy") != "project-defaults":
        error(".contract", "Unsupported execution policy contract or configuration policy.")
    if not is_flow_hash(value.get("configurationIdentity")):
        error(".configurationIdentity", "Expected the original configuration snapshot SHA256.")
    groups = value.get("sourceGroups")
    if type(groups) is not list or not groups or len(groups) > 1000:
        error(".sourceGroups", "Expected the ordered source group receipts.")
    else:
        source_ids, selection_ids = set(), set()
        for index, group in enumerate(groups):
            path = ".sourceGroups[" + str(index) + "]"
            if type(group) is not dict or set(group) != {"sourceId", "selectionIds"}:
                error(path, "Expected sourceId and selectionIds only.")
                continue
            source_id, rows = group["sourceId"], group["selectionIds"]
            if type(source_id) is not str or not source_id or source_id in source_ids:
                error(path + ".sourceId", "Expected a unique non-empty source ID.")
            else:
                source_ids.add(source_id)
            if type(rows) is not list or not rows or any(type(row) is not str or not row for row in rows):
                error(path + ".selectionIds", "Expected non-empty selection identity strings.")
            elif len(set(rows)) != len(rows) or selection_ids.intersection(rows):
                error(path + ".selectionIds", "Source selections cannot overlap or repeat.")
            else:
                selection_ids.update(rows)
    boolean_fields = {"Headed", "DebugOnFailure", "StopOnFirstFailure", "ContinueOnStepFailure", "ScreenshotOnFailure",
        "RequireOfficialHost", "RequireOfficialPointerDriver", "RequireInputSystemKeyboardDriver", "Unattended",
        "EnableVerboseLog", "GenerateSingleReport"}
    integer_fields = {"DefaultTimeoutMs": (100, 600000), "PreStepDelayMs": (0, 60000),
        "PauseTimeoutMs": (0, 3600000),
        "CaseIndex": (0, 2147483647), "TotalCases": (0, 2147483647)}
    string_fields = {"ReportOutputPath", "ScreenshotPath", "ExecutionSource", "PauseTimeoutPolicy"}
    if value.get("contract") == "upilot.flow.execution-policy/3":
        string_fields.add("LogLevel")
    options = value.get("runOptions")
    if type(options) is not dict or set(options) != boolean_fields | set(integer_fields) | string_fields:
        error(".runOptions", "Expected every current FlowRunOptions field and no unknown fields.")
        return errors
    if "LogLevel" in string_fields and options.get("LogLevel") not in ("Debug", "Info", "Warning", "Error", "Exception"):
        error(".runOptions.LogLevel", "Expected Debug, Info, Warning, Error or Exception.")
    for name in sorted(boolean_fields):
        if type(options[name]) is not bool:
            error(".runOptions." + name, "Expected a boolean.")
    for name, (minimum, maximum) in integer_fields.items():
        if type(options[name]) is not int or not minimum <= options[name] <= maximum:
            error(".runOptions." + name, "Expected an integer in the declared range.")
    for name in sorted(string_fields):
        if type(options[name]) is not str:
            error(".runOptions." + name, "Expected a string.")
    return errors


def valid_selection_tier(value: object) -> bool:
    return type(value) is int and 0 <= value <= 2_147_483_647


def authored_selection(plan: dict) -> tuple[str, object]:
    """Project the declared row array for wire/identity checks; never rewrite the source."""
    if "suite" not in plan:
        return "selection", plan.get("selection")
    suite = plan["suite"]
    return ("suite.items", suite.get("items")) if isinstance(suite, dict) else ("suite", suite)


def flow_request_errors(job: dict) -> list[dict]:
    errors: list[dict] = []

    def error(path: str, message: str, code: str = "FLOW_PLAN_INVALID") -> None:
        errors.append({"path": path, "code": code, "message": message})

    fields = present_plan_fields(job)
    retired = [field for field in ("stepPlan", "suitePlan") if field in job]
    if retired:
        for field in retired:
            error(field, "Explicitly import into FlowPlan v2 and use jobSpec.flowPlan.", "FLOW_LEGACY_PLAN_RETIRED")
        return errors
    if fields != ("flowPlan",):
        error("flowPlan", "Exactly one flowPlan is required.", "FLOW_PLAN_REQUIRED")
        return errors
    if any(field in job for field in ("startCall", "statusCall", "cancelCall")):
        error("flowPlan", "flowPlan and handwritten calls are mutually exclusive.", "STEP_PLAN_CALLS_CONFLICT")
    plan = job["flowPlan"]
    if not isinstance(plan, dict):
        error("flowPlan", "Expected a FlowPlan v2 request object.")
        return errors

    if "artifactRules" in job:
        rules = job["artifactRules"]
        if not isinstance(rules, dict) or set(rules) - {"readReportTailLines"}:
            error("artifactRules", "Only readReportTailLines is supported; files must declare kind=file and path in status artifacts.")
        elif "readReportTailLines" in rules and (type(rules["readReportTailLines"]) is not int or rules["readReportTailLines"] < 0):
            error("artifactRules.readReportTailLines", "Expected a non-negative integer.")

    # Walk input data, not the execution tree. Do not resolve actions, branches,
    # outputs, providers, implementation identities, defaults or effective budgets.
    pending = [(plan, "flowPlan", 0)]
    count = 0
    while pending:
        value, path, depth = pending.pop()
        count += 1
        if depth > 64 or count > 100000:
            error(path, "Flow request exceeds the JSON depth or value-count limit.")
            return errors
        if type(value) is dict:
            if any(type(key) is not str for key in value):
                error(path, "JSON object keys must be strings.")
                return errors
            if any(not is_utf8_text(key) for key in value):
                # Keep the parent path: copying the invalid key into the error
                # would make the diagnostic itself impossible to send as UTF-8.
                error(path, "JSON object keys must be representable as UTF-8.")
                return errors
            pending.extend((item, path + "." + key, depth + 1) for key, item in value.items())
        elif type(value) is list:
            pending.extend((item, f"{path}[{index}]", depth + 1) for index, item in enumerate(value))
        elif type(value) is str:
            if not is_utf8_text(value):
                error(path, "JSON strings must be representable as UTF-8.")
                return errors
        elif value is None or type(value) in (bool, int):
            continue
        elif type(value) is float and math.isfinite(value):
            continue
        else:
            error(path, "Expected finite JSON data.")
            return errors

    for field in sorted(set(plan) - _FLOW_FIELDS):
        error("flowPlan." + field, "Unknown FlowPlan request field.")
    if plan.get("format") != "upilot.flow":
        error("flowPlan.format", "Expected upilot.flow.")
    if type(plan.get("schemaVersion")) is not int or plan["schemaVersion"] != 2:
        error("flowPlan.schemaVersion", "Only FlowPlan schemaVersion 2 is supported.", "FLOW_PLAN_SCHEMA_UNSUPPORTED")
    if "name" in plan and (not isinstance(plan["name"], str) or not plan["name"].strip()):
        error("flowPlan.name", "Expected a non-empty name.")
    if "subtitle" in plan and not isinstance(plan["subtitle"], str):
        error("flowPlan.subtitle", "Expected a string.")
    if "continueOnCaseFailure" in plan and type(plan["continueOnCaseFailure"]) is not bool:
        error("flowPlan.continueOnCaseFailure", "Expected a boolean.")
    if "timeoutDefaults" in plan and not isinstance(plan["timeoutDefaults"], dict):
        error("flowPlan.timeoutDefaults", "Expected an object; Unity Core validates the timeout defaults.")
    budget = plan.get("budget")
    if (not isinstance(budget, dict) or not {"totalMs"} <= set(budget)
            or set(budget) - {"totalMs", "reportTimeoutMs"}
            or type(budget.get("totalMs")) is not int or budget["totalMs"] <= 0):
        error("flowPlan.budget", "Expected a positive integer totalMs cap and optional reportTimeoutMs; Core resolves the effective budget.")
    if isinstance(budget, dict) and "reportTimeoutMs" in budget:
        value = budget["reportTimeoutMs"]
        if type(value) is not int or value <= 0 or value > 2147483647:
            error("flowPlan.budget.reportTimeoutMs", "Expected a positive Int32 duration in milliseconds.")
    requirements = plan.get("requirements", {})
    if not isinstance(requirements, dict):
        error("flowPlan.requirements", "Expected an object.")
    else:
        if set(requirements) - {"editorModes", "requiresReady"}:
            error("flowPlan.requirements", "Unknown requirements field.")
        if "requiresReady" in requirements and type(requirements["requiresReady"]) is not bool:
            error("flowPlan.requirements.requiresReady", "Expected a boolean.")
        if "editorModes" in requirements:
            modes = requirements["editorModes"]
            if not isinstance(modes, list) or not modes or not all(isinstance(v, str) and v.strip() for v in modes):
                error("flowPlan.requirements.editorModes", "Expected a non-empty array of mode names.")
    definitions = plan.get("caseDefinitions")
    if not isinstance(definitions, list) or not definitions:
        error("flowPlan.caseDefinitions", "Expected a non-empty array of Case definitions.")
    else:
        for index, definition in enumerate(definitions):
            path = f"flowPlan.caseDefinitions[{index}]"
            if not isinstance(definition, dict):
                error(path, "Expected a Case definition object.")
            else:
                if "subtitle" in definition and not isinstance(definition["subtitle"], str):
                    error(path + ".subtitle", "Expected a string.")
                if not isinstance(definition.get("caseId"), str) or not definition["caseId"].strip():
                    error(path + ".caseId", "Expected a non-empty definition ID.")
                for phase in ("normal", "finally"):
                    if not isinstance(definition.get(phase), dict):
                        error(path + "." + phase, "Expected a control-tree object; Core validates node semantics.")
    field, selection = authored_selection(plan)
    suite = plan.get("suite")
    if "suite" in plan and "selection" in plan:
        error("flowPlan.suite", "Declare either suite or the selection alias, not both.", "FLOW_SUITE_ALIAS_CONFLICT")
    elif not isinstance(selection, list) or not selection:
        error(f"flowPlan.{field}", "Expected a non-empty ordered selection array.")
    else:
        for index, item in enumerate(selection):
            path = f"flowPlan.{field}[{index}]"
            if not isinstance(item, dict) or set(item) - {"selectionId", "caseId", "inputs", "subtitle", "tier"}:
                error(path, "Expected a selection object with selectionId, caseId and inputs.")
                continue
            if "subtitle" in item and not isinstance(item["subtitle"], str):
                error(path + ".subtitle", "Expected a string.")
            if not valid_selection_tier(item.get("tier", 0)):
                error(path + ".tier", "Expected a non-negative Int32.", "FLOW_SELECTION_TIER_INVALID")
            for key in ("selectionId", "caseId"):
                if not isinstance(item.get(key), str) or not item[key].strip():
                    error(path + "." + key, "Expected a non-empty identity.")
            if not isinstance(item.get("inputs"), dict):
                error(path + ".inputs", "Expected an object; Core validates parameter bindings.")
    if isinstance(suite, dict):
        for key in sorted(set(suite) - {"group", "items", "skipIntermediateFinally"}):
            error(f"flowPlan.suite.{key}", "Unknown suite field.")
        if "skipIntermediateFinally" in suite and not isinstance(suite["skipIntermediateFinally"], bool):
            error("flowPlan.suite.skipIntermediateFinally", "Expected a boolean.", "FLOW_SUITE_POLICY_INVALID")
        if "group" in suite and not isinstance(suite["group"], str):
            error("flowPlan.suite.group", "Expected a string; Core validates the group name.", "FLOW_SUITE_GROUP_INVALID")
    if "fixtureGroups" in plan:
        _fixture_request_errors(plan["fixtureGroups"], error)
    if "executionPolicy" in plan:
        errors.extend(flow_execution_policy_errors(plan["executionPolicy"]))
    for field in ("source", "sourceMap"):
        if field in plan and not isinstance(plan[field], dict):
            error("flowPlan." + field, "Expected a diagnostic metadata object.")

    hash_fields = [field for field in ("expectedPlanHash", "hashFormat") if field in job]
    if hash_fields:
        if not is_flow_hash(job.get("expectedPlanHash")):
            error("expectedPlanHash", "Expected a lowercase SHA256 digest supplied by Core.")
        if job.get("hashFormat") != FLOW_HASH_FORMAT:
            error("hashFormat", "Unsupported or missing Flow hash format.", "FLOW_PLAN_SCHEMA_UNSUPPORTED")
    for field in ("timeoutSec", "pollIntervalSec"):
        if field in job and not _positive_finite(job[field]):
            error(field, "Expected a finite positive number.")
    capture = job.get("consoleCapture", {})
    if not isinstance(capture, dict):
        error("consoleCapture", "Expected an object.")
    else:
        for field in ("enabled", "includeStackTrace", "excludeUPilot", "clearUnityConsole"):
            if field in capture and type(capture[field]) is not bool:
                error("consoleCapture." + field, "Expected a boolean.")
        if capture.get("enabled") is True:
            error("consoleCapture.enabled", "Flow Capture belongs to the Core Case owner; outer Capture must be disabled.", "FLOW_CAPTURE_OWNERSHIP_CONFLICT")
    cleanup = job.get("cleanup", {})
    if not isinstance(cleanup, dict):
        error("cleanup", "Expected an object.")
    else:
        if "requireEditMode" in cleanup and type(cleanup["requireEditMode"]) is not bool:
            error("cleanup.requireEditMode", "Expected a boolean.")
        if "timeoutSec" in cleanup and not _positive_finite(cleanup["timeoutSec"]):
            error("cleanup.timeoutSec", "Expected a finite positive number.")
    if "failOnUnexpectedPlayModeExit" in job and type(job["failOnUnexpectedPlayModeExit"]) is not bool:
        error("failOnUnexpectedPlayModeExit", "Expected a boolean.")
    return errors


def is_flow_hash(value: object) -> bool:
    return isinstance(value, str) and _SHA256.fullmatch(value) is not None


def flow_validation_contract_error(data: object) -> str:
    """Validate Core's preview evidence without compiling or generating a hash."""
    if not isinstance(data, dict) or data.get("ok") is not True:
        return "Core did not return an explicit successful validation result."
    if type(data.get("schemaVersion")) is not int or data["schemaVersion"] != 2:
        return "Core did not return Flow validation schemaVersion 2."
    if "executionSupported" in data and type(data["executionSupported"]) is not bool:
        return "Core executionSupported must be an explicit boolean when present."
    budget = data.get("budgetSeconds")
    if not _positive_finite(budget):
        return "Core did not return an authoritative finite positive budgetSeconds."
    if data.get("hashFormat") != FLOW_HASH_FORMAT or not is_flow_hash(data.get("planHash")):
        return "Core did not return a supported hash format and plan digest."
    if not isinstance(data.get("canonicalJson"), str) or not data["canonicalJson"].strip():
        return "Core did not return its canonical compiled plan bytes."
    try:
        canonical_bytes = data["canonicalJson"].encode("utf-8")
    except UnicodeEncodeError:
        return "Core canonical compiled plan cannot be represented as UTF-8."
    if hashlib.sha256(canonical_bytes).hexdigest() != data["planHash"]:
        return "Core planHash does not match the exact canonical UTF-8 bytes."
    try:
        def reject_constant(value):
            raise ValueError(value)
        def finite_float(value):
            number = float(value)
            if not math.isfinite(number):
                raise ValueError("Non-finite JSON number")
            return number
        compiled = json.loads(data["canonicalJson"], parse_constant=reject_constant, parse_float=finite_float)
        if not isinstance(compiled, dict):
            return "Core canonical compiled plan must be a JSON object."
        pending = [compiled]
        while pending:
            value = pending.pop()
            if isinstance(value, dict):
                if any(not is_utf8_text(key) for key in value):
                    return "Core canonical compiled plan contains object keys that cannot be represented as UTF-8."
                pending.extend(value.values())
            elif isinstance(value, list):
                pending.extend(value)
            elif isinstance(value, str) and not is_utf8_text(value):
                return "Core canonical compiled plan contains strings that cannot be represented as UTF-8."
    except (ValueError, RecursionError):
        return "Core canonical compiled plan is not finite JSON."
    return ""
