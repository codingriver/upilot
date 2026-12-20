class Bootstrapping:
    phase = "bootstrapping"

    def deadline(self, connection):
        return min(connection.deadline, connection.bootstrap_deadline)

    def acknowledge(self, owner, connection, receipt):
        owner._enter_ready(connection, receipt)

    def expire(self, owner, connection):
        owner._expire_connection(connection, "bootstrap_timed_out")
