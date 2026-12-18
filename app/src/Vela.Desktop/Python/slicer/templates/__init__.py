"""Templates of the app (D-PLG-002 6).

template:library is the app's Online Models page (library.xml) and model window (library-detail.xml), driven by
LibrarySource. A model site needs only the five data functions and sign_in:

    from slicer import Failure, ErrorCode
    from slicer.home import Page, Summary, Detail, Item, Download, Account, sign_in_required
    from slicer.templates import LibrarySource
    from slicer.ui import page

    @page("template:library")
    class MySite(LibrarySource):
        lists = [("trending", "@Trending"), ("new", "@New")]
        search_needs_sign_in = False

        def list(self, ctx, key, page) -> Page: ...
        def search(self, ctx, keyword, page) -> Page: ...
        def detail(self, ctx, model_id) -> Detail: ...
        def download(self, ctx, model_id, item_id) -> Download: ...
        def account(self, ctx, token) -> Account: ...
        def sign_in(self, ctx):            # returns the token, or None when the user gave up
            return ctx.ui.sign_in_web(title="@Sign in", start="https://example.com/login", judge=...)

Sorting search results (D-HOME-003): set sorts = [(key, label), ...] (the first is the default) and, when the site has one, periods
= [(key, label), ...] (a time range); search is then called as search(ctx, keyword, page, sort=key, period=key) (only the
declared ones). A source without them keeps search(ctx, keyword, page). model_link ("https://example.com/models/{id}") is the
model's web address kept with a favourite.

Failures: raise Failure(ErrorCode.IoError, "[503] ...") for what may pass on a later try (network, time-out, 5xx / 408 /
429: tried again silently three times, ten seconds apart), Failure(ErrorCode.InvalidArgument, "[404] ...") for refusals,
and slicer.home.sign_in_required() when the token is missing or expired. The user sees at most the code in [...].

To change the layout, copy library.xml, detail.xml and card.xml from <install>\\python\\Lib\\slicer\\templates\\ into the
plugin's ui folder and point the component's "layout" at ui/library.xml and LibrarySource.detail_layout at ui/detail.xml; the
data functions stay. The layouts use generic controls only (D-PLG-002 0.2); the texts the cards and rows show (times, grams,
chips, plates) are prepared here (_item) as the old Online Models wrote them.
"""

import threading

from .. import ErrorCode, Failure
from ..home import Download, _plain, is_sign_in_required

LIBRARY = "template:library"
LIBRARY_DETAIL = "template:library-detail"


def _mark_load_more(s):
    """load_more_shown, the Load more button of library.xml: more pages, not loading and not failed (OnlineLibraryView)."""
    s["load_more_shown"] = bool(s.get("more", False)) and s.get("status") == "none" and bool(s.get("models"))


def _card(summary, link=""):
    return {"id": str(summary.id), "title": summary.title, "creator": summary.creator, "avatar": summary.avatar,
            "cover": summary.cover, "downloads": int(summary.downloads), "likes": int(summary.likes),
            "collects": int(summary.collects), "url": link}


def _options(pairs):
    return [{"key": str(key), "label": label} for key, label in pairs]


def _mark_sort_row(s):
    """sort_shown, the "Sort by" row of library.xml: a search is shown and the source has sorts or periods (D-HOME-003)."""
    s["sort_shown"] = bool(s.get("keyword")) and bool(s.get("sorts") or s.get("periods"))


def _filament(f):
    return {"type": f.type, "color": f.color, "used_g": float(f.used_g), "used_m": float(f.used_m)}


def duration_text(seconds):
    """Snapmaker Space's wording on a profile card: "13h7min", at least "1min"."""
    seconds = max(0, int(seconds))
    hours, minutes = seconds // 3600, seconds % 3600 // 60
    return "%dh%dmin" % (hours, minutes) if hours >= 1 else "%dmin" % max(1, minutes)


def grams_text(grams):
    """Whole grams ("30g"); under 1 g one decimal, so a trace does not read "0g"."""
    grams = float(grams)
    if grams < 1:
        text = ("%.1f" % grams).rstrip("0").rstrip(".")
        return (text or "0") + "g"
    return "%dg" % int(grams + 0.5)


def _decimals(value, most):
    text = ("%." + str(most) + "f") % float(value)
    return text.rstrip("0").rstrip(".") if "." in text else text


def nozzle_text(nozzles):
    """"0.4mm", several "0.4/0.6mm" (one or two decimals, as "0.0#")."""
    shown = []
    for n in nozzles:
        text = "%.2f" % float(n)
        if text.endswith("0"):
            text = text[:-1]
        if text not in shown:
            shown.append(text)
    return "/".join(shown) + "mm" if shown else ""


def _chips(filaments):
    chips = []
    for f in filaments[:24]:
        text = f.type or "?"
        if f.used_g > 0:
            text += " | " + grams_text(f.used_g)
        chips.append({"text": text, "color": f.color, "tip": "%s %s m" % (f.type, _decimals(f.used_m, 2)) if f.used_m > 0 else ""})
    return chips


def _plates_tip(ctx, plates):
    lines = []
    for p in plates:
        parts = [p.name or ctx.text("@Plate %1%", p.index), duration_text(p.seconds) if p.seconds > 0 else "",
                 grams_text(p.weight) if p.weight > 0 else "",
                 ", ".join("%s %s" % (f.type, grams_text(f.used_g)) for f in p.filaments if f.used_g > 0)]
        lines.append("  ·  ".join(x for x in parts if x))
    return "\n".join(lines)


def _item(ctx, i):
    pictures = [p for p in i.pictures if p]
    return {"id": str(i.id), "title": i.title, "file_name": i.file_name, "file_size": int(i.file_size),
            "pictures": pictures, "weight": float(i.weight), "seconds": int(i.seconds),
            "nozzles": [float(n) for n in i.nozzles], "filaments": [_filament(f) for f in i.filaments],
            "plates": [{"index": int(p.index), "name": p.name, "seconds": int(p.seconds), "weight": float(p.weight),
                        "filaments": [_filament(f) for f in p.filaments], "thumbnail": p.thumbnail} for p in i.plates],
            "kind": i.kind or "profile",
            # What the profile row shows (card.xml, profile-row).
            "is_file": (i.kind or "profile") == "file", "title_shown": i.title or i.file_name, "picture": pictures[0] if pictures else "",
            "time_text": duration_text(i.seconds) if i.seconds > 0 else "", "weight_text": grams_text(i.weight) if i.weight > 0 else "",
            "nozzle_text": nozzle_text(i.nozzles), "plate_count": len(i.plates), "plates_tip": _plates_tip(ctx, i.plates),
            "chips": _chips(i.filaments)}


class LibrarySource:
    """The behaviour of the app's Online Models over five data functions (D-PLG-002 6): lists, search (signed in first when
    search_needs_sign_in), large / small cards, the next page near the bottom, silent tries after a transient failure, Retry
    with its countdown, "Sign in again to search." after an expired sign-in, the account box, and the model window."""

    lists = []                       # [(key, label)]: label is an @key of the plugin's strings or of the app
    sorts = []                       # [(key, label)]: orders of search results, the first is the default (D-HOME-003)
    periods = []                     # [(key, label)]: time ranges of search results, the first is the default
    model_link = ""                  # the model's web address, "{id}" is the model id (kept with a favourite)
    search_needs_sign_in = False
    detail_layout = LIBRARY_DETAIL
    silent_retries = 3               # OnlineLibraryView.SilentRetries
    retry_delay = 10.0               # OnlineLibraryView.RetryDelay (seconds)
    _slicer_dialogs = (LIBRARY_DETAIL,)

    def __init__(self):
        self._loading = {}
        self._guard = threading.Lock()

    # ------------------------------------------------------------ data functions (the plugin's)

    def list(self, ctx, key, page):
        raise Failure(ErrorCode.Unsupported, "list is not implemented")

    def search(self, ctx, keyword, page):
        raise Failure(ErrorCode.Unsupported, "search is not implemented")

    def detail(self, ctx, model_id):
        raise Failure(ErrorCode.Unsupported, "detail is not implemented")

    def download(self, ctx, model_id, item_id):
        raise Failure(ErrorCode.Unsupported, "download is not implemented")

    def account(self, ctx, token):
        raise Failure(ErrorCode.Unsupported, "account is not implemented")

    def sign_in(self, ctx):
        return None

    # ------------------------------------------------------------ the list page (library.xml)

    def refresh(self, ctx):
        """on_show: the first time the first page; after a hide that cut a page off, that page again. Otherwise the page stays
        as it was (owner 12-09: list tab, keyword, loaded pages and scroll kept like a browser tab; nothing reloads on its own,
        only a list tab, a search, Retry or the next page load). A model window left by "Download and Open" opens again."""
        s = ctx.state
        if "lists" not in s:
            s["lists"] = [{"key": key, "label": label} for key, label in self.lists]
            first = self.lists[0][0] if self.lists else ""
            s.update(list=first, tab=first, keyword="",
                     search_hint="@Search models (sign-in required)" if self.search_needs_sign_in else "@Search models")
        if "sorts" not in s:
            s.update(sorts=_options(self.sorts), sort=str(self.sorts[0][0]) if self.sorts else "",
                     periods=_options(self.periods), period=str(self.periods[0][0]) if self.periods else "")
            _mark_sort_row(s)
        if "models" not in s:
            self.load_more(ctx, reset=True)
        elif s.get("status") == "loading":
            self.load_more(ctx, resume=True)
        self._check_account(ctx)
        shown = s.get("detail")
        if isinstance(shown, dict) and shown.get("id"):
            self._show_detail(ctx, shown, from_item=False)

    def pause(self, ctx):
        """on_hide: the app has cancelled the running loads already; nothing else to do."""

    def switch_list(self, ctx, value):
        ctx.state.pop("detail", None)
        ctx.state.update(list=value, tab=value, keyword="")
        _mark_sort_row(ctx.state)
        self.load_more(ctx, reset=True)

    def sort_select(self, ctx, value):
        """A sort of the "Sort by" row: the search again from its first page with that order (D-HOME-003)."""
        self._search_again(ctx, "sort", value, [k for k, _ in self.sorts])

    def period_select(self, ctx, value):
        """A time range of the "Sort by" row: the search again from its first page."""
        self._search_again(ctx, "period", value, [k for k, _ in self.periods])

    def _search_again(self, ctx, key, value, known):
        s = ctx.state
        value = str(value or "")
        if value not in [str(k) for k in known]:
            return
        s.pop("detail", None)
        s[key] = value
        if s.get("keyword"):
            self.load_more(ctx, reset=True)

    def search_submit(self, ctx, value):
        s = ctx.state
        s.pop("detail", None)
        text = (value or "").strip()
        if not text:
            s.update(keyword="", tab=s.get("list", ""))
            _mark_sort_row(s)
            self.load_more(ctx, reset=True)
            return
        if self.search_needs_sign_in and not ctx.token and not self._sign_in(ctx):
            return
        s.update(keyword=text, tab="")
        _mark_sort_row(s)
        self.load_more(ctx, reset=True)

    def retry(self, ctx):
        """The Retry button: one try, no silent ones (the button counts down meanwhile)."""
        self.load_more(ctx, manual=True)

    def load_more(self, ctx, reset=False, manual=False, resume=False):
        """The next page (on_reach_end, the Load more button, and the start of every list). After a failure only Retry or another
        list loads again."""
        try:
            self._load_more(ctx, reset, manual, resume)
        finally:
            _mark_load_more(ctx.state)

    def _load_more(self, ctx, reset, manual, resume):
        s = ctx.state
        if reset:
            if not ctx.state.reset("models", "page", "more", "status", "error", "notice"):
                return      # a newer start of the list (a later click) has taken over
            s.update(models=[], page=0, more=True, status="none", error="", notice="")
        elif not manual and not resume and (s.get("status") in ("error", "loading") or not s.get("more", True)):
            return
        if not s.get("more", True) and not manual:
            return
        key = ctx.page_id
        with self._guard:
            if self._loading.get(key) == ctx.generation:
                return
            self._loading[key] = ctx.generation
            mine = ctx.generation
        try:
            self._load(ctx, manual)
        finally:
            with self._guard:
                if self._loading.get(key) in (mine, ctx.generation):
                    self._loading.pop(key, None)

    def _load(self, ctx, manual):
        s = ctx.state
        notice = s.get("notice", "")
        s.update(status="loading", error="", notice="")
        _mark_load_more(s)
        ctx.flush()
        page = int(s.get("page", 0)) + 1
        keyword = s.get("keyword", "")
        token = ctx.token                    # the sign-in this page is asked with
        retries = 0 if manual else self.silent_retries
        attempt = 0
        signed_in_again = False
        while True:
            attempt += 1
            try:
                got = self._search(ctx, keyword, page) if keyword else self.list(ctx, s.get("list", ""), page)
                break
            except Failure as failure:
                if failure.code == ErrorCode.Cancelled:
                    raise
                if is_sign_in_required(failure):
                    verdict = self._rejected(ctx, token, "search" if keyword else "list " + str(s.get("list")))
                    if verdict == "valid":
                        # The sign-in still works (D-HOME-002): this page failed for another reason.
                        s.update(status="error", error=failure.detail)
                        return
                    current = ctx.token
                    if verdict == "renewed" and not signed_in_again:
                        token, signed_in_again = current, True
                        continue
                    if current and current != token and not signed_in_again:
                        # The user signed in again while this page loaded: ask once more with the new sign-in.
                        token, signed_in_again = current, True
                        continue
                    # Signed out while searching: the plain list from its first page, with the hint.
                    s.update(keyword="", tab=s.get("list", ""))
                    _mark_sort_row(s)
                    with self._guard:   # handlers of the page run on several threads
                        if self._loading.get(ctx.page_id) == ctx.generation:
                            self._loading.pop(ctx.page_id, None)
                    self.load_more(ctx, reset=True)
                    ctx.state["notice"] = "@Sign in again to search."
                    return
                again = failure.code == ErrorCode.IoError and attempt <= retries
                ctx.log("%s page %d: try %d of %d failed (%d)%s: %s" % ("search" if keyword else "list " + str(s.get("list")), page,
                        attempt, retries + 1, failure.code, ", trying again in %g s" % self.retry_delay if again else "", failure.detail), "warning")
                if not again:
                    s.update(status="error", error=failure.detail)
                    return
                ctx.sleep(self.retry_delay)
        cards = [_card(m, self._link(m.id)) for m in got.models if str(m.id)]
        s.append("models", cards)
        count = len(s.get("models") or [])
        more = bool(got.has_more)
        s.update(page=page, more=more, status="none" if more else ("end" if count else "empty"))
        if notice:
            s["notice"] = notice

    def _search(self, ctx, keyword, page):
        """search with the chosen sort and time range of the sources that declare them (D-HOME-003)."""
        s = ctx.state
        wanted = {}
        if self.sorts:
            sort = str(s.get("sort") or "")
            wanted["sort"] = sort if sort in [str(k) for k, _ in self.sorts] else str(self.sorts[0][0])
        if self.periods:
            period = str(s.get("period") or "")
            wanted["period"] = period if period in [str(k) for k, _ in self.periods] else str(self.periods[0][0])
        return self.search(ctx, keyword, page, **wanted)

    def _link(self, model_id):
        return self.model_link.replace("{id}", str(model_id)) if self.model_link and str(model_id) else ""

    def _check_account(self, ctx):
        """The stored sign-in's name and picture, once; an expired sign-in is forgotten (OnlineModelSession.RefreshAccountAsync)."""
        account = ctx.state.get("account") or {}
        if not account.get("signed_in") or account.get("checked"):
            return
        token = ctx.token
        if not token:
            return
        try:
            got = self.account(ctx, token)
        except Failure as failure:
            if failure.code == ErrorCode.Cancelled:
                raise
            if is_sign_in_required(failure) and self._rejected(ctx, token, "account") != "valid":
                return                        # renewed (its profile is read on the next show) or signed out
            ctx.log("account: %d %s" % (failure.code, failure.detail), "warning")
            ctx.account.set_profile("", "", token)
            return
        ctx.account.set_profile(got.nickname, got.avatar, token)

    def _sign_in(self, ctx):
        """Signs in (the plugin's sign_in) and reads the account; False when the user closed the window."""
        token = self.sign_in(ctx)
        if not token:
            return False
        ctx.account.save(token)
        try:
            got = self.account(ctx, token)
            ctx.account.set_profile(got.nickname, got.avatar, token)
        except Failure as failure:
            if failure.code == ErrorCode.Cancelled:
                raise
            if is_sign_in_required(failure) and self._rejected(ctx, token, "account", renew=False) == "signed_out":
                return True
            ctx.account.set_profile("", "", token)
        return True

    def _rejected(self, ctx, token, what, renew=True):
        """A call answered sign_in_required(): the app judges it (D-HOME-002, ctx.account.rejected): "valid", "renewed" or
        "signed_out". The account call checks the token; a renewal runs this source's sign_in without a window."""
        return ctx.account.rejected(token, lambda call, value: self.account(call, value),
                                    (lambda call: self.sign_in(call)) if renew else None, what)

    def cards_large(self, ctx):
        ctx.ui.set_app("small_cards", False)

    def cards_small(self, ctx):
        ctx.ui.set_app("small_cards", True)

    def sign_in_clicked(self, ctx):
        self._sign_in(ctx)

    def sign_out_clicked(self, ctx):
        ctx.account.clear()           # the user's own sign-out: whatever is saved

    def open_detail(self, ctx, item):
        self._show_detail(ctx, self._shown(item), from_item=True)

    def open_favourite(self, ctx, item):
        """<Page on_favourite>: the favourites page opens one of this source's saved models (D-HOME-003). The model window
        fetches it live; it is not kept in this page's state (the favourites page reopens it after "Download and Open")."""
        shown = self._shown(item)
        if item.get("profile"):
            shown["profile"] = str(item.get("profile"))
        self._open_window(ctx, shown, from_item=not item.get("profile"))

    def _shown(self, item):
        model_id = str(item.get("id", ""))
        return {"id": model_id, "title": item.get("title", ""), "creator": item.get("creator", ""),
                "cover": item.get("cover", ""), "picture": item.get("cover", ""),
                "downloads": item.get("downloads", 0), "likes": item.get("likes", 0), "url": item.get("url") or self._link(model_id)}

    def _show_detail(self, ctx, shown, from_item):
        """The model window. Kept in the page's state ("detail") while it is open and after "Download and Open" (with the profile
        chosen), so coming back to Home shows it again, as a web page stays on the model (owner 12-09); closing it forgets it."""
        s = ctx.state
        s["detail"] = shown
        ctx.flush()                    # before the window: leaving Home ends this call, the window must be on record by then
        result = self._open_window(ctx, shown, from_item)
        if isinstance(result, dict) and isinstance(result.get("$download"), dict):
            s["detail"] = dict(shown, profile=str(result.get("profile") or ""))
        else:
            s.pop("detail", None)

    def _open_window(self, ctx, shown, from_item):
        opened = {k: v for k, v in shown.items() if k != "profile"}
        if shown.get("profile"):
            opened["wanted"] = shown["profile"]
        # What the bookmark of the model window saves (<Favourite item="{favourite}">).
        opened["favourite"] = {k: shown.get(k, "") for k in ("id", "title", "creator", "cover", "downloads", "likes", "url")}
        return ctx.ui.open(self.detail_layout, state=opened, from_item=from_item)

    # ------------------------------------------------------------ the model window (library-detail.xml)

    def detail_open(self, ctx):
        s = ctx.state
        s.update(status="loading", error="", status_text="", can_download=False, profiles=[], no_profiles=False)
        ctx.flush()
        try:
            d = self.detail(ctx, s.get("id", ""))
        except Failure as failure:
            if failure.code == ErrorCode.Cancelled:
                raise
            ctx.log("model %s detail failed (%d): %s" % (s.get("id"), failure.code, failure.detail), "warning")
            s.update(status="error", error=failure.detail, error_text="@Loading failed ({0}).", error_plain="@Loading failed.")
            return
        images = [u for u in d.images if u]
        gallery = []
        for url in images + [p for i in d.items for p in i.pictures]:
            if url and url not in gallery:
                gallery.append(url)
        items = [_item(ctx, i) for i in d.items]
        s.update(status="none", description=d.description, images=images[:12], gallery=gallery, profiles=items, no_profiles=not items)
        saved = dict(s.get("favourite") or {})
        model_id = str(s.get("id") or d.id)     # the id it was opened with, as the card that saved it
        saved.update(id=model_id, title=d.title or saved.get("title", ""), creator=d.creator or saved.get("creator", ""),
                     cover=saved.get("cover") or (images[0] if images else ""), downloads=int(d.downloads), likes=int(d.likes),
                     url=saved.get("url") or self._link(model_id))
        s["favourite"] = saved
        # The window opens on the model's cover (owner 12-17, it plays when animated): the card's cover, else the first of the
        # model's pictures. The profile chosen at the start keeps its picture for the user's own pick; with no cover at all the
        # profile's picture shows, as before.
        cover = s.get("cover") or (images[0] if images else "")
        if cover:
            s["picture"] = cover
        if items:
            wanted = s.get("wanted")   # the profile chosen before "Download and Open", when the window opens again
            self._choose(ctx, wanted if any(i["id"] == wanted for i in items) else items[0]["id"], show_picture=not cover)

    def pick(self, ctx, value):
        # A row click hands over the row's item (the runtime prefers it to the value): its id is the profile.
        if isinstance(value, dict):
            value = str(value.get("id", ""))
        self._choose(ctx, value, show_picture=True)

    def _choose(self, ctx, value, show_picture):
        s = ctx.state
        chosen = next((i for i in s.get("profiles") or [] if i["id"] == value), None)
        if chosen is None:
            return
        s["profile"] = value
        if show_picture and chosen["pictures"]:
            s["picture"] = chosen["pictures"][0]
        if not s.get("downloading"):
            s["can_download"] = True

    def download_open(self, ctx):
        s = ctx.state
        profile = next((i for i in s.get("profiles") or [] if i["id"] == s.get("profile")), None)
        if profile is None or s.get("downloading"):
            return
        # Greyed at the click, before the sign-in: a second click must not start a second download.
        s.update(downloading=True, can_download=False, status="none", status_text="@Preparing download...")
        ctx.flush()
        try:
            token = ctx.token
            if not token and not self._sign_in(ctx):
                s["status_text"] = ""
                return
            try:
                link = self.download(ctx, s.get("id", ""), profile["id"])
            except Failure as failure:
                if not is_sign_in_required(failure):
                    raise
                verdict = self._rejected(ctx, token or ctx.token, "model %s download link" % s.get("id"))
                if verdict == "valid":
                    raise                 # the sign-in still works (D-HOME-002): the download failed for another reason
                if verdict == "signed_out" and not self._sign_in(ctx):
                    s["status_text"] = "@Sign in to download."
                    return
                link = self.download(ctx, s.get("id", ""), profile["id"])
            if not isinstance(link, Download):
                raise Failure(ErrorCode.InvalidArgument, "download returned %r" % (link,))
            if not link.name:
                link.name = profile.get("file_name") or s.get("title", "") or "model"
            link.kind = profile.get("kind") or "profile"
            # The profile goes along to the page (_show_detail): back on Home the model window opens on it again.
            ctx.ui.close({"$download": _plain(link), "profile": profile["id"]})
        except Failure as failure:
            if failure.code == ErrorCode.Cancelled:
                s["status_text"] = ""     # no stale "Preparing download..." (a cancel, or a source that told the user itself)
                raise
            ctx.log("model %s download link failed (%d): %s" % (s.get("id"), failure.code, failure.detail), "warning")
            s.update(status="error", error=failure.detail, error_text="@Download failed ({0}).", error_plain="@Download failed.", status_text="")
        finally:
            s["downloading"] = False
            s["can_download"] = bool(s.get("profile"))


__all__ = ["LibrarySource", "LIBRARY", "LIBRARY_DETAIL"]
