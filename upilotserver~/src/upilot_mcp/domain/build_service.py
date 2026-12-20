from __future__ import annotations

from ..models import ToolResponse
from ..protocol import new_id


class BuildDomainService:
    async def build_start(
        self,
        build_target: str = "StandaloneWindows64",
        output_path: str = "Builds/",
        scenes: list[str] | None = None,
    ) -> ToolResponse:
        request_id = new_id("req")
        payload: dict = {"buildTarget": build_target, "outputPath": output_path}
        if scenes:
            payload["scenes"] = scenes
        return await self.dispatcher.call(
            request_id, "build.start", payload, timeout_ms=600000
        )

    async def build_status(self) -> ToolResponse:
        request_id = new_id("req")
        return await self.dispatcher.call(request_id, "build.status", {})

    async def build_cancel(self) -> ToolResponse:
        request_id = new_id("req")
        return await self.dispatcher.call(request_id, "build.cancel", {})

    async def build_targets(self) -> ToolResponse:
        request_id = new_id("req")
        return await self.dispatcher.call(request_id, "build.targets", {})
