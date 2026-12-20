class WaitingBridgeReady:
    phase = "waiting_bridge_ready"

    def deadline(self, connection):
        return connection.deadline

    def begin_bootstrap(self, owner, connection):
        owner._enter_bootstrapping(connection)

    def expire(self, owner, connection):
        owner._expire_connection(connection, "bootstrap_timed_out")
