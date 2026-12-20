from __future__ import annotations


from dataclasses import asdict, dataclass
from typing import Any, Awaitable, Callable, get_type_hints
import inspect
import re
import unicodedata
from copy import deepcopy

from pydantic import TypeAdapter, ValidationError

from .models import ToolResponse
from .protocol import new_id
from .responses import fail
from .config import CONFIG, refresh_config_if_changed
from .maintenance_admission import tool_block


ToolHandler = Callable[..., Awaitable[ToolResponse]]
WriteAccessPredicate = Callable[[dict[str, Any]], bool]
REGISTRY_VERSION = 20
_PUBLIC_TOOL_HANDLERS: dict[str, Any] = {}

# These tools previously exposed facade spellings through the discovery proxy.
# Keep only those existing aliases; direct MCP calls still require public names.
_LEGACY_PROXY_ARGUMENT_TOOLS = frozenset({
    "unity_build_start", "unity_flow_control", "unity_monohook_tracing_configure",
    "unity_monohook_tracing_events", "unity_reflection_call", "unity_reflection_find",
    "unity_reflection_operation_cancel", "unity_reflection_operation_status",
    "unity_reflection_operation_wait", "unity_screenshot_compare",
    "unity_screenshot_pixel_stats", "unity_type_exists",
})
_SEARCH_ALIASES = {
    "unity_fast_capture": ("截图", "截屏", "screenshot", "take screenshot"),
    "unity_snapshot_capture": ("证据截图", "同步快照", "capture snapshot"),
    "unity_screenshot_compare": ("截图对比", "图像比较", "compare screenshots"),
    "unity_screenshot_pixel_stats": ("像素统计", "黑屏分析"),
    "unity_compile_errors": ("编译错误", "编译报错", "compile errors"),
    "unity_console_search_logs": ("查询日志", "控制台日志", "search logs"),
    "unity_automation_tests_catalog": ("测试目录", "测试项", "步骤目录", "flow catalog"),
    "unity_type_exists": ("类型是否存在", "type exists"),
}


def without_schema_titles(schema: Any) -> Any:
    """Remove display annotations only, preserving properties/defaults named title."""
    if not isinstance(schema, dict):
        return deepcopy(schema)
    result = deepcopy(schema)
    result.pop("title", None)
    for key in ("properties", "patternProperties", "$defs", "definitions", "dependentSchemas"):
        if isinstance(result.get(key), dict):
            result[key] = {name: without_schema_titles(value) for name, value in result[key].items()}
    for key in ("items", "additionalItems", "additionalProperties", "contains", "not", "if", "then", "else",
                "propertyNames", "unevaluatedItems", "unevaluatedProperties", "anyOf", "allOf", "oneOf", "prefixItems"):
        value = result.get(key)
        if isinstance(value, dict):
            result[key] = without_schema_titles(value)
        elif isinstance(value, list):
            result[key] = [without_schema_titles(item) for item in value]
    return result

# Native Flow plans are enabled; arbitrary callback Operations and Task wrappers remain suspended.
GENERIC_ORCHESTRATION_DISABLED = "GENERIC_ORCHESTRATION_DISABLED"
GENERIC_ORCHESTRATION_REASON = "仅允许 UPilot 原生 FlowPlan；旧通用回调编排及 Task 包装入口仍暂停"
GENERIC_ORCHESTRATION_NEXT_ACTION = (
    "Submit one complete jobSpec.flowPlan through "
    "unity_operation_validate/start using the current FlowPlan v2. Flow requires a supported Core. "
    "Do not use handwritten callbacks or Task wrappers; standalone jobs use dedicated tools."
)
_PAUSED_ORCHESTRATION_METHODS = frozenset({"operation_start", "operation_validate"})


def generic_orchestration_disabled(request_id: str) -> ToolResponse:
    return fail(request_id, GENERIC_ORCHESTRATION_DISABLED, GENERIC_ORCHESTRATION_REASON,
                {"nextAction": GENERIC_ORCHESTRATION_NEXT_ACTION})


def task_target_retryable(name: str, arguments: dict | None) -> bool:
    """Only retry a known leaf operation; a discovery proxy inherits the leaf's risk."""
    descriptor = REGISTRY.resolve(name)
    if descriptor is not None and descriptor.facade_method == "tool_call":
        args = arguments or {}
        target = args.get("toolName", args.get("tool_name")) if isinstance(args, dict) else None
        descriptor = REGISTRY.resolve(target.strip()) if isinstance(target, str) else None
    return bool(descriptor and descriptor.idempotent and not descriptor.destructive
                and descriptor.facade_method not in {"task_start", "task_execute", "tool_call"})


def disabled_orchestration_target(public_name: str, args: dict | None = None) -> bool:
    """Resolve only known structured wrappers. Never inspect user code or invoke it."""
    seen: set[int] = set()
    task_wrapper = False
    while True:
        descriptor = REGISTRY.resolve(public_name) if isinstance(public_name, str) else None
        if descriptor is None:
            return False
        if descriptor.facade_method in _PAUSED_ORCHESTRATION_METHODS:
            job = args.get("jobSpec", args.get("job_spec")) if isinstance(args, dict) else None
            return task_wrapper or not isinstance(job, dict) or not any(key in job for key in ("stepPlan", "suitePlan", "flowPlan"))
        if descriptor.facade_method not in {"tool_call", "task_start", "task_execute"} or not isinstance(args, dict):
            return False
        if id(args) in seen:
            return False
        seen.add(id(args))
        task_wrapper |= descriptor.facade_method in {"task_start", "task_execute"}
        public_name = args.get("toolName", args.get("tool_name"))
        args = args.get("args") if descriptor.facade_method == "tool_call" else args.get("toolArgs", args.get("tool_args"))



@dataclass(frozen=True, slots=True)
class ToolDescriptor:
    name: str
    facade_method: str
    category: str
    idempotent: bool = True
    destructive: bool = False
    requires_unity_connection: bool = True
    requires_write_access: bool = False
    write_access_predicate: WriteAccessPredicate | None = None
    write_access_condition: str = ""
    play_mode_policy: str = "allowed"
    required_editor_mode: str = "any"
    feature: str = "core"
    timeout_ms: int = 30000
    capability_requirements: tuple[str, ...] = ()
    aliases: tuple[str, ...] = ()

    def to_dict(self) -> dict[str, Any]:
        data = asdict(self)
        data["registered"] = True
        data["requiresUnityConnection"] = data.pop("requires_unity_connection")
        data["requiresWriteAccess"] = data.pop("requires_write_access")
        data.pop("write_access_predicate")
        write_access_condition = data.pop("write_access_condition")
        if write_access_condition:
            data["writeAccessCondition"] = write_access_condition
        data["capabilityRequirements"] = list(data.pop("capability_requirements"))
        data["aliases"] = list(data["aliases"])
        data["requiredEditorMode"] = data.pop("required_editor_mode")
        return data


class ToolRegistry:
    def __init__(self) -> None:
        self._items: dict[str, ToolDescriptor] = {}

    def register(self, descriptor: ToolDescriptor) -> None:
        self._items[descriptor.name] = descriptor

    def resolve(self, public_name: str) -> ToolDescriptor | None:
        return self._items.get(public_name)

    def list(self) -> list[ToolDescriptor]:
        return sorted(self._items.values(), key=lambda item: item.name)

    def find(
        self,
        query: str = "",
        category: str = "",
        availability: str = "all",
        limit: int = 20,
        *,
        connected: bool | None = None,
        server_ready: bool | None = None,
        write_access_approved: bool | None = None,
    ) -> list[dict[str, Any]]:
        query_tokens = _tokenize(query)
        query_key = _search_text(query).strip()
        if query_key and not query_tokens:
            return []
        category_key = category.strip().lower()
        availability_key = availability.strip().lower().replace("_", "")
        if availability_key in {"callablenow", "callable"}:
            availability_key = "callable"
        scored_results: list[tuple[int, dict[str, Any]]] = []
        for item in self.list():
            available = True
            callable_now = available
            unavailable_reason = ""
            next_action = ""

            if available and item.requires_unity_connection:
                connected_now = bool(connected)
                ready_now = bool(server_ready)
                if connected is not None and server_ready is not None and not (connected_now and ready_now):
                    callable_now = False
                    unavailable_reason = "UNITY_NOT_CONNECTED" if not connected_now else "UNITY_NOT_READY"
                    next_action = "Open the Unity project and wait for the UPilot Bridge connection."

            if available and item.requires_write_access and write_access_approved is not None and not write_access_approved:
                callable_now = False
                unavailable_reason = "WRITE_ACCESS_NOT_APPROVED"
                next_action = "Enable project write access in the Unity UPilot setup or .upilot/config.json."

            if availability_key == "available" and not available:
                continue
            if availability_key == "unavailable" and available:
                continue
            if availability_key == "callable" and not callable_now:
                continue
            if availability_key == "blocked" and callable_now:
                continue
            if category_key and item.category.lower() != category_key:
                continue

            score = _match_score(item, query_tokens)
            if query_tokens and score <= 0:
                continue
            data = item.to_dict()
            data["available"] = available
            data["callableNow"] = callable_now
            data["exactMatch"] = bool(
                query_key
                and (
                    _search_text(item.name) == query_key
                    or _search_text(item.facade_method) == query_key
                    or any(_search_text(alias) == query_key for alias in item.aliases)
                )
            )
            if unavailable_reason:
                data["unavailableReason"] = unavailable_reason
            if next_action:
                data["nextAction"] = next_action
            if score:
                data["matchScore"] = score
            scored_results.append((score + (1000 if data["exactMatch"] else 0), data))
            if len(scored_results) >= max(1, min(limit, 200)) and not query_tokens:
                break
        scored_results.sort(key=lambda pair: (-pair[0], pair[1]["name"]))
        exact_results = [pair for pair in scored_results if pair[1]["exactMatch"]]
        if exact_results:
            scored_results = exact_results
        return [data for _, data in scored_results[: max(1, min(limit, 200))]]


REGISTRY = ToolRegistry()


def infer_facade_method(public_name: str) -> str:
    if public_name.startswith("unity_"):
        return public_name[len("unity_") :]
    return public_name


def infer_category(public_name: str) -> str:
    key = public_name.removeprefix("unity_")
    if key.startswith("upilot_flow_"):
        return "flow"
    return key.split("_", 1)[0]


def infer_requires_unity_connection(public_name: str) -> bool:
    return public_name not in {
        "unity_open_editor",
        "unity_mcp_status",
        "unity_capabilities_get",
        "unity_tools_find",
        "unity_client_config_diagnose",
    }


def _search_text(value: str) -> str:
    return unicodedata.normalize("NFKC", value).casefold()


def _tokenize(value: str) -> list[str]:
    return [
        token
        for token in re.split(r"[^\w]+", _search_text(value).replace("_", " "))
        if token
    ]


def _match_score(item: ToolDescriptor, query_tokens: list[str]) -> int:
    if not query_tokens:
        return 0
    haystack_values = [
        item.name,
        item.facade_method,
        item.category,
        *item.capability_requirements,
        *item.aliases,
    ]
    haystack_tokens: set[str] = set()
    haystack_strings: list[str] = []
    for value in haystack_values:
        if not value:
            continue
        lowered = _search_text(value)
        haystack_strings.append(lowered)
        haystack_tokens.update(_tokenize(lowered))
    score = 0
    for token in query_tokens:
        if token in haystack_tokens:
            score += 3
        elif any(token in value for value in haystack_strings):
            score += 1
    # A short maintained Chinese intent can appear inside a longer unsegmented query.
    intent_lengths = [len(_search_text(alias)) for alias in item.aliases
                      if not alias.isascii() and _search_text(alias) in " ".join(query_tokens)]
    if intent_lengths:
        score += 5 + max(intent_lengths)
    return score


def register_public_tool(
    name: str,
    *,
    public_handler: Any | None = None,
    facade_method: str | None = None,
    category: str | None = None,
    idempotent: bool = True,
    destructive: bool = False,
    requires_unity_connection: bool | None = None,
    requires_write_access: bool | None = None,
    write_access_predicate: WriteAccessPredicate | None = None,
    write_access_condition: str = "",
    play_mode_policy: str = "allowed",
    required_editor_mode: str = "any",
    feature: str = "core",
    timeout_ms: int = 30000,
    capability_requirements: tuple[str, ...] = (),
    aliases: tuple[str, ...] = (),
) -> None:
    if name == "unity_operation_start":
        # Reopened Step admission starts work exactly once and is never retryable.
        destructive, idempotent, requires_write_access = True, False, True
    if name in {"unity_asset_copy", "unity_asset_move"}:
        # Transfers perform their final Refresh in stable EditMode. Keep repeated
        # registrations consistent with the Unity-side admission boundary.
        required_editor_mode, play_mode_policy = "edit", "blocked"
    if required_editor_mode == "any":
        # Metadata is advisory to clients; the execution coordinator remains the
        # authoritative enforcement point. Tests own their temporary runtime.
        if name in {"unity_test_run", "unity_upilot_acceptance_run", "unity_operation_start"}:
            required_editor_mode = "managed"
        elif name in {"unity_compile", "unity_safe_compile_and_wait", "unity_write_batch_register"}:
            required_editor_mode = "edit"
        elif name in {"unity_keyboard_input", "unity_gameview_snapshot"}:
            required_editor_mode = "play"
    if public_handler is not None:
        _PUBLIC_TOOL_HANDLERS[name] = public_handler
    REGISTRY.register(
        ToolDescriptor(
            name=name,
            facade_method=facade_method or infer_facade_method(name),
            category=category or infer_category(name),
            idempotent=idempotent,
            destructive=destructive,
            requires_unity_connection=(
                infer_requires_unity_connection(name)
                if requires_unity_connection is None
                else requires_unity_connection
            ),
            requires_write_access=destructive if requires_write_access is None else requires_write_access,
            write_access_predicate=write_access_predicate,
            write_access_condition=write_access_condition,
            play_mode_policy=play_mode_policy,
            required_editor_mode=required_editor_mode,
            feature=feature,
            timeout_ms=timeout_ms,
            capability_requirements=capability_requirements,
            aliases=aliases or _SEARCH_ALIASES.get(name, ()),
        )
    )


async def dispatch_public_tool(facade: Any, public_name: str, args: dict[str, Any]) -> ToolResponse:
    admission = tool_block(getattr(facade, "server", None), public_name)
    if admission is not None:
        return fail(new_id("req"), "SERVICE_MAINTENANCE_RESERVED", "Business admission belongs to the current maintenance owner.", admission)
    if disabled_orchestration_target(public_name, args):
        return generic_orchestration_disabled(new_id("req"))
    # These handlers must observe an original Unity journal before refreshing admission
    # settings. Status is a pure read, including through unity_tool_call/HTTP proxies.
    if public_name not in {"unity_upilot_update", "unity_upilot_update_status"}:
        refresh_config_if_changed()
    descriptor = REGISTRY.resolve(public_name)
    if descriptor is None:
        return fail(new_id("req"), "UNKNOWN_TOOL", f"Unknown MCP tool: {public_name}", {"tool": public_name})
    if descriptor.destructive and descriptor.write_access_predicate is None and not CONFIG.write_access_approved:
        return fail(
            new_id("req"),
            "WRITE_ACCESS_NOT_APPROVED",
            "UPilot is in safe mode. Enable project write access in the Unity UPilot first setup or .upilot/config.json before using this tool.",
            {"tool": public_name, "configKey": "safety.writeAccessApproved"},
        )

    method = getattr(facade, descriptor.facade_method, None)
    if method is None:
        return fail(
            new_id("req"),
            "TOOL_HANDLER_MISSING",
            f"MCP tool has no facade handler: {public_name}",
            {"tool": public_name, "facadeMethod": descriptor.facade_method},
        )
    normalized_args, argument_error = _normalize_proxy_arguments(method, args, public_name)
    if argument_error:
        return fail(
            new_id("req"),
            "INVALID_TOOL_ARGUMENTS",
            f"Invalid arguments for MCP tool: {public_name}",
            {
                "tool": public_name,
                "facadeMethod": descriptor.facade_method,
                **argument_error,
            },
        )
    if (
        descriptor.write_access_predicate is not None
        and descriptor.write_access_predicate(normalized_args)
        and not CONFIG.write_access_approved
    ):
        return fail(
            new_id("req"),
            "WRITE_ACCESS_NOT_APPROVED",
            "UPilot is in safe mode. Enable project write access in the Unity UPilot first setup or .upilot/config.json before using this tool.",
            {
                "tool": public_name,
                "configKey": "safety.writeAccessApproved",
                "writeAccessCondition": descriptor.write_access_condition,
            },
        )
    return await method(**normalized_args)


def proxy_argument_schema(method: Any, public_name: str = "") -> list[dict[str, Any]]:
    """Describe the arguments accepted by unity_tool_call for one bound facade method."""
    public_handler = _PUBLIC_TOOL_HANDLERS.get(public_name)
    if public_handler is not None:
        return _public_proxy_argument_schema(method, public_handler)
    try:
        signature = inspect.signature(method)
    except (TypeError, ValueError):
        return []
    result: list[dict[str, Any]] = []
    for parameter in signature.parameters.values():
        if parameter.name == "self" or parameter.kind in {
            inspect.Parameter.VAR_POSITIONAL,
            inspect.Parameter.VAR_KEYWORD,
        }:
            continue
        entry: dict[str, Any] = {
            "name": parameter.name,
            "required": parameter.default is inspect.Parameter.empty,
        }
        if parameter.default is not inspect.Parameter.empty:
            entry["default"] = parameter.default
        result.append(entry)
    return result


def _normalize_proxy_arguments(
    method: Any, args: dict[str, Any], public_name: str = ""
) -> tuple[dict[str, Any], dict[str, Any] | None]:
    try:
        signature = inspect.signature(method)
    except (TypeError, ValueError):
        return dict(args), None

    parameters = {
        name: parameter
        for name, parameter in signature.parameters.items()
        if name != "self"
    }
    accepts_kwargs = any(
        parameter.kind is inspect.Parameter.VAR_KEYWORD
        for parameter in parameters.values()
    )
    public_entries = proxy_argument_schema(method, public_name)
    public_names: dict[str, str] = {}
    public_types: dict[str, Any] = {}
    public_handler = _PUBLIC_TOOL_HANDLERS.get(public_name)
    if public_handler is not None:
        try:
            public_types = get_type_hints(public_handler, include_extras=True)
        except (NameError, TypeError):
            public_types = {}
    for entry in public_entries:
        facade_name = str(entry.get("facadeName") or entry.get("name") or "")
        public_names[str(entry["name"])] = facade_name
        if public_name in _LEGACY_PROXY_ARGUMENT_TOOLS and facade_name in parameters:
            public_names[facade_name] = facade_name

    normalized: dict[str, Any] = {}
    unknown: list[str] = []
    duplicates: list[str] = []
    for supplied_name, value in args.items():
        target_name = public_names.get(supplied_name, "") if public_entries else (
            supplied_name if supplied_name in parameters else "")
        if not target_name:
            unknown.append(supplied_name)
            continue
        if target_name in normalized:
            duplicates.append(supplied_name)
            continue
        public_entry = next(
            (entry for entry in public_entries if str(entry.get("facadeName") or entry.get("name")) == target_name),
            None,
        )
        public_parameter_name = str(public_entry.get("name") or "") if public_entry else ""
        annotation = public_types.get(public_parameter_name, inspect.Parameter.empty)
        if annotation is not inspect.Parameter.empty:
            try:
                value = TypeAdapter(annotation).validate_python(value)
            except ValidationError as exc:
                schema = public_entry.get("schema") if public_entry else {}
                return normalized, {
                    "invalidArgument": supplied_name,
                    "validationError": str(exc),
                    "candidates": list(schema.get("enum") or []) if isinstance(schema, dict) else [],
                    "sideEffectsMayHaveOccurred": False,
                    "expectedArguments": public_entries,
                    "nextAction": "Use the target tool argument names and types returned by unity_tools_find.",
                }
        normalized[target_name] = value

    if unknown or duplicates:
        return normalized, {
            "unknownArguments": unknown,
            "duplicateArguments": duplicates,
            "expectedArguments": public_entries,
            "nextAction": "Use the target tool argument names returned by unity_tools_find.",
        }
    # The proxy must apply the public defaults too, not different facade defaults.
    for entry in public_entries:
        target_name = str(entry.get("facadeName") or entry["name"])
        if target_name not in normalized and "default" in entry:
            normalized[target_name] = deepcopy(entry["default"])
    try:
        signature.bind(**normalized)
    except TypeError as exc:
        return normalized, {
            "bindingError": str(exc),
            "expectedArguments": public_entries,
            "nextAction": "Supply all required target tool arguments using the returned schema.",
        }
    return normalized, None


def _snake_to_camel(value: str) -> str:
    head, *tail = value.split("_")
    return head + "".join(part[:1].upper() + part[1:] for part in tail)


def _public_proxy_argument_schema(method: Any, public_handler: Any) -> list[dict[str, Any]]:
    try:
        facade_signature = inspect.signature(method)
        public_signature = inspect.signature(public_handler)
    except (TypeError, ValueError):
        return []
    facade_names = {
        _snake_to_camel(parameter.name): parameter.name
        for parameter in facade_signature.parameters.values()
        if parameter.name != "self"
        and parameter.kind not in {inspect.Parameter.VAR_POSITIONAL, inspect.Parameter.VAR_KEYWORD}
    }
    # Exact names declared by the public API; acronyms are not snake-to-camel words.
    for public_name, facade_name in {
        "excludeUPilot": "exclude_upilot",
        "in2DMode": "in_2d_mode",
        "allowFullCSharp": "allow_full_csharp",
    }.items():
        if facade_name in facade_signature.parameters:
            facade_names[public_name] = facade_name
    try:
        type_hints = get_type_hints(public_handler, include_extras=True)
    except (NameError, TypeError):
        type_hints = {}

    result: list[dict[str, Any]] = []
    for parameter in public_signature.parameters.values():
        if parameter.name == "self" or parameter.kind in {
            inspect.Parameter.VAR_POSITIONAL,
            inspect.Parameter.VAR_KEYWORD,
        }:
            continue
        facade_name = parameter.name if parameter.name in facade_signature.parameters else facade_names.get(parameter.name, "")
        if not facade_name:
            continue
        entry: dict[str, Any] = {
            "name": parameter.name,
            "facadeName": facade_name,
            "required": parameter.default is inspect.Parameter.empty,
        }
        if parameter.default is not inspect.Parameter.empty:
            entry["default"] = parameter.default
        annotation = type_hints.get(parameter.name, parameter.annotation)
        if annotation is not inspect.Parameter.empty:
            try:
                entry["schema"] = without_schema_titles(TypeAdapter(annotation).json_schema())
            except (TypeError, ValueError):
                pass
        result.append(entry)
    return result


def normalize_public_mcp_arguments(
    tool_name: str, args: dict[str, Any], input_schema: dict[str, Any]
) -> tuple[dict[str, Any], dict[str, Any] | None]:
    """Validate exact public field names before FastMCP type validation."""
    properties = input_schema.get("properties") if isinstance(input_schema, dict) else None
    if not isinstance(properties, dict):
        return dict(args), None
    normalized: dict[str, Any] = {}
    unknown: list[str] = []
    duplicates: list[str] = []
    for supplied_name, value in args.items():
        canonical = supplied_name if supplied_name in properties else ""
        if not canonical:
            unknown.append(supplied_name)
            continue
        if canonical in normalized:
            duplicates.append(supplied_name)
            continue
        normalized[canonical] = value
    invalid_values = []
    candidates: dict[str, list[Any]] = {}
    for name, value in normalized.items():
        property_schema = properties.get(name)
        allowed = property_schema.get("enum") if isinstance(property_schema, dict) else None
        if isinstance(allowed, list) and value not in allowed:
            invalid_values.append({"name": name, "value": value})
            candidates[name] = list(allowed)
    if unknown or duplicates or invalid_values:
        return normalized, {
            "tool": tool_name,
            "unknownArguments": unknown,
            "duplicateArguments": duplicates,
            "invalidArguments": invalid_values,
            "candidates": candidates,
            "sideEffectsMayHaveOccurred": False,
            "expectedArguments": list(properties),
            "nextAction": "Use the exact public schema field names; alternate spellings are not accepted.",
        }
    return normalized, None
