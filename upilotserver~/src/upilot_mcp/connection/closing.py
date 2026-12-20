class Closing:
    def __init__(self, reason):
        self.phase = reason

    def deadline(self, connection):
        return None
