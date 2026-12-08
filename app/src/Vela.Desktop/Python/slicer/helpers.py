"""Helpers for model library sources (D-PLG-001 4.2), ported from the app's OnlineModelHelpers so a Python source reads
answers and classifies failures exactly as the app's own sources do.

    from slicer.helpers import text, long, number, array, child, plain_text, tagged, failure_code, is_transient_status
"""

import html as _html
import re

from . import ErrorCode, Failure

TIMEOUT_REASON = "timeout"
NETWORK_REASON = "network"


def is_transient_status(status):
    """HTTP statuses (or answer codes) that may pass on a later try: 5xx, 408 Request Timeout, 429 Too Many Requests."""
    return 500 <= status <= 599 or status in (408, 429)


def failure_code(status):
    """InvalidArgument for a 4xx refusal (not worth a later try), IoError for everything that may pass on a later try."""
    return ErrorCode.InvalidArgument if 400 <= status <= 499 and not is_transient_status(status) else ErrorCode.IoError


def tagged(code, detail):
    """A failure detail for the log with the one part the UI may show in front: "[503] detail". The user sees at most the
    code (an HTTP status, an answer code, "timeout" or "network"), never the detail."""
    return "[" + str(code) + "] " + str(detail)


def fail(status, detail):
    """Failure(failure_code(status), tagged(status, detail))."""
    return Failure(failure_code(status), tagged(status, detail))


def plain_text(value):
    """HTML description to plain text: block tags become line breaks, other tags are dropped, entities decoded."""
    text = re.sub(r"<\s*(br|/p|/div|/li|/h[1-6])\s*/?>", "\n", value or "", flags=re.IGNORECASE)
    text = re.sub(r"<[^>]+>", "", text)
    text = _html.unescape(text)
    return re.sub(r"\n{3,}", "\n\n", text).strip()


def array(node, name):
    """node[name] when it is a list, else []."""
    value = node.get(name) if isinstance(node, dict) else None
    return value if isinstance(value, list) else []


def child(node, name):
    """node[name], or None."""
    return node.get(name) if isinstance(node, dict) else None


def text(node, name):
    """node[name] as text: a string as it is, a number as written, anything else "" (JSON true/false/null/objects too)."""
    value = node.get(name) if isinstance(node, dict) else None
    if isinstance(value, str):
        return value
    if isinstance(value, bool) or value is None:
        return ""
    if isinstance(value, int):
        return str(value)
    if isinstance(value, float):
        return repr(value) if value != int(value) or abs(value) >= 1e16 else str(value)
    return ""


_INTEGER = re.compile(r"^\s*[+-]?\d+\s*$")


def long(node, name):
    """node[name] as a whole number: an integer, or a string holding one; anything else (fractions too) 0."""
    value = node.get(name) if isinstance(node, dict) else None
    if isinstance(value, bool):
        return 0
    if isinstance(value, int):
        return value if -(2 ** 63) <= value < 2 ** 63 else 0
    if isinstance(value, str) and _INTEGER.match(value):
        number_ = int(value)
        return number_ if -(2 ** 63) <= number_ < 2 ** 63 else 0
    return 0


_FLOAT = re.compile(r"^\s*[+-]?(\d+\.?\d*|\.\d+)([eE][+-]?\d+)?\s*$")


def number(node, name):
    """node[name] as a number: a number, or a string holding one (invariant culture); anything else 0."""
    value = node.get(name) if isinstance(node, dict) else None
    if isinstance(value, bool):
        return 0.0
    if isinstance(value, (int, float)):
        return float(value)
    if isinstance(value, str) and _FLOAT.match(value):
        return float(value)
    return 0.0


__all__ = ["TIMEOUT_REASON", "NETWORK_REASON", "is_transient_status", "failure_code", "tagged", "fail", "plain_text", "array",
           "child", "text", "long", "number"]
