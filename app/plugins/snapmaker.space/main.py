"""Snapmaker Space (built-in plugin, D-PLG-001 10): the Python port of the app's SnapmakerSpaceClient and its Snapmaker
sign-in (SignInWindow.Snapmaker).

The endpoints the reference home page uses (Lix resources/web/flutter_web main.js, checked 2026-11-13). Lists, details and
search (the list with keyword=) are public; download and the account need the Snapmaker ID token. slicer.home.sign_in_required() means the token
is missing or expired. Failures: network errors, time-outs and 5xx / 408 / 429 (HTTP status or the answer's code, e.g. the
gateway's "500 connection timed out") are IoError; other refusals are InvalidArgument. The details are for the log; their
"[code] " tag is the only part the UI may show.
"""

import json
from urllib.parse import quote, unquote, urlsplit

from slicer import ErrorCode, Failure
from slicer.helpers import array, failure_code, is_transient_status, long, number, plain_text, tagged, text
from slicer.home import Account, Detail, Download, Filament, Item, Page, Plate, Summary, sign_in_required
from slicer.templates import LibrarySource
from slicer.ui import page

MODELS_BASE = "https://api-models.snapmaker.com/api"
ACCOUNT_URL = "https://id.snapmaker.com/api/common/accounts/current"
SIGN_IN_URL = "https://id.snapmaker.com?from=orca"
CALLBACK_PATH = "/api/oauth2/callback/"
PAGE_SIZE = 24
MISSING_AUTHORIZATION = 110002
MAX_BODY_READS = 60     # SignInWindow.Snapmaker: the callback page body is read at most 60 times


def _i32(value):
    """C# (int) of a long: unchecked, wraps."""
    return ((int(value) + 2 ** 31) % 2 ** 32) - 2 ** 31


def _escape(value):
    """Uri.EscapeDataString."""
    return quote(str(value), safe="-_.~")


def _parse(body):
    """JsonDocument.Parse: strict JSON (no NaN / Infinity)."""
    def reject(name):
        raise ValueError("'%s' is not valid JSON" % name)
    return json.loads(body, parse_constant=reject)


def _is_https(url):
    """Uri.TryCreate(url, Absolute) with the https scheme."""
    try:
        parts = urlsplit(url or "")
    except ValueError:
        return False
    return parts.scheme.lower() == "https" and bool(parts.netloc)


def _string(element):
    """JsonElement.GetString(): a string, "" for null; anything else is an unexpected answer (InvalidOperationException)."""
    if element is None:
        return ""
    if isinstance(element, str):
        return element
    raise ValueError("the element is %s, not a string" % type(element).__name__)


def _int32_code(root, status):
    """root.code when it is a whole number in the int32 range (TryGetInt32), else the HTTP status."""
    if "code" not in root:
        return status
    c = root["code"]
    if isinstance(c, bool) or not isinstance(c, (int, float)):
        # C#: TryGetInt32 on a non-number throws InvalidOperationException, which no catch of GetAsync takes.
        raise Failure(ErrorCode.InternalError, "Snapmaker Space answered a code that is not a number: " + json.dumps(c)[:100])
    if isinstance(c, int) and -(2 ** 31) <= c < 2 ** 31:
        return c
    return status


def token_from(address, page_text):
    """The token in a sign-in page address (token=, as the reference reads it) or in the OAuth callback page body (JSON with
    access_token or token, possibly under data); None when neither holds one."""
    # Only a parameter named exactly "token" on a Snapmaker host: third-party sign-in pages carry id_token / access_token
    # / response_type=id_token in their addresses while the OAuth round trip is still running.
    if address is not None:
        try:
            parts = urlsplit(address)
            host = parts.hostname or ""
        except ValueError:
            parts, host = None, ""
        if parts is not None and parts.scheme.lower() == "https" and (host == "snapmaker.com" or host.endswith(".snapmaker.com")):
            for part in (parts.query + "&" + parts.fragment).split("&"):
                if not part:
                    continue
                eq = part.find("=")
                if eq > 0 and part[:eq] == "token":
                    value = unquote(part[eq + 1:])
                    if value:
                        return value
    if page_text is None or not page_text.strip():
        return None
    try:
        root = _parse(page_text.strip())
    except ValueError:
        return None
    nodes = [root, root.get("data") if isinstance(root, dict) else None]
    for node in nodes:
        if not isinstance(node, dict):
            continue
        access = text(node, "access_token")
        if access:
            return access
        token = text(node, "token")
        if token:
            return token
    return None


def _headers(ctx, auth):
    headers = {"Accept": "application/json", "Accept-Language": ctx.language}
    token = ctx.token
    if auth and token:
        headers["Authorization"] = "Bearer " + token
    return headers


def _get(ctx, url, auth):
    """GET a Space endpoint: the data object of a code 200 answer."""
    if auth and not ctx.token:
        raise sign_in_required()
    response = ctx.http.request("GET", url, headers=_headers(ctx, auth))
    status = response.status
    if status == 401:
        raise sign_in_required()
    body = response.text
    try:
        root = _parse(body)
    except ValueError as ex:
        # Not JSON: a proxy or gateway page. Only a 4xx page is a refusal; anything else may pass on the next try.
        raise Failure(failure_code(status), tagged(status, "Snapmaker Space answered HTTP %d with no JSON: %s" % (status, ex)))
    if not isinstance(root, dict):
        raise Failure(failure_code(status), tagged(status, "Snapmaker Space answered HTTP %d without an object." % status))
    code = _int32_code(root, status)
    if code == MISSING_AUTHORIZATION:
        raise sign_in_required()
    if code != 200:
        raise Failure(ErrorCode.IoError if is_transient_status(code) or is_transient_status(status) else ErrorCode.InvalidArgument,
                      tagged(code, "Snapmaker Space: HTTP %d, code %d %s" % (status, code, text(root, "msg"))))
    if not 200 <= status <= 299:
        raise Failure(failure_code(status), tagged(status, "Snapmaker Space answered HTTP %d." % status))
    data = root.get("data")
    if not isinstance(data, dict):
        raise Failure(ErrorCode.InvalidArgument, "Snapmaker Space answered without data.")
    return data


def _query(page_number):
    return "page=%d&pageSize=%d" % (page_number, PAGE_SIZE)


def _title(ctx, node):
    translated = text(node, "translatedTitle")
    return translated if translated and text(node, "translatedLang") == ctx.language else text(node, "title")


def _page(ctx, path, page_number, auth):
    data = _get(ctx, MODELS_BASE + path, auth)
    items = [Summary(id=text(m, "id"), title=_title(ctx, m), creator=text(m, "creator_name"), avatar=text(m, "creator_avatar"),
                     cover=text(m, "cover_url"), downloads=_i32(long(m, "download_count")), likes=_i32(long(m, "like_count")),
                     collects=_i32(long(m, "collect_count")))
             for m in array(data, "list")]
    items = [m for m in items if m.id]
    total = long(data, "total")
    has_more = len(items) > 0 and (len(items) >= PAGE_SIZE if total <= 0 else page_number * PAGE_SIZE < total)
    return Page(models=items, page=page_number, has_more=has_more)


def _filaments(node):
    return [Filament(type=text(f, "type"), color=text(f, "color"), used_g=number(f, "used_g"), used_m=number(f, "used_mm") / 1000)
            for f in array(node, "filaments")]


def _first_picture(pics):
    for u in pics:
        value = _string(u)
        if value:
            return value
    return ""


def _plates(profile):
    plates = []
    for i, x in enumerate(array(profile, "partitions")):
        n = long(x, "id")
        plates.append(Plate(index=_i32(n if n > 0 else i + 1), name=text(x, "name"), seconds=_i32(long(x, "secs")),
                            weight=number(x, "weight"), filaments=_filaments(x), thumbnail=_first_picture(array(x, "pics"))))
    return plates


def _profile(p):
    return Item(id=text(p, "id"), title=text(p, "title"), file_name=text(p, "fileName"), file_size=long(p, "fileSize"),
                pictures=[x for x in (_string(x) for x in array(p, "pictures")) if x], weight=number(p, "weight"),
                seconds=_i32(long(p, "secs")),
                nozzles=[float(x) for x in array(p, "nozzle") if isinstance(x, (int, float)) and not isinstance(x, bool)],
                filaments=_filaments(p), plates=_plates(p))


def _account(ctx, token):
    """The account behind a token (the reference sends the bare token to the account service)."""
    response = ctx.http.request("GET", ACCOUNT_URL, headers={"Authorization": token})
    if response.status in (401, 403):
        raise sign_in_required()
    try:
        root = _parse(response.text)
    except ValueError as ex:
        # C#: a JsonException, Tagged(ex) leaves it untagged.
        raise Failure(ErrorCode.IoError, str(ex))
    data = root.get("data") if isinstance(root, dict) else None
    if not isinstance(data, dict):
        # No account: only an answer that says so is a refusal. The gateway's "HTTP 200, code 500 connection timed out"
        # signed the user out on every hiccup (D-HOME-002).
        status = response.status
        code = root.get("code") if isinstance(root, dict) and isinstance(root.get("code"), int) and not isinstance(root.get("code"), bool) else status
        if code in (MISSING_AUTHORIZATION, 401, 403):
            raise sign_in_required()
        raise Failure(ErrorCode.IoError if is_transient_status(code) or is_transient_status(status) else ErrorCode.InvalidArgument,
                      tagged(code, "Snapmaker ID account: HTTP %d, code %d without an account" % (status, code)))
    name = text(data, "nickname") or text(data, "account") or text(data, "email")
    return Account(token=token, nickname=name, avatar=text(data, "icon") or text(data, "avatar"))


@page("template:library")
class SnapmakerSpace(LibrarySource):
    """Snapmaker Space (D-HOME-001 10.1). The plain list is not ordered by date (checked 2026-11-13), so it is "All models"."""

    lists = [("featured", "@Featured"), ("all", "@All models"), ("hot", "@Hot")]
    # Search orders (D-HOME-003, checked 2026-12-09): the reference's sort= values; no sort is newest first (the same as "latest" and
    # the site's "relevance"); "hot" is ignored with a keyword. No time range.
    sorts = [("latest", "@sort.newest"), ("downloads", "@sort.downloads"), ("like", "@sort.likes")]
    model_link = "https://space.snapmaker.com/model/{id}"
    # Search is /model/list?keyword= since the server dropped /model/search (HTTP 404, 2026-11-24); no sign-in needed.
    search_needs_sign_in = False

    def list(self, ctx, key, page):
        path = {"featured": "/model/featured?", "hot": "/model/list?sort=hot&"}.get(key, "/model/list?")
        return _page(ctx, path + _query(page), page, auth=False)

    def search(self, ctx, keyword, page, sort="latest"):
        order = "&sort=" + _escape(sort) if sort and sort != "latest" else ""
        return _page(ctx, "/model/list?keyword=" + _escape((keyword or "").strip()) + order + "&" + _query(page), page, auth=False)

    def detail(self, ctx, model_id):
        d = _get(ctx, MODELS_BASE + "/model/detail/" + _escape(model_id), auth=False)
        try:
            profiles = [_profile(p) for p in array(d, "printProfiles")]
            images = [x for x in (_string(x) for x in array(d, "images")) if x]
        except ValueError as ex:
            raise Failure(ErrorCode.InvalidArgument, "Unexpected model detail: " + str(ex))
        return Detail(id=text(d, "id"), title=_title(ctx, d), creator=text(d, "creatorName"), avatar=text(d, "creatorAvatar"),
                      description=plain_text(text(d, "description")), images=images, downloads=_i32(long(d, "downloadCount")),
                      likes=_i32(long(d, "likeCount")), collects=_i32(long(d, "collectCount")), items=profiles)

    def download(self, ctx, model_id, item_id):
        """Signed address of one print profile (needs the token); records the download as the reference does, best effort."""
        got = _get(ctx, MODELS_BASE + "/model/download/" + _escape(model_id) + "?fileType=profile&profileId=" + _escape(item_id), auth=True)
        profiles = array(got, "printProfiles")
        first = profiles[0] if profiles else None
        url = text(first, "downloadUrl") if isinstance(first, dict) else ""
        if not _is_https(url):
            raise Failure(ErrorCode.InvalidArgument, "The model has no downloadable print profile.")
        try:
            ctx.http.request("POST", MODELS_BASE + "/model/history/profile-download", headers=_headers(ctx, True),
                             json_body={"profileId": item_id})
        except Failure as failure:
            if failure.code == ErrorCode.Cancelled:
                raise
            ctx.log("download record failed: " + failure.detail, "warning")
        return Download(url=url, name=text(first, "fileName"))

    def account(self, ctx, token):
        return _account(ctx, token)

    def sign_in(self, ctx):
        """Snapmaker ID (reference WebSMUserLoginDialog): the token in a Snapmaker address or in the OAuth callback page body."""
        reads = [0]

        def judge(ctx, snapshot):
            body = snapshot.body
            if body is not None:
                reads[0] += 1
                if reads[0] > MAX_BODY_READS:
                    body = None
            return token_from(snapshot.address, body)

        return ctx.ui.sign_in_web(title="@Sign in to Snapmaker", start=SIGN_IN_URL, judge=judge, read_body_when=CALLBACK_PATH)
