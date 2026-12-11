"""Layouts (D-PLG-002): the app draws a page or dialog from an XML file of the plugin (or a template of the app) and calls
the handlers its events name on an object of the class registered for that layout.

    from slicer.ui import page, dialog

    @page("ui/library.xml")              # the component's "layout" in plugin.json
    @dialog("ui/detail.xml")             # dialogs opened with ctx.ui.open("ui/detail.xml", ...) are handled here too
    class MyLibrary:
        def refresh(self, ctx):          # <Page on_show="refresh">
            ctx.state.setdefault("models", [])
        def search(self, ctx, value):    # <TextBox on_submit="search">: value is the text
            ctx.state.reset("models")
            ...

Handlers run on a background thread (they may wait for the network). ctx.state is the page's (or dialog's) state; it is
sent when the handler ends or at ctx.flush(). One object of the class handles every page and dialog of the layout.
"""

from . import _runtime


def page(layout):
    """Registers the class whose methods handle the events of a page layout ("ui/x.xml" or "template:library")."""
    def register(cls):
        _runtime.register_layout(cls, layout, "page")
        return cls
    return register


def popup(layout):
    """Registers the class whose methods handle the events of a viewport button's popup (its layout's root is <Popup>;
    the "popup.layout" of a viewport-button@1 component). ctx.info["workspace"] is the project tab the popup belongs to."""
    def register(cls):
        _runtime.register_layout(cls, layout, "dialog")
        return cls
    return register


def viewport_button(component):
    """Registers the class whose methods handle a viewport-button@1 component's events: on_click(ctx) (a button without a
    popup), on_workspace(ctx, session_id) (another project tab came to the front), on_workspace_closed(ctx, session_id) and
    on_page(ctx, page) ("prepare", "preview", or another page without the 3D view) and on_language(ctx, language) (the UI
    language changed: texts the plugin built itself, e.g. in a web page, should be sent again) and on_scene(ctx, value) (the
    tab's objects or selection changed, and again when the tab comes to the front: value is JSON text {"objects": [{"index",
    "name", "plate" (0-based or null), "parts", "size" ([X, Y, Z] mm as shown now)}], "selected": [object index]}). All are
    optional."""
    def register(cls):
        _runtime.register_viewport(cls, component)
        return cls
    return register


def dialog(layout):
    """Registers the class whose methods handle the events of a dialog layout (opened with ctx.ui.open)."""
    def register(cls):
        _runtime.register_layout(cls, layout, "dialog")
        return cls
    return register


__all__ = ["page", "dialog", "popup", "viewport_button"]
