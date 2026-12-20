"""Bounded UI diagnostic requests; no session ownership or recovery state here."""
from typing import Annotated, Literal

from pydantic import Field, StrictBool, StrictInt, StrictStr, model_validator

from .assetprobe_contract import StrictModel, OperationIdentity
from .wire_ids import parse_wire_id

TargetInstanceId = Annotated[StrictStr, Field(pattern=r"^[0-9]+$")]
ObservationSource = Literal["", "managed_call", "sampled_delta"]


class UiTraceStartRequest(StrictModel):
    requestId: OperationIdentity
    expectedServiceLifetime: OperationIdentity
    targetInstanceIds: list[TargetInstanceId] = Field(min_length=1, max_length=128)
    propertyNames: list[StrictStr] = Field(min_length=1)
    scope: Literal["object", "subtree", "canvas"] = "object"
    captureCalls: StrictBool = True
    sampleDeltas: StrictBool = False
    durationSeconds: float = Field(default=30, gt=0, le=300, allow_inf_nan=False)
    cleanupSeconds: float = Field(default=10, gt=0, le=10, allow_inf_nan=False)
    onlyChanged: StrictBool = False
    includeUnknown: StrictBool = True
    captureStackTrace: StrictBool = False
    stackTraceMaxFrames: StrictInt = Field(default=16, ge=1, le=64)
    stackTraceSampleEveryN: StrictInt = Field(default=1, ge=1, le=10000)

    @model_validator(mode="after")
    def validate_targets(self):
        for value in self.targetInstanceIds:
            if parse_wire_id(value) == 0:
                raise ValueError("targetInstanceIds requires nonzero UInt64 decimal strings.")
        if any(not value.strip() for value in self.propertyNames):
            raise ValueError("propertyNames must contain explicit property IDs from status.uiPropertyCatalog.")
        return self

    def wire(self):
        result = self.model_dump()
        result["targetInstanceIds"] = [parse_wire_id(value) for value in self.targetInstanceIds]
        return result
