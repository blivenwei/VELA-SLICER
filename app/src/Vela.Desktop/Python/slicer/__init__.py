"""The slicer package: what plugins of the slicer app import (D-PLG-001 4.2).

Plugins depend on this package only. Errors use ErrorCode (the same values as the app's Vela.Contracts.ErrorCode);
raise Failure(code, detail) to report one. The user sees at most the code; the detail goes to the plugin log.
"""

API = 1


class ErrorCode:
    """Error codes, identical to the app's Vela.Contracts.ErrorCode."""
    Success = 0
    InvalidArgument = 1
    ProtocolMismatch = 2
    NativeUnavailable = 3
    ImportFailed = 4
    ConfigurationInvalid = 5
    SliceFailed = 6
    Cancelled = 7
    WorkerExited = 8
    Busy = 9
    IoError = 10
    InternalError = 11
    Unsupported = 12


class Failure(Exception):
    """A failure a plugin reports: an ErrorCode and a detail for the log."""

    def __init__(self, code=ErrorCode.InternalError, detail=""):
        super().__init__(detail)
        self.code = int(code)
        self.detail = str(detail)

    def __str__(self):
        return "Failure(%d): %s" % (self.code, self.detail)


class Cancelled(Failure):
    """The call was cancelled (the source was hidden, disabled or the user cancelled); stop and return."""

    def __init__(self, detail="cancelled"):
        super().__init__(ErrorCode.Cancelled, detail)


class PluginEntryModule:
    """For type checkers only (see __init__.pyi): what the app looks for in a plugin's entry module. Every name is optional.

    on_unload(): called before the app unloads the instance (turned off, reloaded, updated, removed) and when the app quits;
    end there every process and thread the plugin started."""


__all__ = ["API", "ErrorCode", "Failure", "Cancelled", "PluginEntryModule"]
