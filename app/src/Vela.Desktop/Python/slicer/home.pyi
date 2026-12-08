from typing import Callable, Iterable, Optional, Sequence, TypeVar, Union, Protocol

_F = TypeVar("_F", bound=Callable[..., object])

class Context(Protocol):
    language: str            # "zh" or "en"
    plugin_id: str
    component: str
    data_dir: str            # <user data>\plugin-data\<id>
    work_dir: str            # the folder of this download (download handlers), else ""
    @property
    def cancelled(self) -> bool: ...
    def log(self, text: object, level: str = ...) -> None: ...
    def download(self, url: str, name: Optional[str] = ..., headers: Optional[dict[str, str]] = ...) -> None: ...
    def notify(self, key: str, *args: object) -> None: ...
    def extract(self, path: str) -> list[str]: ...
    def choose(self, items: Iterable[str], title: str = ...) -> list[str]: ...

class LinkEvent:
    kind: str                # navigation, scheme, new_window or message
    address: str
    message: str
    page_address: str

class DownloadedFile:
    path: str
    name: str
    url: str
    mime: str
    kind: str                # 3mf, stl, step, obj, zip or unknown

class Open:
    paths: list[str]
    def __init__(self, paths: Union[str, Sequence[str]]) -> None: ...

class SaveToDownloads: ...
class Skip: ...

DownloadResult = Union[Open, SaveToDownloads, Skip, None]

def on_link(component: str) -> Callable[[_F], _F]: ...
def on_download(component: str) -> Callable[[_F], _F]: ...

class StandardSlicerLinks:
    PATTERN: str
    @classmethod
    def take_rules(cls) -> list[dict[str, str]]: ...
    @classmethod
    def parse(cls, link: Optional[str]) -> Optional[tuple[str, str]]: ...
    @classmethod
    def handle(cls, ctx: Context, event: LinkEvent) -> None: ...
