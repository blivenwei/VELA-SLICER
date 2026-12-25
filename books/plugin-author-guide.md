# Plugin author guide

How to write, test and publish plugins for Vela Slicer.NET (Vela). [中文版：插件撰写指引](插件撰写指引.md) (the two guides have the
same content).

Plugins are Python code that runs inside the app, on the app's own Python (CPython 3.12; the Windows x64 and the macOS Apple silicon app each bundle one). A plugin can add:

- a **Home page source**: a web site inside the app, an online model library, or a page of your own (component `home-source@1`);
- a **printer connection** for a printer family, read-only in this version (component `printer-agent@1`);
- a **button in the 3D view** with a popup window of its own (component `viewport-button@1`).

Plugins have the same rights as the app: there is no sandbox. Users are told to install only plugins they trust.

Real plugins to read and copy from are the published ones in [github.com/velaslicer-plugins](https://github.com/velaslicer-plugins):
`makerworld.web` (a web site, a dozen lines of code), `snapmaker.space` and `makerworld.library` (online model libraries),
`bambu-lan` (a printer connection), `ai-assistant` (a 3D view button with a popup).

The Python package plugins import is `slicer`. Its source is in the Vela Slicer.NET repository under
`app/src/Vela.Desktop/Python/slicer/`; the app installs it as `python\Lib\slicer\` in its program folder, with type stubs
(`*.pyi`), the layout schema `slicer-ui.xsd` (for completion in an XML editor) and the `library` template layouts
(`templates\library.xml`, `detail.xml`, `card.xml`) to copy from.

## Your first plugin

A Home page source with a page of its own: a text box, a button and a counter. Make a folder named after the plugin id with
these files:

```
example.hello\
  plugin.json
  main.py
  ui\page.xml
  i18n\en.json
  i18n\zh_CN.json
```

`plugin.json`:

```json
{
  "id": "example.hello",
  "name": "@name",
  "version": "0.1.0",
  "api": 1,
  "author": "Your Name",
  "license": "MIT",
  "description": "@description",
  "entry": "main.py",
  "strings": { "en": "i18n/en.json", "zh_CN": "i18n/zh_CN.json" },
  "components": [
    { "type": "home-source@1", "id": "hello", "title": "@name", "subtitle": "@subtitle", "layout": "ui/page.xml" }
  ]
}
```

`ui/page.xml`:

```xml
<?xml version="1.0" encoding="utf-8"?>
<Page xmlns="https://snapmaker-orca.local/slicer-ui/1" on_show="refresh">
  <Stack padding="24" spacing="12">
    <Text text="@name" style="title" />
    <Row spacing="8">
      <TextBox width="240" value="{who}" placeholder="@your_name" on_submit="greet" />
      <Button text="@say_hello" variant="primary" on_click="greet" />
    </Row>
    <Text text="{message}" visible="{message}" />
    <Text text="@clicked" arg="{count}" style="muted" />
  </Stack>
</Page>
```

`main.py`:

```python
from slicer.ui import page


@page("ui/page.xml")
class Hello:
    def refresh(self, ctx):                       # <Page on_show="refresh">
        ctx.state.setdefault("count", 0)

    def greet(self, ctx, value=None):             # the button (no value) and Enter in the text box (value: the text)
        who = (ctx.state.get("who") or "").strip() or ctx.text("@world")
        ctx.state["count"] = ctx.state.get("count", 0) + 1
        ctx.state["message"] = ctx.text("@hello_to", who)
```

`i18n/en.json`:

```json
{ "name": "Hello", "subtitle": "Example plugin", "description": "Says hello.", "your_name": "Your name",
  "say_hello": "Say hello", "world": "world", "hello_to": "Hello, %1%!", "clicked": "Clicked %1% times" }
```

`i18n/zh_CN.json` holds the same keys in Chinese. To try it, see [Developing and testing](#developing-and-testing): put the
folder into the plugin folder, restart, turn the plugin on in **Plugins**, and open **Hello** in the Home page sidebar.

A plugin need not have code at all. `makerworld.web` is a web source: its plugin.json declares the site, and its
`main.py` only hands the site's "Open in Bambu Studio" links to the app. With `"links": "standard"` and no `entry` the app
does even that by itself.

## The package

A plugin is a `.zip` with `plugin.json` **at its root** (not in a subfolder) and the files it names: the entry `.py` and
other modules, `ui\*.xml` layouts, `i18n\*.json` texts, icons, and optionally a `wheels\` folder with its dependencies (see
[Dependencies](#dependencies)). The app refuses a zip larger than 200 MB unpacked, with more than 5000 files, with an entry
that would land outside the plugin folder or with the same file twice. Leave out `__pycache__`, tests and repository files.

On Windows, from inside the plugin folder:

```powershell
Compress-Archive -Path * -DestinationPath ..\example.hello-0.1.0.zip
```

On macOS, from inside the plugin folder (`-X` leaves out extra file attributes; the execute bit of programs is kept):

```sh
zip -r -X ../example.hello-0.1.0.zip . -x '*/__pycache__/*' '.*'
```

Name the zip `<id>-<version>.zip`; the Online plugins page requires that name (see [Publishing](#publishing)). A plugin with
native programs has one zip per platform, `<id>-<version>-win-x64.zip` and `<id>-<version>-macos-arm64.zip` (see
[Plugins with native parts](#plugins-with-native-parts)).

## plugin.json

| Field | |
|---|---|
| `id` | Required. 1 to 64 characters `a-z`, `0-9`, `.`, `_`, `-`, starting and ending with a letter or digit, no `..`. It is the plugin's identity: the plugin folder, its data folder and, for publishing, its repository are named after it. |
| `name` | Required, at most 100 characters (an `@key` is allowed, as in every text below). |
| `version` | Required, a semantic version `MAJOR.MINOR.PATCH`, optionally `-prerelease` and `+build` (`1.2.0`, `1.2.0-beta.1`). Updates compare versions this way. |
| `api` | Required, a whole number: the plugin interface version. This app supports `1`. A plugin with another value is refused (the Online plugins page shows it greyed, "needs a newer version of the app"). |
| `author`, `license`, `description` | Optional texts, shown in the plugin manager. |
| `entry` | The entry module, a `.py` file inside the plugin whose path parts are importable names (`main.py`, `src/main.py`). Optional: a plugin without code may leave it out. |
| `icon` | Optional, a `.png` inside the plugin, shown in the plugin manager's list (other files show the default icon). |
| `dependencies` | Optional, pip requirements: a package name with optional `[extras]`, version specifiers (`>=1.2,<2`) and a `;` environment marker. Options, URLs and file paths are refused. |
| `strings` | Optional, language code → JSON file of `key: text` (see [Texts and languages](#texts-and-languages)). |
| `platforms` | Optional, the app platforms the plugin runs on: `win-x64` (Windows x64 app), `macos-arm64` (Apple silicon Mac app). Leave it out for a pure Python plugin: it then runs everywhere. On another platform the plugin is not installed or loaded and the Online plugins page shows "Not available on macOS" / "on Windows". |
| `declares.network` | Optional, the hosts the plugin talks to. Shown to the user before installing and in the plugin's details; the app does not enforce it. |
| `components` | Required, at least one component. Each has a `type` (`home-source@1`, `printer-agent@1`, `viewport-button@1`; `@1` may be left out) and an `id` (same rules as the plugin id, unique in the plugin; default: the plugin id). An unknown type stops the plugin from installing. |

Every file plugin.json names must be inside the plugin (a relative path without `..`, `:` or a drive) and must exist.
plugin.json itself may be at most 1 MB. When the plugin loads, the app also checks that every page layout has its
`@page` class and every printer agent its `@printer_agent` class; a plugin that misses one does not load, and its log says why.

### Home page source: `home-source@1`

```json
{ "type": "home-source@1", "id": "my-site", "title": "@title", "subtitle": "example.com", "layout": "template:web",
  "url": "https://example.com/{lang}", "domains": ["example.com", "*.example.com"], "profile": "shared",
  "links": "standard", "user_agent": "MyPlugin/1.0" }
```

| Field | |
|---|---|
| `title` | Required, the entry in the Home page sidebar. `subtitle`: optional second line. |
| `layout` | Required: `template:web` (a web site with the app's toolbar, see [Web sources](#web-sources)), `template:library` (the app's online model library, see [The library template](#the-library-template)) or `ui/<file>.xml` (your own layout whose root is `<Page>`, handled by a class registered with `@page("ui/<file>.xml")`). |
| `url` | An `https` address; required for `template:web`. `{lang}` becomes `zh` or `en`. |
| `domains` | Host names (`example.com`, `*.example.com`). Pop-up windows inside these hosts stay in the app (sign-in pages); others open in the system browser. |
| `profile` | `shared` (default: the browser data all sources share) or `own` (a browser profile of the plugin, in its data folder). |
| `links` | `"standard"` or an object; see [Web sources](#web-sources). |
| `user_agent` | Printable ASCII, at most 200 characters: sent by `ctx.http` and picture downloads of this source. |

### Printer connection: `printer-agent@1`

See [Printer agents](#printer-agents).

### 3D view button: `viewport-button@1`

See [3D view buttons](#3d-view-buttons).

## Texts and languages

`strings` maps a language code to a JSON file of `key: text`, e.g. `{"zh_CN": "i18n/zh_CN.json", "zh_TW": "i18n/zh_TW.json",
"en": "i18n/en.json"}`. A value `@key` anywhere in the plugin (plugin.json texts, layouts, texts you pass to the app) shows that
text. Use the app's codes (`en`, `zh_CN`, `zh_TW`, `de`, `pt_BR`, ...); case and `-` / `_` do not matter. For each `@key` the
app tries the file of the UI language, then the same language under another code (`zh` / `zh_Hans` for `zh_CN`, `zh_Hant` /
`zh_HK` for `zh_TW`, `pt` for `pt_BR`, any `en_*` for `en`), then the other Chinese script, then English (`en`, then any
`en_*`), then the app's own texts, else the key itself. A key missing in one file is looked up in the next. Ship `en` at least.

The texts follow a language switch at once (no reload): the app looks them up each time it shows them. Texts your code builds
with `ctx.text` / `host.text` are in the language of the moment it ran. `%1%`, `%2%`... (or `{0}`, `{1}`...) in a text are
replaced by the arguments.

`ctx.language` is `zh` for both Chinese scripts and `en` for every other language. The exact UI language code is in
`ctx.app.info()["language"]`.

## Dependencies

List pip requirements in `dependencies`. Ship them as wheels in the zip's `wheels\` folder whenever you can:

1. When `wheels\` covers every requirement, the app installs them with its bundled `uv` without the network.
2. Only when the plugin ships no wheels, or they do not cover every requirement, `uv` downloads them (the shipped wheels are
   still preferred). The install card tells the user that the dependencies will be downloaded before they confirm.
3. When that download fails, the install card says the plugin needs the internet for its dependencies; the plugin is not
   installed. The install of dependencies may take at most 3 minutes.

Wheels must fit the bundled CPython 3.12: `py3-none-any`, or `cp312-*-win_amd64` on Windows and `cp312-*-macosx_*_arm64` on macOS
(a plugin that ships platform wheels publishes one zip per platform, see [Plugins with native parts](#plugins-with-native-parts)). Each installed plugin version
gets its own dependency folder, but all of them are on one interpreter's search path, first come first served: a package that
another plugin already loaded wins (the log says so). An update whose dependencies change takes effect after a restart (the
plugin manager offers "Restart now").

## Layouts

UTF-8 XML. The root is `<Page>` (a Home page source), `<Dialog>` (opened with `ctx.ui.open`), `<Popup>` (the popup of a 3D view
button) or `<Templates>` (a file of named templates only). The namespace `https://snapmaker-orca.local/slicer-ui/1` is only an
identifier (nothing is fetched from it) and may be left out; with it, an XML editor completes controls and attributes from
`slicer-ui.xsd`. Layouts are checked when loaded: errors (with file and line) go to the plugin's log; unknown attributes only
warn.

Attribute values are plain text, `@key` (the plugin's texts, then the app's), or one binding: `{path}`, `{!path}` (negated) or
`{path|count}` (also `duration`, `grams`, `bytes`, `date`). Paths read the page state, `{item.x}` in item templates,
`{cell.x}` in ItemGrid items (`small`, `lifted`, `compact`), and `.length` of lists and texts. A non-empty text or list counts
as true. `arg`, `arg2`, `arg3` replace `%1%`..`%3%` (and `{0}`..`{2}`) of a text.

State keys the app keeps (read only): `account` (`signed_in`, `nickname`, `avatar`, `checked`) and `app` (`small_cards`,
`card_scale`).

Reuse: `<Template name="card">` beside the root's control or in a `<Templates>` file; `<Use template="card"/>`; `template="card"`
on ItemGrid / List / Repeat; `<Include src="ui/x.xml"/>` (looked up next to the including file first, then from the plugin
folder; a `<Templates>` file adds its templates, any other file is inserted in place).

### Controls

Text size: plugin pages and dialogs draw texts, buttons, text boxes and drop-downs at 14 px; the rest of the window uses 16 px.
`Text` `style="title"` is 18 px; `size` sets another one.

Every control also takes: `id`, `visible`, `invisible` (hidden but keeps its place), `enabled`, `width`, `height`, `min_width`,
`min_height`, `max_width`, `margin` (`8`, `16,8` or `16,8,16,0`), `dock` (in a Row), `fill` (in a Row), `col`, `row`, `span`,
`rowspan` (in a Grid), `align`, `valign`, `tooltip`, `run` (`latest` / `drop` / `queue`: what happens when the same event fires
again before its handler ended) and `debounce` (ms, for `on_change`).

| Control | Attributes |
|---|---|
| `Page` | `on_show`, `on_hide` (hiding cancels the page's running handlers), `on_favourite` (the favourites page opens a model this source saved: `item` is the saved model, with `profile` when it opens again after "Download and Open") |
| `Dialog` | `title`, `on_open`; `width` / `height` (plain numbers) are the size of its card |
| `Popup` | `title` (default: the popup title in plugin.json), `on_open`, `on_close` |
| `Templates`, `Template`, `Use`, `Include` | -; `name`; `template`; `src` |
| `Stack` | `orientation` (vertical, horizontal), `spacing`, `padding` |
| `Row` | `spacing`, `padding` (children use `dock="right"` and `fill="true"`) |
| `Grid` | `columns`, `rows` (`200,Auto,*,2*`), `spacing`, `padding` |
| `Scroll` | `horizontal` |
| `Border` | `padding`, `radius` (1 or 4 values), `background`, `border`, `border_width`, `shadow` |
| `Spacer`, `Divider` | `size`; `orientation` |
| `Text` | `text`, `arg`, `arg2`, `arg3`, `style` (title, body, muted, caption), `wrap`, `max_lines`, `selectable`, `color`, `size`, `weight` (normal, semibold, bold), `text_align` |
| `Image` | `src` (https address or a file of the plugin), `fit` (cover, contain), `radius`, `circle`, `background` |
| `Icon` | `name` (an icon of the app) or `path` (SVG path data in a 16 × 16 box), `size`, `color` |
| `Button` | `text`, `arg`, `icon`, `variant` (primary, secondary, link, tab), `selected`, `on_click` |
| `TextBox` | `value` (two-way), `placeholder`, `password`, `on_submit`, `on_change` (value: the text; for what the user types, not for a `value` the plugin writes) |
| `Select`, `Tabs` | `items` (`{key, label}` objects or texts), `value` (two-way key), `on_select` (value: the key) |
| `Toggle` | `text`, `value` (two-way), `on_select` (value: true / false) |
| `Badge` | `text`, `color` (background; the text colour follows, a very light one gets a hairline), `radius`, `padding`, `size` |
| `ColorDot` | `color`, `size` |
| `Progress` | `value` (0..1), `indeterminate` |
| `Repeat` | `items`, `template`, `orientation`, `wrap`, `spacing`, `on_item_click` (item: its data) |
| `ItemGrid` | `items`, `template`, `item_width`, `gap`, `scale`, `hover` (dock, none), `on_item_click`, `on_reach_end` (600 px before the end) |
| `List` | `items`, `template`, `value` (two-way id), `key` (id field), `spacing`, `item_padding`, `item_radius`, `on_select` (value: the id) |
| `StatusLine` | `state` (loading, empty, end, error, none), `error` (the detail: only its `[code]` shows), `text`, `loading_text`, `empty_text`, `end_text`, `error_text` (`{0}` = code), `error_plain`, `retry` (handler), `retry_text`, `countdown_text`, `cooldown` |
| `ImageGallery` | `images`, `pictures`, `current` (two-way), `thumbnails`, `viewer_tip` |
| `Markdown` | `text` (`#` headings, `-` lists, `**bold**`) |
| `Favourite` | `item` (`{path}` to an object with `id`, optionally `title`, `cover`, `creator`, `downloads`, `likes`, `url`), `hover` (shown only while true, e.g. `{cell.lifted}`, or when saved), `style` (icon, button). The app saves the model in its local favourites (no plugin code); filled when saved. |
| `WebView` | `url` (`{lang}` = zh / en) or `html` (a page of the plugin), `profile`, `links` (a JSON file with rules as in plugin.json), `on_message` |
| `WebToolbar` | `for` (a WebView id): back, refresh, open in browser, download progress |

A `<WebView html="ui/chat.html">` page is served from the plugin folder at `https://<plugin id>.plugin.slicer/`. In the page,
`slicer.post(data)` calls the WebView's `on_message` handler (value: data), and `slicer.on_message = fn` receives what Python
sends with `ctx.ui.post(view_id, data)`.

## Handlers and state

```python
from slicer.ui import page, dialog

@page("ui/page.xml")
@dialog("ui/detail.xml")
class MyPage:
    def refresh(self, ctx):                       # <Page on_show="refresh">
        ...
    def search(self, ctx, value):                 # <TextBox on_submit="search">
        ctx.state.reset("models")                 # start over: older results of this page are dropped
        ctx.state["keyword"] = value
        ctx.state.append("models", items)         # adds cards without redrawing the others
    def open(self, ctx, item):                    # <ItemGrid on_item_click="open">
        result = ctx.ui.open("ui/detail.xml", {"model": item}, from_item=True)
```

One object of the class handles every page and dialog of its layouts; each page and dialog has its own `ctx.state` (a dict of
JSON data). A handler gets `value` (or `item`) when its event has one and the method takes a second argument. Methods whose
name starts with `_` cannot be called from a layout.

Handlers run on a background thread and may wait (the network, `ctx.sleep`). The state is sent to the page when the handler
ends, or earlier at `ctx.flush()`. Use `ctx.state.reset(...)` (not an empty list) whenever a list starts over: the app then
drops every result of older calls that arrives late. Default `run`: `latest` for on_change / on_select / on_submit, `drop` for
the others.

`ctx` of page, dialog and popup handlers:

| | |
|---|---|
| `ctx.state`, `ctx.flush()` | the state (`get`, `[]`, `setdefault`, `append(key, items)`, `reset(*keys)`, ...) |
| `ctx.http` | `request(method, url, headers, json_body, data, timeout, binary)` returns every answer (`status`, `ok`, `headers`, `text`, `content`, `json()`); `get_json`, `post_json`, `get_text`, `get_bytes` raise `Failure` outside 2xx. The app's HTTP client: the source's user agent, 30 s timeout, cancelled with the call. |
| `ctx.token`, `ctx.account` | the sign-in (see [Sign-in](#sign-in)) |
| `ctx.storage` | `get(key, default)`, `set(key, value)`, `delete(key)`: small JSON values kept in the plugin's data folder |
| `ctx.data_dir` | the plugin's data folder (keep everything you write there) |
| `ctx.language`, `ctx.text(key, *args)` | `zh` / `en`; a text of the plugin (or the app) in the UI language |
| `ctx.log(text, level)`, `print()` | the plugin's log (`info`, `warning`, `error`) |
| `ctx.notify(key, *args)` | one line shown to the user |
| `ctx.sleep(s)`, `ctx.cancelled` | wait without blocking other plugins; true once the call was cancelled (page hidden, plugin turned off) |
| `ctx.download(url, name, headers)` | downloads an https file through the app (see [Web sources](#web-sources)) |
| `ctx.app.info()` | `data_root`, `app_dir`, `slicer_cli` (path of slicer-cli.exe; `slicer-cli` on macOS), `pid`, `language`, `workspace`, `cli_enabled` |
| `ctx.ui.open(layout, state, from_item)` | opens a `<Dialog>` with this state and waits until it closes; returns what it passed to `ctx.ui.close(result)`, or `None` |
| `ctx.ui.close(result)` | closes this dialog; a `slicer.home.Download` result is downloaded and opened by the app |
| `ctx.ui.post(view, data)` | sends data to a `<WebView html=...>` page |
| `ctx.ui.confirm(text, yes)` | a yes / no question; True for yes |
| `ctx.ui.set_app("small_cards", bool)` | the card size of every model library |
| `ctx.ui.sign_in_web(...)`, `ctx.ui.sign_in_form(...)` | the app's sign-in windows (see [Sign-in](#sign-in)) |
| `ctx.ui.show_images(paths, index, titles)` | the app's picture viewer (see [3D view buttons](#3d-view-buttons)) |
| `ctx.ui.popup_open(id)` and the other popup calls | see [3D view buttons](#3d-view-buttons) |
| `ctx.info` | facts about the call (`plugin_id`, `component`, `workspace` for a popup, ...) |

Failures: `raise slicer.Failure(ErrorCode.X, "[code] detail")` with an `ErrorCode` of `slicer` (`InvalidArgument`, `IoError`,
`Unsupported`, ...). The user sees at most the code in `[...]` (an HTTP status, "timeout", "network"); the detail goes to the
log. `slicer.helpers` has `fail(status, detail)`, `failure_code(status)`, `tagged(code, detail)` and readers for JSON answers
(`text`, `long`, `number`, `array`, `child`, `plain_text`). Any other exception is logged with its traceback.

## Web sources

A `template:web` source shows its `url` in the app with a toolbar (back, refresh, open in browser, downloads). `links` decides
what happens with the page's link events: `navigation`, `scheme` (a link to another program, e.g. `bambustudio://`),
`new_window` and `message` (the page's `window.chrome.webview.postMessage`).

- `"links": "standard"` (or `"standard": true` in the object) takes the "Open in <slicer>" links (`bambustudio://open?file=...`,
  `orcaslicer://`, `prusaslicer://`, `cura://`, `bambustudioopen://`): the app downloads the https file the link names and opens
  it. Such links clicked in the system browser come to the first web source whose rules take them.
- An object: `{"standard": true, "take": [...], "outside": [...], "block": [...], "script": "page.js"}`. Each rule is
  `{"event": "new_window", "match": "<regular expression>"}` (`event` empty: every event). `take` rules hand the event to your
  `@on_link` handler, `outside` opens it in the system browser, `block` drops it; the first matching group wins in that order.
  `script` is a `.js` file of the plugin run in every page before the page's own scripts.

```python
from slicer.home import on_link, on_download, Open, SaveToDownloads, Skip, StandardSlicerLinks

@on_link("my-site")                               # the component id
def handle(ctx, event):                           # event.kind / .address / .message / .page_address
    parsed = StandardSlicerLinks.parse(event.address)
    if parsed:
        ctx.download(*parsed)                     # (url, name), with the page's cookies

@on_download("my-site")
def downloaded(ctx, file):                        # file.path / .name / .url / .mime / .kind (3mf, stl, step, obj, zip, unknown)
    return Open([file.path])                      # or SaveToDownloads(), Skip(), None (the app's default handling)
```

A source with `take` rules (other than the standard ones) needs an `@on_link` handler, or it does not load. Every download lands
in a folder of its own under the plugin's data folder (`ctx.work_dir` in `on_download`); there `ctx.extract(path)` unpacks a zip
and `ctx.choose(items, title)` lets the user tick files. Without `on_download` (or when it returns `None`) the app opens 3MF /
STL / STEP / OBJ files and unpacks zips.

## The library template

`template:library` is the app's online model library (list, search, model window, download and open, favourites). A model
site needs only the data functions:

```python
from slicer.home import Page, Summary, Detail, Item, Plate, Filament, Download, Account, sign_in_required
from slicer.templates import LibrarySource
from slicer.ui import page

@page("template:library")
class MySite(LibrarySource):
    lists = [("trending", "@Trending"), ("new", "@New")]
    sorts = [("relevance", "@Relevance"), ("downloads", "@Downloads")]   # optional: orders of search results, the first is the default
    periods = [("0", "@All time"), ("7", "@Last 7 days")]               # optional: time ranges of search results
    model_link = "https://example.com/models/{id}"                       # the model's web address, kept with a favourite
    search_needs_sign_in = False

    def list(self, ctx, key, page): ...                                  # -> Page(models=[Summary(...)], page, has_more)
    def search(self, ctx, keyword, page, sort="relevance", period="0"): ...  # -> Page (sort / period only when declared)
    def detail(self, ctx, model_id): ...                                 # -> Detail(..., items=[Item(...)])
    def download(self, ctx, model_id, item_id): ...                      # -> Download(url, name, headers)
    def account(self, ctx, token): ...                                   # -> Account(token, nickname, avatar)
    def sign_in(self, ctx): ...                                          # -> the token, or None
```

The data classes (`Summary`, `Page`, `Detail`, `Item`, `Plate`, `Filament`, `Download`, `Account`) are in `slicer.home`; see
`home.py` for their fields. An `Item` of kind `profile` is a 3MF print profile with plates and filaments, kind `file` an STL /
STEP / OBJ / ZIP shown by name and size.

With `sorts` (and `periods`) a "Sort by" row shows after a search; a click searches again from the first page with that value
(send it as the site's own parameter; offer only orders the site's API really has). The choice stays for later searches.
Without them `search(ctx, keyword, page)` is called.

Failures: `Failure(ErrorCode.IoError, "[503] ...")` for what may pass on a later try (network, timeout, 5xx / 408 / 429: the
template tries again silently three times, ten seconds apart), `Failure(ErrorCode.InvalidArgument, "[404] ...")` for
refusals, `sign_in_required()` when the site refuses the credentials (see [Sign-in](#sign-in)).

Favourites: the cards and the model window carry the app's bookmark; the app keeps saved models locally and lists them on the
Favourites page of the Home sidebar. Opening one there calls the page's `on_favourite` (the template opens the model window
with live data).

To change the look, copy `library.xml`, `detail.xml` and `card.xml` into `ui\`, set the component's `layout` to
`ui/library.xml`, register the class with `@page("ui/library.xml")` and set `detail_layout = "ui/detail.xml"` on it. The data
functions stay.

## Sign-in

The app keeps the sign-in (`ctx.token`, in the plugin's data folder: encrypted for the Windows user on Windows, on macOS in a file only the user can read) and **decides when it has
ended**. A plugin reports facts; it never signs the user out on its own.

- `sign_in(ctx)` returns the token. `ctx.ui.sign_in_web(title, start, judge, cookie_sites, read_body_when)` opens the app's
  sign-in window at `start`; about every 0.5 s and at every navigation `judge(ctx, snapshot)` runs (`snapshot.address`,
  `.cookies` of `cookie_sites`, `.body` when the address contains `read_body_when`, `.delete(cookie)`) and returns the token
  (the window closes) or `None` (keep waiting). `ctx.ui.sign_in_form(title, fields, submit, remember)` shows a form (fields:
  `name`, `type` text / password / email, `label`, `placeholder`); `submit(ctx, values)` returns the token or raises `Failure`
  (the form shows it). Both return `None` when the user closes the window.
- Raise `slicer.home.sign_in_required()` only when the site's API says the credentials are missing or refused: HTTP 401, a 403
  whose body is the API's JSON, or the site's own "not signed in" code. Never for 5xx / 408 / 429, a gateway page, or a page that
  is not the API's answer (an anti-bot check is often an HTML 403): raise `Failure(failure_code(status), tagged(status, ...))`.
- `account(ctx, token)` is also how the app checks a refused token, so it follows the same rule: `sign_in_required()` for an
  explicit refusal, any other `Failure` otherwise.
- When a call is refused, the app asks `account` with the same token. An answer, or any other failure, keeps the sign-in and the
  call fails as usual. A refusal is asked again 2 s later; after a second refusal the app runs your `sign_in` **without a window**
  and checks the token it returns; only when that gives nothing usable is the user signed out. A token the account answered to is
  trusted for a minute, and refusals at the same time share one check.
- `sign_in` must work unseen: in a renewal `ctx.ui.sign_in_web` runs off screen for at most 20 s (your `judge` sees the same
  addresses and cookies, so a site that is still signed in in the browser gives its token back), and `ctx.ui.sign_in_form`
  returns `None` at once.
- The `library` template does all of this. A plugin with its own layout calls
  `ctx.account.rejected(token, verify, renew, what)` where it would clear the token: `verify(ctx, token)` is its account call,
  `renew(ctx)` its sign-in (or `None`), `what` names the call for the log. It returns `"valid"` (keep going; the call failed for
  another reason), `"renewed"` (a new token is saved: try again) or `"signed_out"`.
- `ctx.account.save(token)` stores a token, `ctx.account.set_profile(nickname, avatar)` fills the account box (the `account`
  state key). `ctx.account.clear()` is for the user's own "Sign out" only.

## 3D view buttons

A plugin can put a button into the 3D view's lower left row, right of "Zoom to fit". The app draws it like that button (32 px,
transparent, the plugin's monochrome SVG in the theme's colour: draw with `currentColor`); a click opens or hides the plugin's
popup, or calls `on_click` when there is no popup. The button shows on the Prepare and Preview pages only; each project tab has
its own row and its own popups.

```json
{"type": "viewport-button@1", "id": "chat", "icon": "icons/chat.svg", "tooltip": "@assistant",
 "pages": ["prepare", "preview"], "order": 100,
 "popup": {"title": "@assistant", "layout": "ui/chat.xml", "width": 420, "height": 620,
           "min_width": 340, "min_height": 400, "resizable": true, "draggable": true, "remember": true}}
```

- `icon`: an `.svg` in the plugin (16 × 16 view box). The plugin cannot change the button's size, background or border.
- `tooltip`: at most 100 characters. `pages`: `prepare`, `preview` or both (default both). `order`: buttons of several plugins,
  lower first (default 100), then by plugin id. `shortcut` is read but not used in this version.
- `popup`: optional. `layout` is a layout whose root is `<Popup>`. Sizes 120 to 4000 px; default 420 × 620, minimum 340 × 400
  (never more than the size). `resizable`, `draggable`, `remember` default to true.

The popup is a window of its own in the app's dialog frame. It is not modal: the main window, the 3D view and slicer-cli go on
while it is open, project tabs can be switched, opened and closed and the app quit; a dialog the plugin opens from it is modal
and blocks those as any dialog does. It belongs to the main window (minimized with it, not on the task bar) and can be dragged
anywhere, also onto another screen, and resized. It first opens with its lower left corner 8 px above the button; with
`remember` its place and size are kept. Its close button, the button again or Esc only hide it: handlers and the web page go
on. Each project tab has its own popup: bringing another tab to the front hides this one and shows that tab's (without taking
the focus). The title follows the UI language at once. Keep the content of a `<WebView html=...>` (a conversation, say) in
Python and send it again when the page says it has (re)loaded.

```python
from slicer.ui import viewport_button, popup

@viewport_button("chat")
class Chat:
    def on_click(self, ctx): ...                  # only for a button without a popup
    def on_workspace(self, ctx, session_id): ...  # this project tab came to the front
    def on_workspace_closed(self, ctx, session_id): ...
    def on_page(self, ctx, page): ...             # "prepare", "preview", "home", "device", ...
    def on_language(self, ctx, language): ...     # the UI language changed (its code): send texts you built yourself again
    def on_scene(self, ctx, value): ...           # this tab's objects or selection changed (and when the tab comes to the
                                                  # front): JSON text {"objects": [{"index", "name", "plate", "parts",
                                                  # "size"}], "selected": [object index]}; plate is 0-based, null off every
                                                  # plate; size [X, Y, Z] mm as the 3D view shows it now

@popup("ui/chat.xml")
class ChatPopup:
    def opened(self, ctx): ...                    # <Popup on_open="opened">; ctx.info["workspace"] is the tab
    def closed(self, ctx): ...                    # <Popup on_close="closed">: hidden only
```

Every method is optional and runs on a background thread. The `ctx` of the `@viewport_button` events is the basic one (`http`,
`storage`, `text`, `log`, `app`, ...: no `state` and no `ui`). A popup handler's `ctx` is a page `ctx`. Popup requests go to the
project tab of the call (else the tab in front):

| | |
|---|---|
| `ctx.ui.popup_open(id)`, `popup_close(id)`, `popup_toggle(id)` | open, hide, or switch the popup of this plugin's button `id` |
| `ctx.ui.popup_state(id)` | `{"open", "visible", "page", "workspace"}`: open for the user, on screen now |
| `ctx.ui.set_badge(id, kind)` | the dot on the button while its popup is hidden: `none`, `busy` (grey), `attention` (orange: something waits for the user), `unread` (blue) |
| `ctx.ui.show_images(paths, index=0, titles=None)` | the app's picture viewer over the whole main window (below) |

A handler that must keep talking to its page (a chat that streams) can stay in a loop in `on_open` until `ctx.cancelled`,
posting with `ctx.ui.post`; `on_close` does not stop it. When the plugin is turned off, updated, reloaded or removed, its buttons
and popups go first and running handlers are cancelled.

**Showing pictures large.** `ctx.ui.show_images(paths, index, titles)` opens the app's picture viewer over the whole main window
of the call's project tab (from page, dialog and popup handlers). The app does the showing:

- `paths`: one picture or a list (at most 50). Only files in the plugin's data folder (`ctx.data_dir`; a relative path is taken
  there), no link or junction on the way, `.png`, `.jpg`, `.jpeg`, `.bmp`, `.gif` or `.webp`, at most 64 MB each. Anything else
  raises `Failure` (InvalidArgument) and nothing opens. Save a picture the user gave you into the data folder first.
- `index`: the picture shown first; `titles`: one caption per picture (an `@key` or plain text).
- The wheel zooms at the pointer, dragging moves, a double click switches between fitted and 1:1, ← → switch, `+` `-` `0` `1`
  zoom, fit and 1:1; the X, Esc or a click beside the picture closes it. Plugin popups hide while it is open.
- It returns once the viewer is shown; calling it again while one is open shows the new pictures in it.

slicer-cli commands useful for assistant plugins (open to everyone; `slicer-cli list` shows all): `selection.get`,
`selection.set --object n [--part n]` (select like a click in the object list, Prepare page only), `filament.colors`,
`edit.undo` / `edit.redo` (`--steps n`), `view.camera`, `view.render <png> [--object n]
[--from front|back|left|right|top|bottom|iso] [--size WxH] [--background #RRGGBB]` (drawn off screen; the user's camera is
not touched). For putting a model together from several objects: `object.list` (each part's `type`, e.g. `negative_volume` for
a cut connector hole, and the plate's `plate_origin`), `object.mesh_export --object all --all --dir <dir> --world` (every
part at once), `object.transform --path <steps.json>` (many moves and turns as one undo step), `object.assemble --objects
1,3,5-9` (merge them into one object keeping each part's filament and paint; the reply says which object each part came
from), `object.delete --objects 4,7` and `object.interference` (which parts overlap). `ctx.app.info()` gives the path of
`slicer-cli.exe` (`slicer-cli` on macOS) and whether command-line control is enabled.

## Printer agents

A plugin can provide the connection to a printer family, like OrcaSlicer 2.5's Python printer agents. This version offers the
read-only LAN part: discovery, connecting with a credential (an access code) and status. There is no command, upload or print
call yet. Example: [bambu-lan](https://github.com/velaslicer-plugins/bambu-lan).

```json
{"type": "printer-agent", "id": "my-lan", "name": "@agent_name", "description": "@agent_description",
 "section": "@section", "capabilities": ["lan-discovery", "status", "credential"],
 "credential": {"label": "@code_label", "hint": "@code_hint", "note": "@code_note"}}
```

- `id` is the agent id the app registers while the plugin is loaded. An id that is taken (the app's own `snapmaker-u1` or
  another plugin's) stops the plugin from loading.
- `name` (required, at most 100 characters) and `description`; `section` is the Device page entry (default: the name);
  `credential` texts are the prompt's (empty: the app's access-code texts).
- `capabilities`: at least one of `lan-discovery`, `status`, `credential`; anything else is refused in this version.

```python
from slicer.printer import printer_agent, PrinterAgent, CONNECTED, WRONG_CREDENTIAL, TIMED_OUT, failed

@printer_agent("my-lan")
class MyLan(PrinterAgent):
    def start(self, host):                       # the user opened the section (or a remembered printer reconnects)
        self.host = host                         # this host lives until the plugin is turned off
        host.start_thread(self.listen)           # your threads: print() and errors go to the plugin log
        return {"state": "ready", "title": "@searching"}
    def connect(self, host, printer, credential):    # printer.id / name / model / address
        ...
        return CONNECTED                         # or WRONG_CREDENTIAL, TIMED_OUT, failed("why")
    def disconnect(self, host, printer_id): ...
    def refresh(self, host, printer_id): ...     # ask for a full status again
    def action(self, host, name): ...            # a setup action you offered; return {"restart": True} to be started again
    def stop(self, host): ...                    # end every thread and process you started
```

Every method runs on a background thread. The host (the start host for your own threads, a per-call host otherwise):

| | |
|---|---|
| `host.set_setup(state, title, detail, info, actions, retry)` | `state` `"ready"`, `"setup"` (show `actions`: dicts `id`, `label`, `busy`) or `"failed"`; `retry` shows "search again". `start` may return the same dict instead. |
| `host.set_printers([...])` | the full list found: dicts `id`, `name`, `model`, `address`, `detail` (second line) |
| `host.set_connection(id, "lost")` | the connected printer dropped outside a connect call (`"lost"` or `"disconnected"`) |
| `host.set_status(id, {...})` | `temperatures` (`key` nozzle / bed / chamber or your own with `label`; `current`, `target`), `job` (`state` idle / preparing / printing / paused / finished / failed, `name`, `percent`, `layer`, `layers`, `remaining_minutes`), `slots_title`, `slots` (`label`, `material`, `name`, `color`, `remain`, `empty`, `active`), `firmware` |
| `host.confirm(text, yes)` | a yes / no question (action calls) |
| `host.progress(f)`, `host.download(url, path, headers)` | busy card progress (0..1); an https file into `data_dir` (path relative to it), with progress |
| `host.start_thread(target, *args)` | a daemon thread whose `print()` and errors go to the plugin's log |
| `host.http`, `host.storage`, `host.text`, `host.log`, `host.sleep`, `host.cancelled` | as `ctx` |
| `host.data_dir`, `host.plugin_dir`, `host.agent_id`, `host.language` | |

Texts in `set_setup` / `start`'s dict (`title`, `detail`, `info`, action `label` and `busy`), in a printer's `detail` and in
`set_status` (`label`s, `slots_title`) are plain text, an `"@key"`, or a list `["@key", arg, ...]` whose args (plain, `"@key"`
or such lists) fill `{0}`, `{1}`... (or `%1%`, `%2%`...) of the key's text, e.g. `["@row", ip, serial, "@cloud_mode"]`;
several lines: `["{0}\n{1}", "@hint", ["@info", version]]`. The app keeps them as sent and puts them into the UI language each
time it shows them, so a language switch changes them at once. Do not push `host.text(...)` results there: they stay in the
language of the moment you built them. `host.text` is for texts shown once, right away (`host.confirm`, `failed(...)`, a
`Failure`).

The app does the rest: it asks for the credential with your texts, **keeps it** (encrypted for the Windows user on Windows, readable only by the user on macOS; you only get it
in `connect`), forgets it when you answer `WRONG_CREDENTIAL` and asks again, reconnects the printer connected last when your
discovery lists it again, shows status read-only, runs actions on a busy card, and calls `stop` before the plugin is turned off,
updated, reloaded or uninstalled. Keep everything you download in `data_dir`, never in the plugin folder. slicer-cli:
`agent.list`, `agent.status --agent <id>`, `agent.start --agent <id>`, `agent.action --agent <id> --name <action> --yes`.

## Unloading: `on_unload`

A plugin that starts processes or long-lived threads ends them in an optional `on_unload()` function of its entry module:

```python
_worker = subprocess.Popen([...])

def on_unload():                                  # the app is about to unload this instance
    _worker.kill()
    _worker.wait(2)
```

The app calls it before it turns the plugin off, reloads it, updates it to another version or uninstalls it, and when the app
quits. It runs on a thread of its own after the plugin's running calls were cancelled, while its code is still loaded. The app
waits at most 5 s (when quitting, 3 s for all plugins together); an error or a hook that does not return in time goes to the
plugin's log and the unload goes on. Anything left running keeps the old version folder in use, so it cannot be deleted until
the next start (a process started from the folder, or with it as its working folder, holds it). Printer agents get their own
`stop` first. Type checkers: `slicer.PluginEntryModule`.

## Where plugins live

The app's data folder (the "data root") is `%APPDATA%\Vela Slicer.NET`, or a `data_dir` folder beside `Vela.Desktop.exe` when one
exists (portable use), or the folder given with `--datadir`. In it:

| | |
|---|---|
| `plugins\<id>\<version>-<n>\` | an installed plugin: one folder per installed version (`<n>` is a serial number). An update installs into a new folder; the old one is deleted once nothing uses it. |
| `plugin-data\<id>\` | the plugin's data folder (`ctx.data_dir`): its sign-in, `ctx.storage`, downloads, the popup's place, stored printer credentials, an `own` browser profile. Kept across updates; uninstalling asks whether to keep it. |
| `python-packages\<id>\<version>-<n>\` | the dependencies of that version |
| `plugins.json` | which plugins are on (the app's; do not edit) |
| `logs\` | the app's log files, with the plugins' lines |

Never write into the plugin's own folder: an update replaces it. Use `ctx.data_dir`.

**Dropping a folder in.** A folder `plugins\<id>\` with `plugin.json` straight in it (the folder name must equal the id) is
picked up at the next start: the app moves it into a version folder `plugins\<id>\<version>-<n>\`, lists it **turned off** and
says so on the Home page; turn it on in **Plugins**. The plugin manager's gear menu has **Open plugin folder**.

**Preinstalled plugins.** The release packages carry no plugins: users get them from the Online plugins page or a zip. A program
folder that has a `plugins\<id>\` folder beside `Vela.Desktop.exe` installs those plugins at the first start (and upgrades them
when that copy is newer); a plugin the user uninstalled is not put back. The gear menu's **Restore preinstalled plugins** shows
only then.

## Developing and testing

1. Use a data folder of your own, so your everyday settings stay untouched: start `Vela.Desktop.exe --datadir <folder>`.
2. Put your plugin folder into `<folder>\plugins\<id>\` and start the app; turn the plugin on in **Plugins** (the plugin
   manager). Your files are now in `plugins\<id>\<version>-<n>\`: edit them there, or copy your working copy over them.
3. After a change, press **Reload** in the plugin's details. When only layouts (`*.xml`, `*.html`, `*.css`) changed, the views
   redraw and the plugin's Python objects keep their state; otherwise the plugin loads again with fresh imports. A changed
   `dependencies` list needs a reinstall from a zip.
4. Read the **Log** tab of the plugin's details: load errors, layout errors with file and line, tracebacks, `print()` and
   `ctx.log` output. The same lines go to the app's log files in `logs\`.
5. Test the package the way users install it: **Install plugin from disk…** in the gear menu, or drop the zip onto the plugin
   manager. The install card shows the name, version, author, licence, where the plugin will appear, its dependencies (and
   whether they need the network) and the hosts it declares, then installs, loads and turns the plugin on. A new plugin that fails to load is not installed; a failed update
   brings the previous version back. Installing an older version asks first.
6. Scripted: `slicer-cli instance start --data-dir <folder>` starts a separate app instance, and
   `slicer-cli --data-dir <folder> plugin install --path example.hello-0.1.0.zip` runs the same check and install (it works on
   such instances only). `slicer-cli instance stop --data-dir <folder>` ends it.

Limits worth knowing: importing the entry module may take at most 30 s; if the app stops while a plugin is loading, that plugin
is turned off at the next start; `Vela.Desktop.exe --no-plugins` starts without loading any plugin.

## Publishing

The plugin manager's **Online plugins** page lists the latest GitHub release of each repository of the
[velaslicer-plugins](https://github.com/velaslicer-plugins) organisation. Only that organisation is listed. To get your plugin
listed, contact the maintainer by opening an issue in the Vela Slicer.NET repository; until then publish the zip anywhere and
users install it from disk. A listed repository must follow these rules (a repository that does not is skipped):

1. The repository is named exactly like the plugin id, is public, and is not archived or a fork.
2. `plugin.json` is at the repository root, and its `strings` files at the paths it names, as in the zip: the Online plugins page
   reads the name, description and texts from the repository at the release tag, before anything is downloaded.
3. The release tag is `v<version>` (`v1.0.4`), and plugin.json at that tag has the same `id` and `version`. Draft and
   pre-release releases are not listed: the page takes GitHub's "latest release".
4. The release has two assets: `<id>-<version>.zip` (the package, plugin.json at its root, at most 200 MB) and
   `<id>-<version>.zip.sha256` holding its SHA-256 as `<64 hex digits> *<id>-<version>.zip` (or two spaces before the file name,
   or the hex alone). A plugin with native parts has more (next section).
5. `api` must be one the app supports; otherwise the plugin is listed greyed with the reason.

Writing the checksum and the release (PowerShell and GitHub CLI):

```powershell
$zip = "example.hello-0.1.0.zip"
"$((Get-FileHash $zip -Algorithm SHA256).Hash.ToLower()) *$zip" | Set-Content -NoNewline -Encoding ascii "$zip.sha256"
gh release create v0.1.0 $zip "$zip.sha256" --title "0.1.0" --notes-file notes.md   # release notes: see below
```

When a user clicks **Install** or **Update plugin**, the app downloads the `.sha256` and the zip, checks the size GitHub lists, the
SHA-256 in the `.sha256` file and the digest GitHub keeps for the asset, and then takes the same path as **Install plugin from
disk…**: the same checks and the same confirmation card. A plugin already installed shows **Update plugin** when the release's version
is higher. The list is read without a GitHub token and kept for six hours (**Refresh** reads it again).

### Plugins with native parts

A plugin that ships a program or library built for one system (a bridge `.exe`, a compiled core, platform wheels) sets
`platforms` in plugin.json and publishes one package per platform, each with its `.sha256`:

| Asset | Content |
|---|---|
| `<id>-<version>-win-x64.zip` | the Windows x64 package |
| `<id>-<version>-macos-arm64.zip` | the Apple silicon Mac package |
| `<id>-<version>.zip` | the Windows x64 package again: app versions before macOS support only look for this name |

The app takes `<id>-<version>-<its platform>.zip` when the release has it, else `<id>-<version>.zip` only when plugin.json's
`platforms` includes its platform (or has none); otherwise the plugin is listed as "Not available on macOS" (or Windows). A pure
Python plugin publishes only `<id>-<version>.zip` and leaves `platforms` out. Both packages carry the same plugin.json.

For the macOS package: build it on a Mac (or another system that writes Unix permissions into the zip) so programs keep their
execute bit (the app restores only that bit); Apple silicon runs only signed code, and the linker's ad-hoc signature is enough.
Start helper programs with their full path from your plugin folder, and use `sys.executable` for the app's Python (it is
`python.exe` on Windows and `bin/python3.12` on macOS).

```sh
for f in example.native-1.0.0-win-x64.zip example.native-1.0.0-macos-arm64.zip example.native-1.0.0.zip; do
  echo "$(shasum -a 256 "$f" | cut -d' ' -f1) *$f" > "$f.sha256"; done
gh release create v1.0.0 example.native-1.0.0*.zip example.native-1.0.0*.zip.sha256 --title "1.0.0" --notes-file notes.md
```

### Release notes

The release text (the `--notes` / `--notes-file` of `gh release create`, the description on GitHub) is what users see under
**What's new** before they update: on the Online plugins card, on the installed plugin's page beside **Update plugin**, and in short
on the update's confirmation card. A user several versions behind sees the text of every release in between, newest first, so each
release says only what it changes.

Write it for users, not for developers: what they can do now that they could not before, what works better, what was fixed. Plain
words, one change per bullet; leave out file names, commit ids and internal names.

Format: English first, then a line holding only `---` (with an empty line before and after it), then Chinese:

```markdown
- Assemble parts after a picture: the assistant puts the parts of a model together the way the picture shows.
- Fixed: the chat window no longer stays busy after **Stop**.

---

- 按效果图拼装零件：助手按图片把模型的零件拼到一起。
- 修正：点**停止**后聊天窗口不会一直显示忙。
```

- The app shows the Chinese part when the app is in Chinese (Simplified or Traditional), else the English part. A text without the
  `---` line is shown whole in every language.
- Do not add install steps: the app installs the update itself. Paragraphs starting with `Install:` or `安装：` are left out of
  the app's view (older releases carried them).
- The app reads headings (`##`), bullets (`-`, `1.`, indented for sub-items), **bold**, `code` and links (`[text](https://…)`, opened
  in the browser). Other Markdown shows as plain text; HTML tags and images are dropped. Long texts are cut after the first lines
  with **Show more**, and the confirmation card shows the first four lines, so put the most important change first.
- Drafts and pre-releases are not shown; editing the text of a published release changes what the app shows (it reads the release
  list again at most every six hours).

A README in the repository that says what the plugin does and how to install it (from the Online plugins page, or from the
release zip with **Install plugin from disk…**) helps users who find the repository first.
