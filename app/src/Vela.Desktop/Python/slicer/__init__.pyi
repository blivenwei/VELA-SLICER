API: int

class ErrorCode:
    Success: int
    InvalidArgument: int
    ProtocolMismatch: int
    NativeUnavailable: int
    ImportFailed: int
    ConfigurationInvalid: int
    SliceFailed: int
    Cancelled: int
    WorkerExited: int
    Busy: int
    IoError: int
    InternalError: int
    Unsupported: int

class Failure(Exception):
    code: int
    detail: str
    def __init__(self, code: int = ..., detail: str = ...) -> None: ...

class Cancelled(Failure):
    def __init__(self, detail: str = ...) -> None: ...
