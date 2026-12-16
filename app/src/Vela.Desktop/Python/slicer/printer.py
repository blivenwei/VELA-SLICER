"""Printer agents (D-DEV-001 12): a plugin provides the connection to a printer family, as OrcaSlicer 2.5's Python printer
agents (PrinterAgentPluginCapability). plugin.json declares the agent; a class registered with @printer_agent implements it.

    {"type": "printer-agent", "id": "my-lan", "name": "@agent_name", "section": "@section",
     "capabilities": ["lan-discovery", "status", "credential"],
     "credential": {"label": "@code_label", "hint": "@code_hint", "note": "@code_note"}}

    from slicer.printer import printer_agent, PrinterAgent, CONNECTED, WRONG_CREDENTIAL

    @printer_agent("my-lan")
    class MyLan(PrinterAgent):
        def start(self, host):                  # the device page needs the agent: start discovery
            self.host = host                    # host stays valid until the plugin is turned off
            host.start_thread(self._discover)
            return {"state": "ready"}
        def connect(self, host, printer, credential):
            ...                                 # printer.id / .name / .model / .address
            return CONNECTED                    # or WRONG_CREDENTIAL, TIMED_OUT, failed("why")
        def stop(self, host):                   # app exit, restart, plugin turned off: end threads and processes
            ...

The app keeps the credential (encrypted for the Windows user; on macOS in a file only the user may read), asks the user for it, reconnects the printer connected last
when discovery reports it again, and draws the device page section. Read-only in this app version: there is no command,
upload or print call. Every method runs on a background thread; host functions may be called from the plugin's own threads.
"""

from . import Failure, ErrorCode, _runtime

CONNECTED = "connected"
WRONG_CREDENTIAL = "wrong_credential"
TIMED_OUT = "timed_out"

# Setup states (host.set_setup / start's answer).
READY = "ready"
SETUP = "setup"
FAILED = "failed"


def failed(detail):
    """A connect answer: the connection failed for this reason (shown to the user)."""
    return ["failed", str(detail)]


def printer_agent(agent_id):
    """Registers the class that implements the printer agent plugin.json declares with this id."""
    def register(cls):
        _runtime.register_agent(cls, agent_id)
        return cls
    return register


class PrinterAgent:
    """Base class of a printer agent. Override what the declared capabilities need."""

    def start(self, host):
        """Starts the agent (its discovery). Returns its setup state, a dict for host.set_setup (or None: ready)."""
        return None

    def stop(self, host):
        """Ends everything the agent started (threads, processes, connections)."""
        return None

    def connect(self, host, printer, credential):
        """Connects one printer with the credential the user entered or the app stored. Returns CONNECTED,
        WRONG_CREDENTIAL (the app forgets the stored one and asks again), TIMED_OUT or failed(detail)."""
        raise Failure(ErrorCode.Unsupported, "connect is not implemented")

    def disconnect(self, host, printer_id):
        return None

    def refresh(self, host, printer_id):
        """Asks the printer for its full status again."""
        return None

    def action(self, host, name):
        """Runs a setup action the agent offered (set_setup actions). Return {"restart": True} to be started again."""
        raise Failure(ErrorCode.Unsupported, "no action " + str(name))


class Printer:
    """The printer of a connect call."""

    def __init__(self, data):
        self.id = str(data.get("id", ""))
        self.name = str(data.get("name", ""))
        self.model = str(data.get("model", ""))
        self.address = str(data.get("address", ""))

    def __repr__(self):
        return "Printer(%r, %r)" % (self.id, self.address)


__all__ = ["printer_agent", "PrinterAgent", "Printer", "CONNECTED", "WRONG_CREDENTIAL", "TIMED_OUT", "failed", "READY", "SETUP", "FAILED"]
