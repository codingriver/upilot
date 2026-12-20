from __future__ import annotations

import asyncio
import time
import uuid
from dataclasses import dataclass, field
from typing import Any, Callable

from ..models import SessionState
from ..protocol import now_ms
from .bootstrapping import Bootstrapping
from .closing import Closing
from .disconnected import Disconnected
from .ready import Ready
from .waiting_bridge_ready import WaitingBridgeReady


class SessionView:
    """Stable read-only identity view; heartbeat updates remain controller-owned."""
    __slots__ = ("_source",)

    def __init__(self, source):
        object.__setattr__(self, "_source", source)

    def __getattr__(self, name):
        return getattr(self._source, name)

    def __setattr__(self, name, value):
        raise AttributeError("Connection sessions are read-only outside their controller")


@dataclass
class Candidate:
    websocket: Any
    accepted_at: float
    deadline: float
    generation: str = field(default_factory=lambda: uuid.uuid4().hex)
    hello_id: str = ""
    ready_deadline: float = 0.0
    terminal: bool = False
    sequence: int = 0


@dataclass
class BridgeConnection:
    websocket: Any
    session: SessionState
    hello_id: str
    lifecycle_id: str
    instance_id: str
    deadline: float
    accepted_at: int = field(default_factory=now_ms)
    candidate_sequence: int = 0
    generation: str = field(default_factory=lambda: uuid.uuid4().hex)
    bootstrap_id: str = ""
    bootstrap_deadline: float = 0.0
    nonce: str = ""
    receipt: dict[str, Any] | None = None
    resume_queries: bool = False
    lease_deadline: float = 0.0
    last_message_at: float = 0.0
    state: Any = field(default_factory=WaitingBridgeReady)
    session_view: SessionView = field(init=False)

    def __post_init__(self):
        self.session_view = SessionView(self.session)

    @property
    def phase(self):
        return self.state.phase


@dataclass(frozen=True)
class ConnectionSnapshot:
    phase: str
    connected: bool
    ready: bool
    session_id: str
    generation: str
    maintenance_owner_id: str = ""
    maintenance_kind: str = ""
    maintenance_deadline_at_utc_ms: int = 0
    business_admission_open: bool = True


@dataclass(frozen=True)
class ManagedStopReceipt:
    operation_id: str
    deadline_at_utc_ms: int
    deadline: float


@dataclass(frozen=True)
class MaintenanceReservation:
    owner_id: str
    kind: str
    generation: str
    original_session_id: str
    project_path: str
    unity_process_id: int
    unity_process_created_at: int
    deadline_at_utc_ms: int
    deadline: float


class MaintenanceAdmissionDenied(ConnectionError):
    def __init__(self, detail: dict):
        super().__init__("SERVICE_MAINTENANCE_RESERVED: business admission belongs to the current maintenance owner.")
        self.detail = detail


class BridgeConnectionController:
    """Only writer of session, connection, readiness and monotonic deadlines.

    Async transport/probe results carry the original context. Reads never expire
    state or close sockets. One timer drives candidate, bootstrap and lease expiry.
    """

    def __init__(self, heartbeat_timeout_ms: int, *, on_expired: Callable,
                 on_candidate_expired: Callable, clock=None):
        self.current: BridgeConnection | None = None
        self.heartbeat_timeout_ms = heartbeat_timeout_ms
        self._clock = clock or time.monotonic
        self._on_expired = on_expired
        self._on_candidate_expired = on_candidate_expired
        self._candidates: dict[int, Candidate] = {}
        self._candidate_sequence = 0
        self._timer: asyncio.TimerHandle | None = None
        self._stopping = False
        self._managed_stop: ManagedStopReceipt | None = None
        self._maintenance: MaintenanceReservation | None = None

    @property
    def session(self):
        return self.current.session_view if self.current else None

    @property
    def websocket(self):
        return self.current.websocket if self.current and not isinstance(self.current.state, Disconnected) else None

    @property
    def stopping(self):
        return self._stopping

    @property
    def phase(self):
        return "stopping" if self._stopping else self.current.phase if self.current else Disconnected.phase

    def snapshot(self):
        connection = self.current
        connected = self.is_current(connection)
        deadline = connection.state.deadline(connection) if connected else None
        connected = connected and (deadline is None or self._clock() < deadline)
        maintenance = self._maintenance
        return ConnectionSnapshot(self.phase, connected,
                                  connected and isinstance(connection.state, Ready) and connection.receipt is not None,
                                  connection.session.session_id if connection else "",
                                  connection.generation if connection else "",
                                  maintenance.owner_id if maintenance else "", maintenance.kind if maintenance else "",
                                  maintenance.deadline_at_utc_ms if maintenance else 0, maintenance is None and not self._stopping)

    def try_reserve_maintenance(self, owner_id: str, kind: str, expected_generation: str,
                                deadline_at_utc_ms: int, *, utc_now_ms: int | None = None) -> bool:
        """Reserve admission without changing transport readiness or the service state."""
        existing = self._maintenance
        if existing is not None:
            return (existing.owner_id == owner_id and existing.kind == kind
                    and existing.generation == expected_generation)
        connection = self.current
        utc_now = now_ms() if utc_now_ms is None else utc_now_ms
        if (not owner_id or not kind or not self.snapshot().ready or connection is None
                or connection.generation != expected_generation or type(deadline_at_utc_ms) is not int
                or deadline_at_utc_ms <= utc_now or connection.session.process_id <= 0
                or connection.session.process_created_at <= 0):
            return False
        self._maintenance = MaintenanceReservation(owner_id, kind, expected_generation,
            connection.session.session_id, connection.session.project_path, connection.session.process_id,
            connection.session.process_created_at, deadline_at_utc_ms,
            self._clock() + (deadline_at_utc_ms - utc_now) / 1000)
        self._schedule()
        return True

    def admission_allows(self, effect: str, owner_id: str = "", kind: str = "") -> bool:
        if self._stopping:
            return effect == "observe"
        reservation = self._maintenance
        return bool(reservation is None or effect in {"observe", "manager_control"}
                    or (effect == "maintenance" and reservation.owner_id == owner_id and reservation.kind == kind))

    def release_maintenance(self, owner_id: str, expected_generation: str) -> bool:
        reservation = self._maintenance
        if reservation is None or reservation.owner_id != owner_id or reservation.generation != expected_generation:
            return False
        self._maintenance = None
        self._schedule()
        return True

    def complete_maintenance(self, connection, evidence: dict) -> bool:
        reservation = self._maintenance
        if (reservation is None or not self.is_current(connection) or not self.snapshot().ready
                or evidence.get("ownerId") != reservation.owner_id or evidence.get("kind") != reservation.kind
                or evidence.get("reservationGeneration") != reservation.generation
                or evidence.get("originalBridgeSessionId") != reservation.original_session_id
                or evidence.get("status") not in {"succeeded", "failed", "cancelled"}
                or type(evidence.get("deadlineAtUtcMs")) is not int
                or evidence["deadlineAtUtcMs"] != reservation.deadline_at_utc_ms
                or evidence.get("unityProcessId") != reservation.unity_process_id
                or evidence.get("unityProcessCreatedAt") != reservation.unity_process_created_at
                or connection.session.process_id != reservation.unity_process_id
                or connection.session.process_created_at != reservation.unity_process_created_at):
            return False
        return self.release_maintenance(reservation.owner_id, reservation.generation)

    def is_current(self, connection):
        return bool(not self._stopping and connection is not None and self.current is connection
                    and connection.session.authenticated and connection.session.connected
                    and not isinstance(connection.state, (Closing, Disconnected)))

    def accept_candidate(self, websocket, timeout_s=10.0):
        existing = self._candidates.get(id(websocket))
        if existing is not None:
            return existing
        now = self._clock()
        self._candidate_sequence += 1
        candidate = Candidate(websocket, now, now + timeout_s, sequence=self._candidate_sequence)
        if self._stopping:
            candidate.terminal = True
            return candidate
        self._candidates[id(websocket)] = candidate
        self._schedule()
        return candidate

    def begin_hello(self, candidate, hello_id, ready_budget_ms):
        if not self.candidate_current(candidate) or candidate.hello_id:
            return False
        candidate.hello_id = hello_id
        candidate.ready_deadline = self._clock() + ready_budget_ms / 1000
        candidate.deadline = min(candidate.deadline, candidate.ready_deadline)
        self._schedule()
        return True

    def candidate_current(self, candidate):
        return bool(not self._stopping and not candidate.terminal
                    and self._candidates.get(id(candidate.websocket)) is candidate
                    and (self.current is None or candidate.sequence > self.current.candidate_sequence)
                    and self._clock() < candidate.deadline
                    and getattr(candidate.websocket, "open", True)
                    and not getattr(candidate.websocket, "closed", False)
                    and getattr(candidate.websocket, "close_code", None) is None)

    def candidate_remaining(self, candidate):
        return max(0.0, candidate.deadline - self._clock())

    def discard_candidate(self, candidate):
        if self._candidates.get(id(candidate.websocket)) is candidate:
            self._candidates.pop(id(candidate.websocket))
        candidate.terminal = True
        self._schedule()

    def candidate_closed(self, websocket):
        candidate = self._candidates.get(id(websocket))
        if candidate:
            self.discard_candidate(candidate)

    def promote(self, candidate, session_id, payload, lifecycle_id, instance_id):
        # Commit only after rechecking the original candidate following every await.
        if not self.candidate_current(candidate) or not candidate.hello_id:
            return None
        self.invalidate("superseded")
        def diagnostic_int(key):
            try:
                return int(payload.get(key) or 0)
            except (TypeError, ValueError, OverflowError):
                return 0

        session = SessionState(
            session_id=session_id, unity_version=str(payload.get("unityVersion", "")),
            project_path=str(payload.get("projectPath", "")), platform=str(payload.get("platform", "")),
            process_id=diagnostic_int("processId"), process_created_at=diagnostic_int("processCreatedAt"),
            process_role=str(payload.get("processRole") or ""), identity_contract_version=diagnostic_int("identityContractVersion"),
            verification_level=str(payload.get("verificationLevel") or ""), identity_verified=bool(payload.get("identityVerified")),
            connected=True, authenticated=True, last_heartbeat_at=now_ms(),
            supports_soft_restart=payload.get("supportsSoftRestart") is True)
        self.current = BridgeConnection(candidate.websocket, session, candidate.hello_id, lifecycle_id,
                                        instance_id, candidate.ready_deadline, candidate_sequence=candidate.sequence)
        reservation = self._maintenance
        if reservation is not None and (session.process_id != reservation.unity_process_id
                or session.process_created_at != reservation.unity_process_created_at
                or session.project_path != reservation.project_path):
            self._maintenance = None
        self.discard_candidate(candidate)
        return self.current

    def begin_bootstrap(self, connection):
        if (not self.is_current(connection) or not isinstance(connection.state, WaitingBridgeReady)
                or self._clock() >= connection.deadline):
            return False
        connection.state.begin_bootstrap(self, connection)
        return True

    def _enter_bootstrapping(self, connection):
        connection.bootstrap_deadline = min(connection.deadline, self._clock() + 7.0)
        connection.bootstrap_id = "bootstrap-" + uuid.uuid4().hex
        connection.nonce = uuid.uuid4().hex
        connection.state = Bootstrapping()
        self._schedule()

    def bootstrap_current(self, connection):
        return bool(self.is_current(connection) and isinstance(connection.state, Bootstrapping)
                    and self._clock() < connection.state.deadline(connection))

    def acknowledge(self, connection, receipt):
        if not self.bootstrap_current(connection):
            return False
        connection.state.acknowledge(self, connection, receipt)
        return True

    def _enter_ready(self, connection, receipt):
        connection.receipt = dict(receipt)
        connection.session.process_id = receipt.get("processId", connection.session.process_id)
        connection.session.process_created_at = receipt.get("processCreatedAt", connection.session.process_created_at)
        connection.state = Ready()
        self._renew_lease(connection)

    def touch(self, session_id):
        connection = self.current
        if connection is not None and self.snapshot().ready and connection.session.session_id == session_id:
            connection.state.touch(self, connection)

    def _renew_lease(self, connection):
        connection.last_message_at = self._clock()
        connection.session.last_heartbeat_at = now_ms()
        connection.lease_deadline = connection.last_message_at + self.heartbeat_timeout_ms / 1000
        self._schedule()

    def set_heartbeat_interval(self, interval_ms):
        self.heartbeat_timeout_ms = interval_ms * 3
        if self.current and isinstance(self.current.state, Ready):
            self.current.lease_deadline = self.current.last_message_at + self.heartbeat_timeout_ms / 1000
        self._schedule()

    def set_resume_queries(self, connection, value):
        if self.is_current(connection):
            connection.resume_queries = value

    def invalidate(self, phase):
        if self.current:
            self.current.state = Closing(phase)
            self.current.session.connected = False
            self.current.receipt = None
        self._schedule()

    def disconnected(self, websocket):
        self.candidate_closed(websocket)
        if self.current is None or self.current.websocket is not websocket:
            return False
        self.current.session.connected = False
        self.current.state = Disconnected()
        self.current.receipt = None
        self._schedule()
        return True

    def managed_stop_remaining(self) -> float:
        return max(0.0, self._managed_stop.deadline - self._clock()) if self._managed_stop else 0.0

    def accept_managed_stop(self, operation_id: str, deadline_at_utc_ms: int) -> tuple[int, bool]:
        """Commit once on the event loop after authenticating the exact target and request."""
        receipt = self._managed_stop
        if receipt is not None:
            if receipt.operation_id != operation_id or receipt.deadline_at_utc_ms != deadline_at_utc_ms:
                return 409, False
            return (202 if self._clock() < receipt.deadline else 410), False
        if self._stopping:
            return 409, False
        remaining_ms = deadline_at_utc_ms - now_ms()
        if remaining_ms <= 0:
            return 410, False
        self._managed_stop = ManagedStopReceipt(operation_id, deadline_at_utc_ms,
                                               self._clock() + remaining_ms / 1000)
        self.shutdown()
        return 202, True

    def shutdown(self):
        if self._stopping:
            return
        self._stopping = True
        self._maintenance = None
        for candidate in self._candidates.values():
            candidate.terminal = True
        self._candidates.clear()
        self.invalidate("stopping")

    def _expire_connection(self, connection, phase):
        if self.is_current(connection):
            self.invalidate(phase)
            self._on_expired(connection, phase)

    def expire_due(self):
        """Timer/event entry, never invoked by a health/status read."""
        now = self._clock()
        if self._maintenance is not None and now >= self._maintenance.deadline:
            # Expiry releases admission only. It never retries or completes the caller's task.
            self._maintenance = None
        for candidate in list(self._candidates.values()):
            if now >= candidate.deadline:
                self.discard_candidate(candidate)
                self._on_candidate_expired(candidate)
        connection = self.current
        if self.is_current(connection):
            deadline = connection.state.deadline(connection)
            if deadline is not None and now >= deadline:
                connection.state.expire(self, connection)
        self._schedule()

    def _schedule(self):
        if self._timer is not None:
            self._timer.cancel()
            self._timer = None
        if self._stopping:
            return
        deadlines = [candidate.deadline for candidate in self._candidates.values()]
        if self._maintenance is not None:
            deadlines.append(self._maintenance.deadline)
        if self.is_current(self.current):
            deadline = self.current.state.deadline(self.current)
            if deadline is not None:
                deadlines.append(deadline)
        if not deadlines:
            return
        try:
            loop = asyncio.get_running_loop()
        except RuntimeError:
            return
        self._timer = loop.call_later(max(0.0, min(deadlines) - self._clock()), self.expire_due)
