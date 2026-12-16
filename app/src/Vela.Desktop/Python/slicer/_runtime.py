"""The app's side of the plugin runtime (D-PLG-001 3, 5). Not for plugins: the app calls these functions.

Every boundary value is JSON text: the app never holds Python objects and plugins never get .NET objects other than the
call bridge, which only takes and returns strings.
"""

import base64
import importlib
import importlib.machinery
import inspect
import importlib.util
import json
import sys
import threading
import traceback

from . import Cancelled, ErrorCode, Failure

_registry = {}          # package -> {component: {kind: function}}
_layouts = {}           # package -> {"page": {layout: class}, "dialog": {layout: class}}
_agents = {}            # package -> {agent id: class} (slicer.printer.printer_agent)
_agent_objects = {}     # (package, agent id) -> the one object of the agent
_objects = {}           # (package, class) -> the one object that handles a layout's events
_callbacks = {}         # callback id -> (function, ctx): sign-in judge / submit, called by the app on another thread
_callback_serial = [0]
_host = None            # the app's log sink: Log(package, level, text)
_dependency_of = {}     # package -> its dependency folder on sys.path
_dependency_users = {}  # dependency folder -> packages using it (it leaves sys.path with the last one)
_entries = {}           # package -> the full name of its entry module (its on_unload hook lives there)
_local = threading.local()
_lock = threading.RLock()


def _root(module_name):
    return (module_name or "").split(".", 1)[0]


def register(fn, component, kind):
    """Called by the slicer.home decorators while a plugin's module is imported (or later, from its own modules)."""
    package = _root(getattr(fn, "__module__", ""))
    with _lock:
        if package not in _registry:
            raise RuntimeError("slicer decorators work only inside a plugin package (module %r)" % getattr(fn, "__module__", ""))
        _registry[package].setdefault(str(component), {})[kind] = fn


def register_layout(cls, layout, kind):
    """Called by slicer.ui.page / slicer.ui.dialog while a plugin's module is imported."""
    package = _root(getattr(cls, "__module__", ""))
    with _lock:
        if package not in _registry:
            raise RuntimeError("slicer.ui decorators work only inside a plugin package (module %r)" % getattr(cls, "__module__", ""))
        _layouts.setdefault(package, {"page": {}, "dialog": {}})[kind][_normal(layout)] = cls


def register_viewport(cls, component):
    """Called by slicer.ui.viewport_button while a plugin's module is imported."""
    package = _root(getattr(cls, "__module__", ""))
    with _lock:
        if package not in _registry:
            raise RuntimeError("slicer.ui decorators work only inside a plugin package (module %r)" % getattr(cls, "__module__", ""))
        _registry[package].setdefault(str(component), {})["viewport"] = cls


def register_agent(cls, agent_id):
    """Called by slicer.printer.printer_agent while a plugin's module is imported."""
    package = _root(getattr(cls, "__module__", ""))
    with _lock:
        if package not in _registry:
            raise RuntimeError("slicer.printer decorators work only inside a plugin package (module %r)" % getattr(cls, "__module__", ""))
        _agents.setdefault(package, {})[str(agent_id)] = cls


def _normal(layout):
    layout = str(layout).replace("\\", "/")
    return layout if layout.startswith("template:") else layout.lstrip("./")


# ---------------------------------------------------------------- output


class _Stream:
    """sys.stdout / sys.stderr: each line goes to the log of the plugin whose call runs on this thread."""

    def __init__(self, level):
        self.level = level
        self._buffers = threading.local()

    def write(self, text):
        if not isinstance(text, str):
            text = str(text)
        buffer = getattr(self._buffers, "value", "") + text
        while "\n" in buffer:
            line, buffer = buffer.split("\n", 1)
            _log(current_package(), self.level, line)
        self._buffers.value = buffer
        return len(text)

    def flush(self):
        buffer = getattr(self._buffers, "value", "")
        if buffer:
            self._buffers.value = ""
            _log(current_package(), self.level, buffer)

    def isatty(self):
        return False

    @property
    def encoding(self):
        return "utf-8"


def current_package():
    return getattr(_local, "package", "")


def _log(package, level, text):
    host = _host
    if host is None:
        return
    try:
        host.Log(package or "", level, text)
    except Exception:  # the log must never break a plugin call
        pass


def set_host(host):
    """The app hands over its log sink once after start-up; print() and uncaught errors of plugins go there."""
    global _host
    _host = host
    # No __pycache__ in plugin folders: a reload must read the edited source even when its size and mtime second match.
    sys.dont_write_bytecode = True
    sys.stdout = _Stream("info")
    sys.stderr = _Stream("error")


# ---------------------------------------------------------------- results


def _ok(value=None):
    return json.dumps({"ok": True, "value": value}, ensure_ascii=False)


def _failed(code, detail, trace=""):
    return json.dumps({"ok": False, "code": int(code), "detail": str(detail)[:4000], "trace": trace}, ensure_ascii=False)


def _from_exception(ex):
    trace = "".join(traceback.format_exception(type(ex), ex, ex.__traceback__))
    if isinstance(ex, Failure):
        return _failed(ex.code, ex.detail, trace if ex.code != ErrorCode.Cancelled else "")
    return _failed(ErrorCode.InternalError, "%s: %s" % (type(ex).__name__, ex), trace)


# ---------------------------------------------------------------- loading


def load(package, directory, entry, dependencies=""):
    """Imports a plugin's entry module as <package>.<entry> (a package of its own, so instances never share module names).
    Returns {"components": {component: [kinds]}}."""
    _local.package = package
    added = False
    try:
        with _lock:
            if package in sys.modules:
                raise RuntimeError("package %s is already loaded" % package)
            spec = importlib.machinery.ModuleSpec(package, None, is_package=True)
            spec.submodule_search_locations = [directory]
            module = importlib.util.module_from_spec(spec)
            module.__path__ = [directory]
            sys.modules[package] = module
            _registry[package] = {}
            _layouts[package] = {"page": {}, "dialog": {}}
            _agents[package] = {}
            if dependencies:
                _dependency_of[package] = dependencies
                _dependency_users.setdefault(dependencies, set()).add(package)
                if dependencies not in sys.path:
                    sys.path.append(dependencies)
                added = True
        importlib.invalidate_caches()
        if entry:
            name = entry[:-3] if entry.endswith(".py") else entry
            module_name = package + "." + name.replace("/", ".").replace("\\", ".")
            with _lock:
                _entries[package] = module_name
            importlib.import_module(module_name)
        with _lock:
            found = {c: sorted(kinds.keys()) for c, kinds in _registry.get(package, {}).items()}
            layouts = _layouts.get(package, {"page": {}, "dialog": {}})
            pages = sorted(layouts["page"].keys())
            dialogs = sorted(layouts["dialog"].keys())
            agents = sorted(_agents.get(package, {}).keys())
        return _ok({"components": found, "pages": pages, "dialogs": dialogs, "printer_agents": agents})
    except BaseException as ex:  # an import error marks the plugin, never the app
        unload(package)
        if isinstance(ex, (KeyboardInterrupt, SystemExit)):
            return _failed(ErrorCode.InternalError, "%s during import" % type(ex).__name__)
        return _from_exception(ex)
    finally:
        _local.package = ""


def before_unload(package, timeout=5.0):
    """Calls the plugin's optional on_unload() (a function of its entry module) before the app unloads the instance: it is
    turned off, reloaded, updated or removed, or the app quits. The plugin ends there what it started (processes, threads).
    It runs on a thread of its own and is waited for at most timeout seconds; an error or a hook that does not return in time
    is reported (the app logs it) and the unload goes on. Value: true when a hook ran, false when the plugin has none."""
    with _lock:
        name = _entries.get(package)
    module = sys.modules.get(name) if name else None
    hook = getattr(module, "on_unload", None) if module is not None else None
    if not callable(hook):
        return _ok(False)
    outcome = {}

    def run():
        _local.package = package
        try:
            hook()
        except BaseException as ex:  # the plugin's error is reported, never raised into the app
            outcome["error"] = _from_exception(ex)
        finally:
            sys.stdout.flush()
            sys.stderr.flush()
            _local.package = ""

    worker = threading.Thread(target=run, name=package + ".on_unload", daemon=True)
    worker.start()
    worker.join(max(0.0, float(timeout)))
    if worker.is_alive():
        return _failed(ErrorCode.InternalError, "on_unload did not return within %g s" % float(timeout))
    return outcome.get("error") or _ok(True)


def unload(package, dependencies=""):
    """Removes a plugin instance's modules and registrations (D-PLG-001 5.2 step 4-5). Its dependency folder leaves the
    search path when no other loaded instance uses it (counted here per package; the dependencies argument is ignored)."""
    with _lock:
        _registry.pop(package, None)
        _layouts.pop(package, None)
        _agents.pop(package, None)
        _entries.pop(package, None)
        for key in [k for k in _agent_objects if k[0] == package]:
            _agent_objects.pop(key, None)
        for key in [k for k in _objects if k[0] == package]:
            _objects.pop(key, None)
        for key in [k for k, v in _callbacks.items() if v[2] == package]:
            _callbacks.pop(key, None)
        folder = _dependency_of.pop(package, None)
        if folder:
            users = _dependency_users.get(folder, set())
            users.discard(package)
            if not users:
                _dependency_users.pop(folder, None)
                while folder in sys.path:
                    sys.path.remove(folder)
        prefix = package + "."
        for name in [n for n in list(sys.modules) if n == package or n.startswith(prefix)]:
            sys.modules.pop(name, None)
    importlib.invalidate_caches()
    return _ok()


def standard_rules():
    from .home import StandardSlicerLinks
    return _ok(StandardSlicerLinks.take_rules())


def parse_standard_link(link):
    """Test seam: StandardSlicerLinks.parse as JSON."""
    from .home import StandardSlicerLinks
    parsed = StandardSlicerLinks.parse(link)
    return _ok(None if parsed is None else {"url": parsed[0], "name": parsed[1]})


# ---------------------------------------------------------------- calls


def _answer(text):
    """A bridge answer: its value, or the failure it reports raised (Cancelled for a cancelled call)."""
    result = json.loads(str(text))
    if result.get("ok"):
        return result.get("value")
    code = int(result.get("code", ErrorCode.InternalError))
    if code == ErrorCode.Cancelled:
        raise Cancelled(result.get("detail", "cancelled"))
    raise Failure(code, result.get("detail", ""))


def _jsonable(value):
    from .home import _plain
    plain = _plain(value)
    if plain is value:
        raise TypeError("%r is not JSON data" % (value,))
    return plain


def _text_value(value):
    """A pushed text as the app reads it: a list / tuple stays a list ["@key", arg, ...] (its items texts too), else a string."""
    if isinstance(value, (list, tuple)):
        return [_text_value(v) for v in value]
    return "" if value is None else str(value)


def _dumps(value):
    return json.dumps(value, ensure_ascii=False, default=_jsonable, sort_keys=True, separators=(",", ":"))


class Response:
    """An HTTP answer of ctx.http.request: status, headers (lower-case names), text (content for binary answers)."""

    def __init__(self, data):
        self.status = int(data.get("status", 0))
        self.headers = {str(k).lower(): str(v) for k, v in (data.get("headers") or {}).items()}
        self.text = data.get("text") or ""
        raw = data.get("base64")
        self.content = base64.b64decode(raw) if raw else self.text.encode("utf-8")

    @property
    def ok(self):
        return 200 <= self.status <= 299

    def json(self):
        return json.loads(self.text)


class Http:
    """ctx.http: the app's HTTP client for this source (its user agent, a 30 s time-out, cancelled with the call). Network
    errors and time-outs raise Failure(IoError, "[network] ..." / "[timeout] ..."); request() returns every HTTP answer,
    the get_* / post_json helpers raise Failure for a status outside 2xx (IoError for 5xx / 408 / 429, else InvalidArgument,
    the detail tagged with the status)."""

    def __init__(self, ctx):
        self._ctx = ctx

    def request(self, method, url, headers=None, json_body=None, data=None, timeout=30, binary=False):
        body = ""
        kind = ""
        if json_body is not None:
            body = json.dumps(json_body, ensure_ascii=False, default=_jsonable)
            kind = "json"
        elif data is not None:
            if isinstance(data, (bytes, bytearray)):
                body = base64.b64encode(bytes(data)).decode("ascii")
                kind = "base64"
            else:
                body = str(data)
                kind = "text"
        answer = _answer(self._ctx._bridge.Http(str(method).upper(), str(url), json.dumps(dict(headers or {})), body, kind,
                                                float(timeout), bool(binary)))
        return Response(answer)

    def _checked(self, response, url):
        if not response.ok:
            from .helpers import fail
            raise fail(response.status, "HTTP %d from %s" % (response.status, url))
        return response

    def get_json(self, url, headers=None):
        response = self._checked(self.request("GET", url, dict({"Accept": "application/json"}, **(headers or {}))), url)
        try:
            return response.json()
        except ValueError as ex:
            raise Failure(ErrorCode.InvalidArgument, "no JSON from %s: %s" % (url, ex))

    def post_json(self, url, body, headers=None):
        response = self._checked(self.request("POST", url, dict({"Accept": "application/json"}, **(headers or {})), json_body=body), url)
        try:
            return response.json() if response.text.strip() else None
        except ValueError as ex:
            raise Failure(ErrorCode.InvalidArgument, "no JSON from %s: %s" % (url, ex))

    def get_text(self, url, headers=None):
        return self._checked(self.request("GET", url, headers), url).text

    def get_bytes(self, url, headers=None):
        return self._checked(self.request("GET", url, headers, binary=True), url).content


class AccountStore:
    """ctx.account: the sign-in of this plugin, kept by the app (encrypted for the Windows user, on macOS readable only by the user, in plugin-data/<id>/account.bin)."""

    def __init__(self, ctx):
        self._ctx = ctx

    @property
    def token(self):
        return _answer(self._ctx._bridge.AccountToken())

    def save(self, token):
        _answer(self._ctx._bridge.AccountSave(str(token)))

    def clear(self, token=None):
        """Signs out. With token: only while that token is still the saved one (an answer about an older sign-in must not
        sign out a newer one)."""
        _answer(self._ctx._bridge.AccountClear("" if token is None else str(token)))

    def rejected(self, token, verify, renew=None, what=""):
        """A call answered sign_in_required() with token: the app decides whether the sign-in has really ended (D-HOME-002).
        verify(ctx, token) is the source's account call (returns, or raises sign_in_required() or another Failure); renew(ctx)
        signs in without a window (the library template passes its sign_in with ctx.ui running silently) and returns the token
        or None. Returns "valid" (kept: the call failed for another reason), "renewed" (a new token is saved: try again) or
        "signed_out" (cleared)."""
        verify_key = _callback_id(verify, self._ctx)
        renew_key = _callback_id(renew, self._ctx) if renew is not None else ""
        try:
            return _answer(self._ctx._bridge.AccountRejected("" if token is None else str(token), str(what or ""), verify_key, renew_key))
        finally:
            _drop_callback(verify_key)
            if renew_key:
                _drop_callback(renew_key)

    def set_profile(self, nickname="", avatar="", token=None):
        """The name and picture of the account box (read with the source's account function). With token: only while that
        token is still the saved one (a profile read for an older sign-in is not shown for a newer one)."""
        _answer(self._ctx._bridge.AccountProfile(str(nickname or ""), str(avatar or ""), "" if token is None else str(token)))


class Storage:
    """ctx.storage: a small key-value store of the plugin (JSON values, kept in plugin-data/<id>/storage.json)."""

    def __init__(self, ctx):
        self._ctx = ctx

    def get(self, key, default=None):
        value = _answer(self._ctx._bridge.StorageGet(str(key)))
        return default if value is None else json.loads(value)

    def set(self, key, value):
        _answer(self._ctx._bridge.StorageSet(str(key), json.dumps(value, ensure_ascii=False, default=_jsonable)))

    def delete(self, key):
        _answer(self._ctx._bridge.StorageSet(str(key), ""))


class App:
    """ctx.app: facts about the running app."""

    def __init__(self, ctx):
        self._ctx = ctx

    def info(self):
        """{"data_root", "app_dir", "slicer_cli" (path of slicer-cli.exe; slicer-cli on macOS), "pid", "language", "workspace" (the project tab of
        the call, or the one in front), "cli_enabled"}: what a plugin needs to drive this app with slicer-cli."""
        return _answer(self._ctx._bridge.AppInfo())


class Context:
    """The ctx argument of plugin functions. Every function that waits releases the interpreter while it waits."""

    def __init__(self, bridge, info):
        self._bridge = bridge
        self.language = info.get("language", "en")
        self.plugin_id = info.get("plugin_id", "")
        self.component = info.get("component", "")
        self.data_dir = info.get("data_dir", "")
        self.work_dir = info.get("work_dir", "")
        self.http = Http(self)
        self.account = AccountStore(self)
        self.storage = Storage(self)
        self.app = App(self)
        self.info = dict(info)

    @property
    def cancelled(self):
        return bool(self._bridge.Cancelled())

    @property
    def token(self):
        """The saved sign-in token of this plugin, or None."""
        return self.account.token

    def _call(self, text):
        return _answer(text)

    def log(self, text, level="info"):
        _log(current_package(), level if level in ("info", "warning", "error") else "info", str(text))

    def text(self, key, *args):
        """A text of the plugin's strings (an @key), else of the app, in the UI language; %1%, %2%... replaced by args."""
        return _answer(self._bridge.Translate(str(key), json.dumps([str(a) for a in args])))

    def sleep(self, seconds):
        """Waits (without holding the interpreter); raises Cancelled when the call is cancelled meanwhile."""
        _answer(self._bridge.Sleep(float(seconds)))

    def download(self, url, name=None, headers=None):
        """Downloads an https file with the page's cookies (or with these headers through the app's HTTP client); the file
        then goes through the download handling. Returns once the download has started."""
        self._call(self._bridge.Download(str(url), "" if name is None else str(name), json.dumps(headers or {})))

    def notify(self, key, *args):
        """Shows one line to the user (an @key of the plugin's strings, or plain text)."""
        self._call(self._bridge.Notify(str(key), json.dumps([str(a) for a in args])))

    def extract(self, path):
        """Unpacks a zip into this call's work folder (path traversal refused, at most 2 GB and 10000 files); returns the files."""
        return list(self._call(self._bridge.Extract(str(path))) or [])

    def choose(self, items, title=""):
        """Lets the user tick items (all ticked at first); returns the ticked ones. Raises Cancelled when the user cancels."""
        return list(self._call(self._bridge.Choose(json.dumps([str(i) for i in items]), str(title))) or [])


def _callback_id(fn, ctx):
    with _lock:
        _callback_serial[0] += 1
        key = "cb%d" % _callback_serial[0]
        _callbacks[key] = (fn, ctx, current_package())
    return key


def _drop_callback(key):
    with _lock:
        _callbacks.pop(key, None)


class Cookie:
    """A cookie of a sign-in page snapshot."""

    def __init__(self, data):
        self.name = data.get("name", "")
        self.value = data.get("value", "")
        self.domain = data.get("domain", "")
        self.path = data.get("path", "/")
        self.site = data.get("site", "")
        self.id = data.get("id", "")

    def __repr__(self):
        return "Cookie(%r, %r)" % (self.name, self.domain)


class Snapshot:
    """What the sign-in window shows now (collected on the UI thread): address, the cookies of the declared sites, and the
    page text when the address contains read_body_when (else None). delete(cookie) has the app delete a stale cookie."""

    def __init__(self, data):
        self.address = data.get("address", "")
        self.cookies = [Cookie(c) for c in data.get("cookies") or []]
        self.body = data.get("body")
        self._deleted = []

    def delete(self, cookie):
        self._deleted.append(cookie.id if isinstance(cookie, Cookie) else str(cookie))


class Ui:
    """ctx.ui: windows of the app for this page or dialog. Every call checks first that the call is still current
    (D-PLG-002 3.4) and raises Cancelled when it is not."""

    def __init__(self, ctx):
        self._ctx = ctx

    def open(self, layout, state=None, from_item=False):
        """Opens a dialog (its layout's root is <Dialog>) with this state and waits until it closes; returns what the dialog
        passed to close(result), or None when the user closed it. from_item grows it out of the card that was clicked."""
        return _answer(self._ctx._bridge.UiOpen(str(layout), json.dumps(state or {}, ensure_ascii=False, default=_jsonable), bool(from_item)))

    def close(self, result=None):
        """Closes this dialog. A slicer.home.Download result is downloaded and opened by the app (as "Download and Open")."""
        from .home import Download, _plain
        if isinstance(result, Download):
            result = {"$download": _plain(result)}
        _answer(self._ctx._bridge.UiClose(json.dumps(result, ensure_ascii=False, default=_jsonable)))

    def post(self, view, data):
        """Sends data to the page of a <WebView html=...> (its slicer.on_message receives it)."""
        _answer(self._ctx._bridge.UiPost(str(view), json.dumps(data, ensure_ascii=False, default=_jsonable)))

    def popup_open(self, component):
        """Opens the popup of this plugin's viewport-button component (in the project tab of the call, else the one in
        front). Returns its state (see popup_state)."""
        return _answer(self._ctx._bridge.UiPopup(str(component), "open"))

    def popup_close(self, component):
        """Hides the popup (its work and web page go on)."""
        return _answer(self._ctx._bridge.UiPopup(str(component), "close"))

    def popup_toggle(self, component):
        """Opens the popup when it is closed, closes it when it is open."""
        return _answer(self._ctx._bridge.UiPopup(str(component), "toggle"))

    def popup_state(self, component):
        """{"open": the user has it open, "visible": it is on screen now (the page shows the 3D view), "page", "workspace"}."""
        return _answer(self._ctx._bridge.UiPopup(str(component), "state"))

    def set_badge(self, component, kind):
        """The dot on the viewport button while its popup is closed: "none", "busy" (grey), "attention" (orange: something
        waits for the user) or "unread" (blue)."""
        _answer(self._ctx._bridge.UiBadge(str(component), str(kind)))

    def show_images(self, paths, index=0, titles=None):
        """The app's picture viewer over the whole main window: paths are pictures in this plugin's data folder (ctx.data_dir;
        a relative path is taken there; png, jpg, bmp, gif, webp, at most 50 of 64 MB each), index the one shown first, titles
        one caption per picture (an @key of the plugin's strings, or plain text). The app shows them and handles zoom, move,
        switching and closing (the X, Esc, a click beside the picture). Returns once they are shown; raises Failure
        (InvalidArgument) for a path outside the data folder."""
        if isinstance(paths, str):
            paths = [paths]
        _answer(self._ctx._bridge.UiShowImages(json.dumps([str(p) for p in paths], ensure_ascii=False), int(index or 0),
                                               json.dumps([] if titles is None else ["" if t is None else str(t) for t in titles],
                                                          ensure_ascii=False)))

    def set_app(self, key, value):
        """Changes an app setting the layouts follow (state key "app"): small_cards (True / False), the card size of every
        model library."""
        _answer(self._ctx._bridge.UiSetApp(str(key), json.dumps(value)))

    def confirm(self, text, yes="@OK"):
        """A yes / no question; True for yes."""
        return bool(_answer(self._ctx._bridge.Confirm(str(text), str(yes))))

    def sign_in_web(self, title, start, judge, cookie_sites=(), read_body_when=None):
        """The app's web sign-in window: opens start; about every 0.5 s and at every navigation judge(ctx, snapshot) runs (on
        a background thread) and returns the token (the window closes) or None (keep waiting). Returns the token, or None
        when the user closes the window."""
        key = _callback_id(judge, self._ctx)
        try:
            options = {"title": str(title), "start": str(start), "cookie_sites": [str(c) for c in cookie_sites],
                       "read_body_when": "" if read_body_when is None else str(read_body_when),
                       "silent": bool(getattr(self._ctx, "_silent_sign_in", False))}
            return _answer(self._ctx._bridge.SignInWeb(json.dumps(options, ensure_ascii=False), key))
        finally:
            _drop_callback(key)

    def sign_in_form(self, title, fields, submit, remember=False):
        """The app's sign-in form: fields are dicts (name, type text / password / email, label, placeholder). submit(ctx,
        values) runs on a background thread and returns the token, or raises Failure (the form shows the error and the user
        may try again). Returns the token, or None when the user closes the form."""
        key = _callback_id(submit, self._ctx)
        try:
            options = {"title": str(title), "fields": [dict(f) for f in fields], "remember": bool(remember),
                       "silent": bool(getattr(self._ctx, "_silent_sign_in", False))}
            return _answer(self._ctx._bridge.SignInForm(json.dumps(options, ensure_ascii=False), key))
        finally:
            _drop_callback(key)


class State:
    """ctx.state of a page or dialog (D-PLG-002 3.2): a dict of JSON data. Changes are sent to the app when the handler ends
    or at ctx.flush(); append(key, items) adds items without redrawing the others; reset(*keys) starts over (3.4). The keys
    "account" (signed_in, nickname, avatar) and "app" (ctx.ui.set_app) are the app's and read-only."""

    RESERVED = ("account", "app")

    def __init__(self, ctx, data):
        self._ctx = ctx
        self._data = dict(data or {})
        self._synced = {k: _dumps(v) for k, v in self._data.items()}
        self._ops = []

    def __getitem__(self, key):
        return self._data[key]

    def get(self, key, default=None):
        return self._data.get(key, default)

    def __contains__(self, key):
        return key in self._data

    def __iter__(self):
        return iter(self._data)

    def __len__(self):
        return len(self._data)

    def keys(self):
        return self._data.keys()

    def items(self):
        return self._data.items()

    def values(self):
        return self._data.values()

    def __repr__(self):
        return "State(%r)" % (self._data,)

    def __setitem__(self, key, value):
        self._data[str(key)] = value

    def __delitem__(self, key):
        del self._data[key]

    def pop(self, key, *default):
        return self._data.pop(key, *default)

    def update(self, other=None, **values):
        if other:
            for k, v in dict(other).items():
                self._data[str(k)] = v
        for k, v in values.items():
            self._data[k] = v

    def setdefault(self, key, default=None):
        if key not in self._data:
            self._data[str(key)] = default
        return self._data[key]

    def append(self, key, items):
        """Adds items at the end of the list under key (only the new cards are drawn)."""
        items = [json.loads(_dumps(i)) for i in items]
        current = self._data.get(key)
        unchanged = key in self._synced and _dumps(current) == self._synced[key]
        if current is None:
            current = []
        elif not isinstance(current, list):
            raise Failure(ErrorCode.InvalidArgument, "state[%r] is not a list" % key)
        current = current + items
        self._data[key] = current
        if unchanged:
            self._ops.append(["append", key, items])
            self._synced[key] = _dumps(current)

    def reset(self, *keys):
        """Starts over (switching list, searching): clears these keys at once and makes every older result of this page void
        (D-PLG-002 3.4). Later changes of this call apply as usual. False when the app dropped it (a newer start)."""
        keys = [str(k) for k in keys]
        self._ops = [op for op in self._ops if op[1] not in keys]
        for k in keys:
            self._data.pop(k, None)
            self._synced.pop(k, None)
        answer = _answer(self._ctx._bridge.Reset(json.dumps(keys)))
        applied = bool((answer or {}).get("applied"))
        if applied:
            self._ctx.generation = int((answer or {}).get("generation", self._ctx.generation))
        return applied

    def _pending(self):
        ops = list(self._ops)
        for key, value in self._data.items():
            if key in self.RESERVED:
                continue
            dumped = _dumps(value)
            if self._synced.get(key) != dumped:
                ops.append(["set", key, json.loads(dumped)])
                self._synced[key] = dumped
        for key in [k for k in self._synced if k not in self._data]:
            if key not in self.RESERVED:
                ops.append(["del", key, None])
            del self._synced[key]
        self._ops = []
        return ops

    def flush(self):
        ops = self._pending()
        if not ops:
            return True
        answer = _answer(self._ctx._bridge.Commit(json.dumps(ops, ensure_ascii=False)))
        return bool((answer or {}).get("applied"))


class UiContext(Context):
    """ctx of page and dialog handlers: Context plus state, flush() and ui."""

    def __init__(self, bridge, info, state):
        super().__init__(bridge, info)
        self.page_id = info.get("page", "")
        self.generation = int(info.get("generation", 0))
        self.state = State(self, state)
        self.ui = Ui(self)

    def flush(self):
        """Sends the state changes now (they are also sent when the handler ends). False when the app dropped them."""
        return self.state.flush()


class AgentHost:
    """The host of a printer agent (slicer.printer, D-DEV-001 12). The one start() gets stays valid until the plugin is turned
    off (keep it for the agent's own threads); the others belong to their call (cancelled with it). Every function may be
    called from any thread of the plugin; after the plugin was turned off they raise Cancelled."""

    def __init__(self, bridge, info, package):
        self._bridge = bridge
        self._package = package
        self.language = info.get("language", "en")
        self.plugin_id = info.get("plugin_id", "")
        self.agent_id = info.get("agent_id", "")
        self.data_dir = info.get("data_dir", "")
        self.plugin_dir = info.get("plugin_dir", "")
        self.http = Http(self)
        self.storage = Storage(self)

    @property
    def cancelled(self):
        return bool(self._bridge.Cancelled())

    def log(self, text, level="info"):
        _log(self._package, level if level in ("info", "warning", "error") else "info", str(text))

    def text(self, key, *args):
        """A text of the plugin's strings (an @key) in the UI language; %1% / {0}... replaced by args."""
        return _answer(self._bridge.Translate(str(key), json.dumps([str(a) for a in args])))

    def sleep(self, seconds):
        _answer(self._bridge.Sleep(float(seconds)))

    def start_thread(self, target, *args, name=None):
        """Starts a daemon thread whose print() and uncaught errors go to this plugin's log."""
        package = self._package

        def run():
            _local.package = package
            try:
                target(*args)
            except Cancelled:
                pass
            except BaseException:
                _log(package, "error", traceback.format_exc())
            finally:
                _local.package = ""

        thread = threading.Thread(target=run, name=name or "plugin-agent", daemon=True)
        thread.start()
        return thread

    def set_setup(self, state, title="", detail="", info="", actions=(), retry=False):
        """The agent's state for its section: "ready", "setup" (actions offered) or "failed". Each text is plain text, an
        "@key" of the plugin's strings or a list ["@key", arg, ...] (args are texts too); the app shows "@key" texts in the
        UI language of the moment, so they follow a language switch. actions: dicts {"id", "label", "busy"} (the busy card's
        title while it runs)."""
        data = {"state": str(state), "title": _text_value(title), "detail": _text_value(detail), "info": _text_value(info),
                "actions": [dict(a) for a in actions], "retry": bool(retry)}
        _answer(self._bridge.Setup(json.dumps(data, ensure_ascii=False, default=_jsonable)))

    def set_printers(self, printers):
        """The full list of printers found: dicts {"id", "name", "model", "address", "detail"}; detail is a text as in
        set_setup ("@key" or ["@key", arg, ...] follow a language switch)."""
        _answer(self._bridge.Printers(json.dumps([dict(p) for p in printers], ensure_ascii=False, default=_jsonable)))

    def set_connection(self, printer_id, state):
        """The connected printer's link changed outside a connect call: "lost" or "disconnected"."""
        _answer(self._bridge.Connection(str(printer_id), str(state)))

    def set_status(self, printer_id, status):
        """The connected printer's read-only status: {"temperatures": [{"key", "label", "current", "target"}], "job": {"state",
        "name", "percent", "layer", "layers", "remaining_minutes"}, "slots_title", "slots": [{"label", "material", "name",
        "color", "remain", "empty", "active"}], "firmware"}. Keys nozzle / bed / chamber and job states idle, preparing,
        printing, paused, finished, failed are shown in the app's words; the labels and slots_title are texts as in set_setup."""
        _answer(self._bridge.Status(str(printer_id), json.dumps(status, ensure_ascii=False, default=_jsonable)))

    def confirm(self, text, yes="@OK"):
        """Asks the user (in an action call); True for yes."""
        return bool(_answer(self._bridge.Confirm(str(text), str(yes))))

    def progress(self, fraction):
        """The progress of an action call (0..1), shown on its busy card."""
        _answer(self._bridge.Progress(float(fraction)))

    def download(self, url, path, headers=None):
        """Downloads an https file into path (relative to data_dir; replaced when it exists) with the app's HTTP client,
        reporting progress; returns the full path."""
        return _answer(self._bridge.DownloadFile(str(url), str(path), json.dumps(dict(headers or {}))))


def agent_call(package, agent_id, method, info_json, args_json, bridge):
    """Runs one method of a printer agent (start, stop, connect, disconnect, refresh, action). Returns its result as JSON."""
    from .printer import Printer
    from .home import _plain
    _local.package = package
    try:
        with _lock:
            cls = _agents.get(package, {}).get(agent_id)
            if cls is None:
                raise Failure(ErrorCode.ConfigurationInvalid, "no @printer_agent(%r) class is registered" % agent_id)
            key = (package, agent_id)
            if key not in _agent_objects:
                _agent_objects[key] = cls()
            agent = _agent_objects[key]
        info = json.loads(info_json)
        args = json.loads(args_json) or {}
        host = AgentHost(bridge, info, package)
        if method == "start":
            result = agent.start(host)
        elif method == "stop":
            result = agent.stop(host)
        elif method == "connect":
            result = agent.connect(host, Printer(args.get("printer") or {}), str(args.get("credential") or ""))
        elif method == "disconnect":
            result = agent.disconnect(host, str(args.get("printer") or ""))
        elif method == "refresh":
            result = agent.refresh(host, str(args.get("printer") or ""))
        elif method == "action":
            result = agent.action(host, str(args.get("name") or ""))
        else:
            raise Failure(ErrorCode.Unsupported, "unknown agent method " + str(method))
        return _ok(_plain(result))
    except BaseException as ex:
        if isinstance(ex, (KeyboardInterrupt, SystemExit)):
            return _failed(ErrorCode.InternalError, type(ex).__name__)
        return _from_exception(ex)
    finally:
        try:
            sys.stdout.flush()
            sys.stderr.flush()
        except Exception:
            pass
        _local.package = ""


def _layout_class(package, layout, kind):
    with _lock:
        found = _layouts.get(package, {}).get(kind, {}).get(_normal(layout))
        if found is None and kind == "dialog":
            # A dialog of a template is handled by the page class that uses the template (slicer.templates).
            pages = _layouts.get(package, {}).get("page", {})
            found = next((c for c in pages.values() if _normal(layout) in [_normal(d) for d in getattr(c, "_slicer_dialogs", ())]
                          or _normal(getattr(c, "detail_layout", "") or "") == _normal(layout)), None)
        return found


def _object(package, cls):
    with _lock:
        key = (package, cls)
        if key not in _objects:
            _objects[key] = cls()
        return _objects[key]


def _accepts(fn, count):
    """True when the bound function fn takes count positional arguments after ctx (or *args)."""
    try:
        params = list(inspect.signature(fn).parameters.values())
    except (TypeError, ValueError):
        return True
    if any(p.kind == p.VAR_POSITIONAL for p in params):
        return True
    positional = [p for p in params if p.kind in (p.POSITIONAL_ONLY, p.POSITIONAL_OR_KEYWORD)]
    return len(positional) >= count + 1


def _run_ui(package, info, args, bridge):
    layout = info.get("layout", "")
    kind = "dialog" if info.get("dialog") else "page"
    cls = _layout_class(package, layout, kind)
    if cls is None:
        raise Failure(ErrorCode.ConfigurationInvalid, "no @%s(%r) class is registered" % (kind, layout))
    obj = _object(package, cls)
    ctx = UiContext(bridge, info, args.get("state") or {})
    name = args.get("handler", "")
    fn = getattr(obj, name, None) if name and not name.startswith("_") else None
    if fn is None or not callable(fn):
        raise Failure(ErrorCode.InvalidArgument, "%s has no handler %r" % (cls.__name__, name))
    try:
        if "item" in args and _accepts(fn, 1):
            fn(ctx, args["item"])
        elif "value" in args and _accepts(fn, 1):
            fn(ctx, args["value"])
        else:
            fn(ctx)
    finally:
        # The changes made so far are sent even when the handler fails (the app then shows the failure).
        try:
            ctx.flush()
        except Failure:
            pass
    return None


def _run_viewport(package, component, info, args, bridge):
    """An event of a viewport-button@1 component: on_click, on_workspace, on_workspace_closed, on_page, on_language, on_scene."""
    with _lock:
        cls = _registry.get(package, {}).get(component, {}).get("viewport")
    if cls is None:
        return None
    obj = _object(package, cls)
    name = str(args.get("event", ""))
    if name not in ("on_click", "on_workspace", "on_workspace_closed", "on_page", "on_language", "on_scene"):
        raise Failure(ErrorCode.InvalidArgument, "unknown viewport event %r" % name)
    fn = getattr(obj, name, None)
    if fn is None or not callable(fn):
        return None
    ctx = Context(bridge, info)
    if name == "on_click":
        fn(ctx)
    else:
        fn(ctx, args.get("value"))
    return None


def _run_method(package, info, args, bridge):
    """Calls a function of a page class directly (tests: e.g. a library source's list / detail); returns its result as JSON."""
    layout = info.get("layout", "")
    cls = _layout_class(package, layout, "page")
    if cls is None:
        raise Failure(ErrorCode.ConfigurationInvalid, "no @page(%r) class is registered" % layout)
    obj = _object(package, cls)
    ctx = UiContext(bridge, info, args.get("state") or {})
    fn = getattr(obj, args.get("name", ""), None)
    if fn is None or str(args.get("name", "")).startswith("_"):
        raise Failure(ErrorCode.InvalidArgument, "no function %r" % args.get("name"))
    from .home import _plain
    return _plain(fn(ctx, *(args.get("args") or [])))


def invoke(package, kind, component, info_json, args_json, bridge):
    """Runs one plugin function. kind: link, download, ui (a page / dialog event) or method. Returns the result as JSON text."""
    from .home import DownloadedFile, LinkEvent, Open, SaveToDownloads, Skip, StandardSlicerLinks
    _local.package = package
    try:
        info = json.loads(info_json)
        args = json.loads(args_json)
        if kind == "ui":
            return _ok(_run_ui(package, info, args, bridge))
        if kind == "method":
            return _ok(_run_method(package, info, args, bridge))
        if kind == "viewport":
            return _ok(_run_viewport(package, component, info, args, bridge))
        ctx = Context(bridge, info)
        with _lock:
            handler = _registry.get(package, {}).get(component, {}).get(kind)
        if kind == "link":
            event = LinkEvent(args)
            if handler is not None:
                handler(ctx, event)
            elif info.get("standard"):
                StandardSlicerLinks.handle(ctx, event)
            return _ok()
        if kind == "download":
            if handler is None:
                return _ok(None)
            result = handler(ctx, DownloadedFile(args))
            if result is None:
                return _ok(None)
            if isinstance(result, type) and result in (SaveToDownloads, Skip):
                result = result()
            if isinstance(result, Open):
                return _ok({"action": "open", "paths": result.paths})
            if isinstance(result, SaveToDownloads):
                return _ok({"action": "save"})
            if isinstance(result, Skip):
                return _ok({"action": "skip"})
            raise Failure(ErrorCode.InvalidArgument, "on_download returned %r; use Open, SaveToDownloads, Skip or None" % (result,))
        raise Failure(ErrorCode.Unsupported, "unknown call kind " + str(kind))
    except BaseException as ex:
        if isinstance(ex, (KeyboardInterrupt, SystemExit)):
            return _failed(ErrorCode.InternalError, type(ex).__name__)
        return _from_exception(ex)
    finally:
        try:
            sys.stdout.flush()
            sys.stderr.flush()
        except Exception:
            pass
        _local.package = ""


def callback(callback_id, args_json):
    """Runs a sign-in judge (args: a snapshot; answers {"token", "delete"}) or submit (args: the form values; answers
    {"token"}) on the app's background thread. A Failure of submit is answered as such (the form shows it)."""
    with _lock:
        entry = _callbacks.get(callback_id)
    if entry is None:
        return _failed(ErrorCode.Cancelled, "the sign-in has ended")
    fn, ctx, package = entry
    _local.package = package
    try:
        args = json.loads(args_json)
        if args.get("kind") == "verify":
            fn(ctx, str(args.get("token") or ""))
            return _ok({})
        if args.get("kind") == "renew":
            ctx._silent_sign_in = True
            try:
                token = fn(ctx)
            finally:
                ctx._silent_sign_in = False
            return _ok({"token": None if not token else str(token)})
        if args.get("kind") == "judge":
            snapshot = Snapshot(args.get("snapshot") or {})
            token = fn(ctx, snapshot)
            return _ok({"token": None if token is None else str(token), "delete": snapshot._deleted})
        token = fn(ctx, dict(args.get("values") or {}))
        return _ok({"token": None if token is None else str(token)})
    except BaseException as ex:
        if isinstance(ex, (KeyboardInterrupt, SystemExit)):
            return _failed(ErrorCode.InternalError, type(ex).__name__)
        return _from_exception(ex)
    finally:
        try:
            sys.stdout.flush()
            sys.stderr.flush()
        except Exception:
            pass
        _local.package = ""


def dependency_conflicts(directory):
    """Packages of a new dependency folder that are already imported from somewhere else (first come, first served: the
    loaded one stays). Answers their names."""
    import os
    found = []
    try:
        names = os.listdir(directory)
    except OSError:
        return _ok([])
    root = os.path.normcase(os.path.abspath(directory))
    for name in names:
        module = name[:-3] if name.endswith(".py") else name
        if "." in module or "-" in module or module.startswith("_"):
            continue
        loaded = sys.modules.get(module)
        where = getattr(loaded, "__file__", None) or ""
        if loaded is not None and not os.path.normcase(os.path.abspath(where)).startswith(root):
            found.append(module)
    return _ok(sorted(found))
