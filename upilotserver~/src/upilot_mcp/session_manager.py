"""Read-only session projection of the single Bridge connection controller."""
from __future__ import annotations


class SessionManager:
    def __init__(self, controller):
        self._controller = controller

    @property
    def active(self):
        return self._controller.session

    @property
    def phase(self):
        return self._controller.snapshot().phase

    @property
    def heartbeat_timeout_ms(self):
        return self._controller.heartbeat_timeout_ms

    def is_ready(self):
        return self._controller.snapshot().ready

    def is_connected(self):
        return self._controller.snapshot().connected
