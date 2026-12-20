class Ready:
    phase = "ready"

    def deadline(self, connection):
        return connection.lease_deadline

    def touch(self, owner, connection):
        owner._renew_lease(connection)

    def expire(self, owner, connection):
        owner._expire_connection(connection, "lease_expired")
