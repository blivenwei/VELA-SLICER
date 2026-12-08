"""MakerWorld website (built-in plugin, D-PLG-001 10): the web template with the standard slicer links.

"Open in Bambu Studio" on a model page leaves the page through bambustudio://open?file=<url>&name=<name> (or
bambustudioopen://<url>); the standard rules take that link and this handler downloads the file it names with the page's
cookies. Every download then goes through the app's default handling (3MF / STL / STEP / OBJ open, a zip is unpacked).
"""

from slicer.home import on_link, StandardSlicerLinks


@on_link("makerworld-web")
def handle(ctx, event):
    parsed = StandardSlicerLinks.parse(event.address)
    if parsed is None:
        ctx.log("not a slicer link: " + event.address[:200], "warning")
        return
    url, name = parsed
    ctx.download(url, name)
