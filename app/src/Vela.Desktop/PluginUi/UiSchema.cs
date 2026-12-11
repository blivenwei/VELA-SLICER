using System.Text;

namespace Vela.Desktop.PluginUi;

/// <summary>What an attribute holds, checked when the layout is read; bindable kinds may also be a <c>{path}</c> binding.</summary>
internal enum UiAttributeKind { Text, Bool, Number, Int, Thickness, Enum, Handler, Items, Lengths, Color, File, Run, IconName }

internal sealed record UiAttribute(string Name, UiAttributeKind Kind, string Help, bool Bindable = true, string[]? Values = null);

internal sealed record UiElement(string Name, string Help, UiAttribute[] Attributes, UiChildren Children);

internal enum UiChildren { None, Many, One, Template }

/// <summary>
/// The layout language: base controls, business controls, WebView and the roots Page / Dialog. One table drives the layout
/// check, the control factory and the shipped <c>slicer-ui.xsd</c> (<see cref="ToXsd"/>, kept equal by a test).
/// </summary>
internal static class UiSchema
{
    internal const string Namespace = "https://snapmaker-orca.local/slicer-ui/1";

    private static UiAttribute A(string name, UiAttributeKind kind, string help, bool bindable = true) => new(name, kind, help, bindable);
    private static UiAttribute E(string name, string help, bool bindable, params string[] values) => new(name, UiAttributeKind.Enum, help, bindable, values);
    private static UiAttribute H(string name, string help) => new(name, UiAttributeKind.Handler, help, false);

    internal static readonly UiAttribute[] Common =
    [
        A("id", UiAttributeKind.Text, "Name of the control (WebView ids for WebToolbar and ctx.ui.post).", false),
        A("visible", UiAttributeKind.Bool, "Shown or not, e.g. {signed_in} or {!signed_in}."),
        A("invisible", UiAttributeKind.Bool, "Not drawn but keeps its place (two texts that swap without moving the rest)."),
        A("enabled", UiAttributeKind.Bool, "Usable or greyed."),
        A("width", UiAttributeKind.Number, "Width in pixels."),
        A("height", UiAttributeKind.Number, "Height in pixels."),
        A("min_width", UiAttributeKind.Number, "Smallest width in pixels.", false),
        A("min_height", UiAttributeKind.Number, "Smallest height in pixels.", false),
        A("max_width", UiAttributeKind.Number, "Largest width in pixels.", false),
        A("margin", UiAttributeKind.Thickness, "Space around: 8, 16,8 or 16,8,16,0.", false),
        E("dock", "Side in a Row (left or right; top / bottom stack in a Row too).", false, "left", "right", "top", "bottom"),
        A("fill", UiAttributeKind.Bool, "Takes the rest of a Row.", false),
        A("col", UiAttributeKind.Int, "Grid column (from 0).", false),
        A("row", UiAttributeKind.Int, "Grid row (from 0).", false),
        A("span", UiAttributeKind.Int, "Grid columns taken.", false),
        A("rowspan", UiAttributeKind.Int, "Grid rows taken.", false),
        E("align", "Horizontal alignment in the parent.", false, "left", "center", "right", "stretch"),
        E("valign", "Vertical alignment in the parent.", false, "top", "center", "bottom", "stretch"),
        A("tooltip", UiAttributeKind.Text, "Tooltip text (@key or {path})."),
        new("run", UiAttributeKind.Run, "When the same event fires again before its handler ended: latest (cancel the older one), drop (ignore the new one) or queue.", false, ["latest", "drop", "queue"]),
        A("debounce", UiAttributeKind.Int, "on_change waits this many milliseconds of no typing.", false),
    ];

    internal static readonly UiElement[] Elements =
    [
        new("Page", "Root of a home source layout. on_show / on_hide when the source is shown or hidden (hiding cancels its running handlers). Named <Template>s and <Include>s may stand beside its one control.",
            [H("on_show", "Handler when the page is shown."), H("on_hide", "Handler when the page is hidden."),
             H("on_favourite", "Handler when the favourites page opens a model this source saved (item: the saved model; profile: the print profile to show again after Download and Open).")], UiChildren.Many),
        new("Dialog", "Root of a dialog layout (ctx.ui.open): width / height (numbers, no {binding}) are the size of its card, title the title bar.",
            [A("title", UiAttributeKind.Text, "Title bar text."), H("on_open", "Handler when the dialog has opened.")], UiChildren.Many),
        new("Popup", "Root of the popup of a viewport-button@1 component (a panel over the 3D view, not a window): its size, title and position come from plugin.json; on_open / on_close when it is shown or hidden (hiding does not stop the plugin's work).",
            [A("title", UiAttributeKind.Text, "Title bar text (default: the popup title of plugin.json)."), H("on_open", "Handler when the popup is shown."), H("on_close", "Handler when the popup is hidden.")], UiChildren.Many),
        new("Templates", "Root of a file of named templates only (included with <Include src=...>).", [], UiChildren.Many),
        new("Template", "A layout for one item ({item.x} reads the item): inside ItemGrid / List / Repeat, or named (name=...) for <Use> and template=...",
            [A("name", UiAttributeKind.Text, "Name of a shared template.", false)], UiChildren.One),
        new("Use", "Draws the named template here (with the current item).", [A("template", UiAttributeKind.Text, "The template's name.", false)], UiChildren.None),
        new("Include", "Inserts another layout file of the plugin here (its control, or its named templates when its root is <Templates>).",
            [A("src", UiAttributeKind.File, "The file: next to this one, else from the plugin folder.", false)], UiChildren.None),
        new("Stack", "Children one below the other (or side by side).",
            [E("orientation", "vertical (default) or horizontal.", false, "vertical", "horizontal"), A("spacing", UiAttributeKind.Number, "Space between children.", false),
             A("padding", UiAttributeKind.Thickness, "Space inside.", false)], UiChildren.Many),
        new("Row", "Children side by side; dock=\"right\" puts one at the right end, fill=\"true\" lets one take the rest.",
            [A("spacing", UiAttributeKind.Number, "Space between children.", false), A("padding", UiAttributeKind.Thickness, "Space inside.", false)], UiChildren.Many),
        new("Grid", "Rows and columns: columns=\"200,1,*\", rows=\"52,*\" (pixels, Auto, * or 2*); children use col / row / span.",
            [A("columns", UiAttributeKind.Lengths, "Column widths.", false), A("rows", UiAttributeKind.Lengths, "Row heights.", false),
             A("spacing", UiAttributeKind.Number, "Space between cells.", false), A("padding", UiAttributeKind.Thickness, "Space inside.", false)], UiChildren.Many),
        new("Scroll", "Scrolls its child vertically.", [A("horizontal", UiAttributeKind.Bool, "Scroll sideways too.", false)], UiChildren.One),
        new("Border", "A box around its child.",
            [A("padding", UiAttributeKind.Thickness, "Space inside.", false), A("radius", UiAttributeKind.Thickness, "Corner radius (one value, or top-left,top-right,bottom-right,bottom-left)."),
             A("background", UiAttributeKind.Color, "Fill: a style name (accent, accent_soft, muted, canvas, outline, ink, white) or #RRGGBB."),
             A("border", UiAttributeKind.Color, "Edge colour."), A("border_width", UiAttributeKind.Number, "Edge width.", false),
             A("shadow", UiAttributeKind.Bool, "A soft shadow under it.", false)], UiChildren.One),
        new("Spacer", "Empty space.", [A("size", UiAttributeKind.Number, "Pixels (default 8).", false)], UiChildren.None),
        new("Divider", "A thin line.", [E("orientation", "horizontal (default) or vertical.", false, "horizontal", "vertical")], UiChildren.None),
        new("Text", "A text.",
            [A("text", UiAttributeKind.Text, "The text: plain, @key or {path}."), A("arg", UiAttributeKind.Text, "Replaces %1% (and {0}) of the text."),
             A("arg2", UiAttributeKind.Text, "Replaces %2% (and {1})."), A("arg3", UiAttributeKind.Text, "Replaces %3% (and {2})."),
             E("style", "title, body (default), muted or caption (a section heading).", true, "title", "body", "muted", "caption"),
             A("wrap", UiAttributeKind.Bool, "Wraps long lines."), A("max_lines", UiAttributeKind.Int, "Lines shown at most (the rest is cut with …)."),
             A("selectable", UiAttributeKind.Bool, "The user can select and copy it.", false), A("color", UiAttributeKind.Color, "Colour."),
             A("size", UiAttributeKind.Number, "Font size."), E("weight", "normal, semibold or bold.", true, "normal", "semibold", "bold"),
             E("text_align", "left, center or right.", true, "left", "center", "right")], UiChildren.None),
        new("Image", "A picture from the web (downloaded and cached by the app with the source's user agent) or a file of the plugin.",
            [A("src", UiAttributeKind.Text, "Address or file inside the plugin."), E("fit", "cover or contain (default).", true, "cover", "contain"),
             A("radius", UiAttributeKind.Thickness, "Corner radius."), A("circle", UiAttributeKind.Bool, "Cut to a circle."),
             A("background", UiAttributeKind.Color, "Shown until the picture is there.")], UiChildren.None),
        new("Icon", "An icon of the app (name) or a line drawing (path, SVG path data in a 16 × 16 box).",
            [A("name", UiAttributeKind.IconName, "Icon name, e.g. ui_settings (a fixed name, no {binding}).", false), A("path", UiAttributeKind.Text, "SVG path data.", false),
             A("size", UiAttributeKind.Number, "Pixels.", false), A("color", UiAttributeKind.Color, "Line colour of a path.")], UiChildren.None),
        new("Button", "A button.",
            [A("text", UiAttributeKind.Text, "Label."), A("arg", UiAttributeKind.Text, "Replaces %1% of the label."), A("icon", UiAttributeKind.IconName, "Icon name (a fixed name, no {binding}).", false),
             E("variant", "secondary (default), primary, link or tab.", true, "primary", "secondary", "link", "tab"),
             A("selected", UiAttributeKind.Bool, "Marked as chosen (tab buttons)."), H("on_click", "Handler when clicked.")], UiChildren.None),
        new("TextBox", "A one-line text field; value is kept in the state as the user types.",
            [A("value", UiAttributeKind.Text, "The text ({path}: written back as the user types)."), A("placeholder", UiAttributeKind.Text, "Grey hint while empty."),
             A("password", UiAttributeKind.Bool, "Hides the text.", false), H("on_submit", "Handler on Enter (value: the text)."),
             H("on_change", "Handler after a change (value: the text; see debounce).")], UiChildren.None),
        new("Select", "A drop-down list.",
            [A("items", UiAttributeKind.Items, "List of {key, label} or texts."), A("value", UiAttributeKind.Text, "The chosen key ({path}: written back)."),
             H("on_select", "Handler when chosen (value: the key).")], UiChildren.None),
        new("Toggle", "A check box.",
            [A("text", UiAttributeKind.Text, "Label."), A("value", UiAttributeKind.Bool, "Ticked ({path}: written back)."), H("on_select", "Handler when changed (value: true / false).")], UiChildren.None),
        new("Tabs", "A row of tab buttons.",
            [A("items", UiAttributeKind.Items, "List of {key, label} or texts."), A("value", UiAttributeKind.Text, "The chosen key ({path}: written back; empty marks none)."),
             H("on_select", "Handler when a tab is clicked (value: its key; also when it was chosen already).")], UiChildren.None),
        new("Badge", "A small label on a coloured background (its text colour follows the background; a very light one gets a hairline).",
            [A("text", UiAttributeKind.Text, "Label."), A("color", UiAttributeKind.Color, "Background."), A("radius", UiAttributeKind.Number, "Corner radius (default 4).", false),
             A("padding", UiAttributeKind.Thickness, "Space inside (default 6,2).", false), A("size", UiAttributeKind.Number, "Font size (default 11).", false)], UiChildren.None),
        new("ColorDot", "A filled circle (e.g. a filament colour).", [A("color", UiAttributeKind.Color, "Colour (#RRGGBB or #RRGGBBAA)."), A("size", UiAttributeKind.Number, "Diameter.", false)], UiChildren.None),
        new("Progress", "A progress bar.", [A("value", UiAttributeKind.Number, "0 to 1."), A("indeterminate", UiAttributeKind.Bool, "Moving bar without a value.")], UiChildren.None),
        new("Repeat", "A small list: its template once per item (not virtualised); wrap=\"true\" flows the items into lines.",
            [A("items", UiAttributeKind.Items, "The list ({path})."), A("template", UiAttributeKind.Text, "A named template (else the <Template> inside).", false),
             E("orientation", "vertical (default) or horizontal.", false, "vertical", "horizontal"), A("wrap", UiAttributeKind.Bool, "Flow into lines.", false),
             A("spacing", UiAttributeKind.Number, "Space between items.", false), H("on_item_click", "Handler when an item is clicked (item: its data).")], UiChildren.Template),
        new("ItemGrid", "A grid of items (cards) that loads more near its end: only the items in view are drawn; hover=\"dock\" lifts the items under the pointer; scale draws every item smaller ({cell.small}, {cell.lifted} and {cell.compact} in the template).",
            [A("items", UiAttributeKind.Items, "The items ({path}; append adds items without redrawing the others)."), A("template", UiAttributeKind.Text, "A named template (else the <Template> inside).", false),
             A("item_width", UiAttributeKind.Number, "Width of an item at scale 1 (default: its template's).", false), A("gap", UiAttributeKind.Number, "Space after each item at scale 1 (default 16).", false),
             A("scale", UiAttributeKind.Number, "1 (default) or e.g. 0.5 for small items."), E("hover", "dock (default) or none.", false, "dock", "none"),
             H("on_item_click", "Handler when an item is clicked (item: its data); ctx.ui.open(..., from_item=True) grows the dialog out of it."),
             H("on_reach_end", "Handler when the list is scrolled to 600 pixels before its end (or does not fill the view).")], UiChildren.Template),
        new("List", "A vertical list whose items can be chosen (the chosen one is marked).",
            [A("items", UiAttributeKind.Items, "The items ({path})."), A("template", UiAttributeKind.Text, "A named template (else the <Template> inside).", false),
             A("value", UiAttributeKind.Text, "The chosen item's id ({path}: written back)."), A("key", UiAttributeKind.Text, "Field of an item holding its id (default id).", false),
             A("spacing", UiAttributeKind.Number, "Space between items (default 6).", false), A("item_padding", UiAttributeKind.Thickness, "Space inside an item (default 10,8).", false),
             A("item_radius", UiAttributeKind.Number, "Corner radius of an item (default 6).", false), H("on_select", "Handler when an item is chosen (value: its id).")], UiChildren.Template),
        new("StatusLine", "The state of a list: loading, empty, end, error (with a Retry button that counts down after a click) or none; the texts come from its attributes.",
            [E("state", "loading, empty, end, error or none.", true, "loading", "empty", "end", "error", "none"),
             A("error", UiAttributeKind.Text, "The failure detail; only its [code] is shown."), A("text", UiAttributeKind.Text, "Shown instead of the state's text when not empty."),
             A("loading_text", UiAttributeKind.Text, "Text while loading."), A("empty_text", UiAttributeKind.Text, "Text of an empty list."), A("end_text", UiAttributeKind.Text, "Text at the end."),
             A("error_text", UiAttributeKind.Text, "Text of an error with a code ({0} is the code)."), A("error_plain", UiAttributeKind.Text, "Text of an error without a code."),
             A("retry_text", UiAttributeKind.Text, "Retry button (default the app's Retry)."), A("countdown_text", UiAttributeKind.Text, "Retry while it rests ({0} seconds)."),
             A("cooldown", UiAttributeKind.Int, "Seconds the Retry button rests after a click (default 5).", false), H("retry", "Handler of the Retry button.")], UiChildren.None),
        new("ImageGallery", "A big picture with thumbnails; a click opens the full-size viewer over the dialog (previous / next, Esc, arrow keys).",
            [A("images", UiAttributeKind.Items, "Thumbnails (addresses)."), A("pictures", UiAttributeKind.Items, "All pictures of the viewer (default: images)."),
             A("current", UiAttributeKind.Text, "The picture shown big ({path}: a thumbnail click writes it back)."), A("thumbnails", UiAttributeKind.Int, "Thumbnails shown at most (default 12).", false),
             A("viewer_tip", UiAttributeKind.Text, "Tooltip of the big picture (default the app's View full size).")], UiChildren.None),
        new("WebView", "A web page: url (the site, with the manifest's link and download rules) or html (a page of the plugin with slicer.post / slicer.on_message).",
            [A("url", UiAttributeKind.Text, "https address; {lang} becomes zh or en.", false), A("html", UiAttributeKind.File, "Page inside the plugin.", false),
             E("profile", "shared (default) or own browser data.", false, "shared", "own"), A("links", UiAttributeKind.File, "JSON file with take / outside / block rules (as plugin.json links).", false),
             H("on_message", "Handler for slicer.post(data) of an html page (value: data).")], UiChildren.None),
        new("WebToolbar", "Back, refresh, open in browser, download progress and cancel of a WebView.", [A("for", UiAttributeKind.Text, "id of the WebView.", false)], UiChildren.None),
        new("Markdown", "A text: plain, or simple Markdown (# headings, - lists, **bold**).", [A("text", UiAttributeKind.Text, "The text.")], UiChildren.None),
        new("Favourite", "The bookmark that saves a model of this source in the app's local favourites (the app handles the click; filled when saved). The favourites page opens a saved model through the Page's on_favourite.",
            [A("item", UiAttributeKind.Text, "The model: {path} to an object with id and optionally title, cover, creator, downloads, likes, url."),
             A("hover", UiAttributeKind.Bool, "Shown only while this is true (e.g. {cell.lifted}) or the model is saved."),
             E("style", "icon (default: a round button) or button (with its text).", false, "icon", "button")], UiChildren.None),
    ];

    private static readonly Dictionary<string, UiElement> ByName = Elements.ToDictionary(e => e.Name, StringComparer.Ordinal);

    internal static UiElement? Find(string name) => ByName.GetValueOrDefault(name);

    internal static UiAttribute? Attribute(UiElement element, string name) =>
        element.Attributes.FirstOrDefault(a => a.Name == name) ?? Common.FirstOrDefault(a => a.Name == name);

    /// <summary>Default run rule of an event: latest for on_change / on_select / on_submit, drop for the rest.</summary>
    internal static string DefaultRun(string handlerAttribute) => handlerAttribute is "on_change" or "on_select" or "on_submit" ? "latest" : "drop";

    /// <summary>The XSD shipped for authors: every control and attribute of the table, values as strings, unknown attributes allowed.</summary>
    internal static string ToXsd()
    {
        var x = new StringBuilder();
        x.Append("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n");
        x.Append("<!-- Layout language of Vela Slicer.NET plugins (D-PLG-002). Generated from UiSchema.cs; do not edit by hand. -->\n");
        x.Append("<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\" targetNamespace=\"").Append(Namespace).Append("\" xmlns=\"").Append(Namespace)
            .Append("\" elementFormDefault=\"qualified\">\n");
        x.Append("  <xs:group name=\"control\">\n    <xs:choice>\n");
        foreach (var e in Elements.Where(e => e.Name is not ("Page" or "Dialog" or "Popup" or "Template" or "Templates"))) x.Append("      <xs:element ref=\"").Append(e.Name).Append("\" />\n");
        x.Append("    </xs:choice>\n  </xs:group>\n");
        foreach (var e in Elements)
        {
            x.Append("  <xs:element name=\"").Append(e.Name).Append("\">\n");
            x.Append("    <xs:annotation><xs:documentation>").Append(Escape(e.Help)).Append("</xs:documentation></xs:annotation>\n");
            x.Append("    <xs:complexType>\n");
            switch (e.Children)
            {
                case UiChildren.Many when e.Name is "Page" or "Dialog" or "Popup" or "Templates":
                    x.Append("      <xs:choice minOccurs=\"0\" maxOccurs=\"unbounded\"><xs:group ref=\"control\" /><xs:element ref=\"Template\" /></xs:choice>\n"); break;
                case UiChildren.Many: x.Append("      <xs:group ref=\"control\" minOccurs=\"0\" maxOccurs=\"unbounded\" />\n"); break;
                case UiChildren.One: x.Append("      <xs:group ref=\"control\" minOccurs=\"0\" maxOccurs=\"1\" />\n"); break;
                case UiChildren.Template: x.Append("      <xs:sequence><xs:element ref=\"Template\" minOccurs=\"0\" maxOccurs=\"1\" /></xs:sequence>\n"); break;
            }
            foreach (var a in e.Attributes.Concat(Common))
            {
                x.Append("      <xs:attribute name=\"").Append(a.Name).Append("\" type=\"xs:string\">");
                x.Append("<xs:annotation><xs:documentation>").Append(Escape(a.Help + (a.Values is { } v ? " Values: " + string.Join(", ", v) + "." : ""))).Append("</xs:documentation></xs:annotation>");
                x.Append("</xs:attribute>\n");
            }
            x.Append("      <xs:anyAttribute processContents=\"skip\" />\n");
            x.Append("    </xs:complexType>\n  </xs:element>\n");
        }
        x.Append("</xs:schema>\n");
        return x.ToString();
    }

    private static string Escape(string text) => text.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal);
}
