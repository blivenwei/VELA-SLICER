from typing import Protocol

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

class PluginEntryModule(Protocol):
    # What the app looks for in a plugin's entry module (plugin.json "entry"); every name here is optional.
    # on_unload(): called before the app unloads this instance (turned off, reloaded, updated, removed) and when the app
    # quits. End there every process and thread the plugin started. It runs on a thread of its own while the plugin's code
    # is still loaded; the app waits at most 5 s (3 s for all plugins together when it quits), logs an error or a hook
    # that does not return in time, and unloads anyway.
    def on_unload(self) -> None: ...
