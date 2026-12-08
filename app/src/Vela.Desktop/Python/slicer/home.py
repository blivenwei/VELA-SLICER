"""Home page sources (D-PLG-001 6-8): link handling and download handling for web sources, and the data of model library
sources (6.3: Summary, Page, Detail, Item, Plate, Filament, Download, Account; the same fields as the app's online model records).

    from slicer.home import on_link, on_download, Open, SaveToDownloads, Skip, StandardSlicerLinks

    @on_link("my-source")                 # the component id in plugin.json (or the plugin id when the component has none)
    def handle(ctx, event):               # event.kind / .address / .message / .page_address
        ctx.download(url, name)

    @on_download("my-source")
    def downloaded(ctx, file):            # file.path / .name / .url / .mime / .kind
        return Open([file.path])          # or SaveToDownloads(), Skip(), None (= the app's default handling)
"""

import dataclasses
import re
import posixpath
from typing import List, Optional
from urllib.parse import unquote, urlsplit

from . import _runtime


def on_link(component):
    """Registers the second step of link handling for a component: called on a background thread for every event the
    manifest's "take" rules took."""
    def register(fn):
        _runtime.register(fn, component, "link")
        return fn
    return register


def on_download(component):
    """Registers the download handler of a component: called on a background thread for every finished download."""
    def register(fn):
        _runtime.register(fn, component, "download")
        return fn
    return register


class Open:
    """Open these files (3MF / STL / STEP / OBJ): the first one as a new project, the rest added to it."""

    def __init__(self, paths):
        if isinstance(paths, str):
            paths = [paths]
        self.paths = [str(p) for p in paths]


class SaveToDownloads:
    """Move the downloaded file to the downloads folder and tell the user where it is."""


class Skip:
    """Drop the download (the user gave up)."""


class LinkEvent:
    """An event the manifest's "take" rules took: kind is navigation, scheme, new_window or message."""

    def __init__(self, data):
        self.kind = data.get("kind", "")
        self.address = data.get("address", "")
        self.message = data.get("message", "")
        self.page_address = data.get("page_address", "")

    def __repr__(self):
        return "LinkEvent(%r, %r)" % (self.kind, self.address or self.message)


class DownloadedFile:
    """A finished download: kind is 3mf, stl, step, obj, zip or unknown (read from the file's header, not its name)."""

    def __init__(self, data):
        self.path = data.get("path", "")
        self.name = data.get("name", "")
        self.url = data.get("url", "")
        self.mime = data.get("mime", "")
        self.kind = data.get("kind", "unknown")

    def __repr__(self):
        return "DownloadedFile(%r, %r)" % (self.name, self.kind)


class StandardSlicerLinks:
    """The "Open in <slicer>" links the app recognises (the port of the app's HomePage.SlicerLink):
    snapmaker-orca, snapmaker_orca, prusaslicer, bambustudio, orcaslicer and cura ``://open[/]?file=<url>[&name=<name>]``,
    and ``bambustudioopen://<url>``. Only https file addresses are taken."""

    PATTERN = r"^(?:(?:snapmaker-orca|snapmaker_orca|prusaslicer|bambustudio|orcaslicer|cura)://open/?\?file=|bambustudioopen://)(?P<rest>.+)$"
    _regex = re.compile(PATTERN, re.IGNORECASE)

    @classmethod
    def take_rules(cls):
        """The manifest "take" rules these links need (navigation and scheme events)."""
        match = "(?i)" + cls.PATTERN.replace("(?P<rest>", "(?<rest>")
        return [{"event": "navigation", "match": match}, {"event": "scheme", "match": match}]

    @classmethod
    def parse(cls, link):
        """(url, name) of a slicer link, or None. The url is not normalised; the app normalises it when it downloads."""
        if not link:
            return None
        m = cls._regex.match(link)
        if not m:
            return None
        rest = m.group("rest")
        name = ""
        cut = rest.find("&name=")
        if cut >= 0:
            name = unquote(rest[cut + 6:])
            rest = rest[:cut]
        url = unquote(rest)
        try:
            parts = urlsplit(url)
        except ValueError:
            return None
        if parts.scheme.lower() != "https" or not parts.netloc:
            return None
        if not name:
            name = posixpath.basename(unquote(parts.path))
        return url, name

    @classmethod
    def handle(cls, ctx, event):
        """Second step for a taken slicer link: download the file it names (nothing for other links)."""
        parsed = cls.parse(event.address)
        if parsed is None:
            ctx.log("not a slicer link: " + str(event.address)[:200])
            return
        ctx.download(parsed[0], parsed[1])


# ---------------------------------------------------------------- model library data (6.3)


def _plain(value):
    """A dataclass (or list / dict of them) as JSON-ready values."""
    if dataclasses.is_dataclass(value) and not isinstance(value, type):
        return {f.name: _plain(getattr(value, f.name)) for f in dataclasses.fields(value)}
    if isinstance(value, (list, tuple)):
        return [_plain(v) for v in value]
    if isinstance(value, dict):
        return {str(k): _plain(v) for k, v in value.items()}
    return value


@dataclasses.dataclass
class Summary:
    """One model card of a list (OnlineModelSummary)."""
    id: str
    title: str = ""
    creator: str = ""
    avatar: str = ""
    cover: str = ""
    downloads: int = 0
    likes: int = 0
    collects: int = 0


@dataclasses.dataclass
class Page:
    """One page of a list or search: the cards and whether more pages follow (OnlineModelPage)."""
    models: List[Summary]
    page: int = 1
    has_more: bool = False


@dataclasses.dataclass
class Filament:
    """One filament of a print profile or plate: type and colour as the creator wrote them, grams and metres (0 = unknown)."""
    type: str = ""
    color: str = ""
    used_g: float = 0.0
    used_m: float = 0.0


@dataclasses.dataclass
class Plate:
    """One plate of a print profile (OnlinePlate)."""
    index: int
    name: str = ""
    seconds: int = 0
    weight: float = 0.0
    filaments: List[Filament] = dataclasses.field(default_factory=list)
    thumbnail: str = ""


@dataclasses.dataclass
class Item:
    """What can be downloaded from a model: kind "profile" (a 3MF print profile with plates and filaments) or "file"
    (STL / STEP / OBJ / ZIP: only its name and size are shown)."""
    id: str
    title: str = ""
    file_name: str = ""
    file_size: int = 0
    pictures: List[str] = dataclasses.field(default_factory=list)
    weight: float = 0.0
    seconds: int = 0
    nozzles: List[float] = dataclasses.field(default_factory=list)
    filaments: List[Filament] = dataclasses.field(default_factory=list)
    plates: List[Plate] = dataclasses.field(default_factory=list)
    kind: str = "profile"


@dataclasses.dataclass
class Detail:
    """The detail of a model; description is plain text (OnlineModelDetail)."""
    id: str
    title: str = ""
    creator: str = ""
    avatar: str = ""
    description: str = ""
    images: List[str] = dataclasses.field(default_factory=list)
    downloads: int = 0
    likes: int = 0
    collects: int = 0
    items: List[Item] = dataclasses.field(default_factory=list)


@dataclasses.dataclass
class Download:
    """A download address for one item (OnlineDownload); headers are sent with it when given (only to https addresses)."""
    url: str
    name: str = ""
    headers: Optional[dict] = None
    kind: str = "profile"


@dataclasses.dataclass
class Account:
    """The signed-in account behind a token (OnlineAccount)."""
    token: str
    nickname: str = ""
    avatar: str = ""


SIGN_IN_REQUIRED = "Sign-in required."
"""The detail of a Failure(ErrorCode.ConfigurationInvalid, ...) that means the token is missing or expired (as the app's
IOnlineModelSource.SignInRequired): the library template forgets the token and asks to sign in again."""


def sign_in_required():
    """The failure a data function raises when the token is missing or expired."""
    from . import ErrorCode, Failure
    return Failure(ErrorCode.ConfigurationInvalid, SIGN_IN_REQUIRED)


def is_sign_in_required(failure):
    from . import ErrorCode
    return getattr(failure, "code", None) == ErrorCode.ConfigurationInvalid and getattr(failure, "detail", None) == SIGN_IN_REQUIRED


__all__ = ["on_link", "on_download", "Open", "SaveToDownloads", "Skip", "LinkEvent", "DownloadedFile", "StandardSlicerLinks",
           "Summary", "Page", "Filament", "Plate", "Item", "Detail", "Download", "Account", "SIGN_IN_REQUIRED", "sign_in_required",
           "is_sign_in_required"]
