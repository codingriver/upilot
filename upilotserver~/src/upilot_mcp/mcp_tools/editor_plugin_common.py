"""Shared schema/registration glue for three explicit, independently named plugins."""
from typing import Annotated, Any

from pydantic import BaseModel, BeforeValidator, ConfigDict, Field, WithJsonSchema

from ..domain.editor_plugin_service import register_plugin_command, START_TOOLS, EditorPluginDomainService
from ..tool_registry import register_public_tool, infer_facade_method


class PluginModel(BaseModel):
    model_config = ConfigDict(extra="forbid", strict=True, allow_inf_nan=False)


class EmptyRequest(PluginModel):
    pass


class RequestIdentity(PluginModel):
    schemaVersion: int = Field(default=1, ge=1, le=1)
    requestId: str = Field(min_length=1, max_length=128)


class StartIdentity(RequestIdentity):
    expectedServerLifecycleId: str = Field(min_length=1, max_length=128)


def schema(model):
    result = model.model_json_schema()
    definitions = result.pop("$defs", {})
    def expand(value):
        if isinstance(value, dict):
            if "$ref" in value: return expand(definitions[value["$ref"].rsplit("/", 1)[-1]])
            return {key: expand(child) for key, child in value.items()}
        return [expand(child) for child in value] if isinstance(value, list) else value
    return expand(result)


def plugin_tool(name, command, model, feature, description, *, starts_work=False,
                writes=False, mode="any", idempotent=True):
    from .. import mcp_stdio_server as runtime
    register_plugin_command(command, model, starts_work, feature)
    if starts_work:
        START_TOOLS.add(name)
    async def execute(arguments):
        if writes:
            rejected = runtime._reject_write_if_unapproved(name)
            if rejected is not None: return rejected
        # Never log preview tokens or imported memory contents.
        runtime._log_tool_call(name, {"requestId": arguments.get("requestId", arguments.get("taskId", "")), "plugin": feature})
        result = await runtime._get_facade().editor_plugin_request(command, arguments)
        return runtime._log_tool_result(name, runtime._payload(result))
    if model is EmptyRequest:
        async def handler(): return await execute({})
        async def facade_handler(self): return await self.editor_plugin_request(command, {})
    else:
        request_type = Annotated[dict[str, Any], BeforeValidator(lambda value: model.model_validate(value).model_dump(exclude_none=True)), WithJsonSchema(schema(model))]
        async def handler(request): return await execute(request)
        handler.__annotations__["request"] = request_type
        async def facade_handler(self, request): return await self.editor_plugin_request(command, request)
        facade_handler.__annotations__["request"] = request_type
    facade_name = infer_facade_method(name)
    facade_handler.__name__ = facade_name
    if hasattr(EditorPluginDomainService, facade_name):
        raise ValueError("Duplicate plugin facade method: " + facade_name)
    setattr(EditorPluginDomainService, facade_name, facade_handler)
    handler.__name__ = name
    handler.__qualname__ = name
    handler.__doc__ = description
    runtime.mcp.tool(name=name, description=description)(handler)
    register_public_tool(name, public_handler=handler, facade_method=facade_name, category=feature, feature=feature,
                         idempotent=idempotent, destructive=writes, requires_write_access=writes,
                         required_editor_mode=mode, play_mode_policy="blocked" if mode == "edit" else "allowed")
    return handler
