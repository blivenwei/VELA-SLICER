using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Vela.Desktop.PluginUi;

internal sealed class UiNode
{
    internal UiNode(UiElement element, string file, int line, IReadOnlyDictionary<string, string> attributes, List<UiNode> children)
    {
        Element = element; File = file; Line = line; Attributes = attributes; Children = children;
    }

    internal UiElement Element { get; }
    internal string Name => Element.Name;
    internal string File { get; }
    internal int Line { get; }
    internal IReadOnlyDictionary<string, string> Attributes { get; }
    internal List<UiNode> Children { get; }

    internal string? this[string name] => Attributes.GetValueOrDefault(name);

    internal IEnumerable<UiNode> Descendants() => Children.SelectMany(c => c.Descendants().Prepend(c));
}

/// <summary>A layout check message; errors stop the layout, warnings only go to the log.</summary>
internal sealed record UiProblem(bool Error, string File, int Line, string Text)
{
    public override string ToString() => File + ":" + Line + ": " + (Error ? "error: " : "warning: ") + Text;
}

/// <summary>
/// A layout file: read with line numbers and checked against <see cref="UiSchema"/>. Unknown controls, misplaced children, bad
/// values and bad bindings are errors; an unknown attribute is only a warning. Reuse: named <c>&lt;Template name&gt;</c>s,
/// <c>&lt;Use template&gt;</c> and <c>&lt;Include src&gt;</c> (resolved here; problems keep the file and line they come from).
/// </summary>
internal sealed class UiDocument
{
    internal delegate (string? Text, string Shown) IncludeReader(string src, string fromFile);

    private UiDocument(string file, UiNode? root, IReadOnlyList<UiProblem> problems, IReadOnlyDictionary<string, UiNode> templates)
    {
        File = file; Root = root; Problems = problems; Templates = templates;
    }

    internal string File { get; }
    internal UiNode? Root { get; }
    internal IReadOnlyList<UiProblem> Problems { get; }
    internal IReadOnlyDictionary<string, UiNode> Templates { get; }
    internal bool Ok => Root is not null;

    private static readonly Regex Number = new(@"^-?\d+(\.\d+)?$", RegexOptions.CultureInvariant);
    private static readonly Regex Integer = new(@"^-?\d+$", RegexOptions.CultureInvariant);
    private static readonly Regex Thickness = new(@"^-?\d+(\.\d+)?(\s*,\s*-?\d+(\.\d+)?){0,3}$", RegexOptions.CultureInvariant);
    private static readonly Regex IconName = new(@"^[A-Za-z0-9_]{1,80}$", RegexOptions.CultureInvariant);
    private static readonly Regex Length = new(@"^(\d+(\.\d+)?|Auto|auto|\d*(\.\d+)?\*)$", RegexOptions.CultureInvariant);
    private static readonly Regex Handler = new(@"^[A-Za-z][A-Za-z0-9_]{0,80}$", RegexOptions.CultureInvariant);
    private static readonly Regex HexColor = new(@"^#([0-9A-Fa-f]{6}|[0-9A-Fa-f]{8})$", RegexOptions.CultureInvariant);
    internal static readonly string[] ColorNames = ["accent", "muted", "canvas", "outline", "ink", "white", "transparent", "error", "warning", "accent_soft", "surface"];
    private const int MaxIncludeDepth = 8;

    internal static UiDocument Load(string path, string shownName, string? root = null)
    {
        var folder = Path.GetDirectoryName(path) ?? "";
        root ??= folder;
        (string? Text, string Shown) Read(string src, string fromFile)
        {
            if (!Plugins.PluginManifest.SafeRelative(src)) return (null, src);
            var fromFolder = Path.GetDirectoryName(Path.Combine(root!, fromFile)) ?? root!;
            foreach (var candidate in new[] { Path.Combine(fromFolder, src), Path.Combine(root!, src) })
            {
                try { if (System.IO.File.Exists(candidate) && new FileInfo(candidate).Length <= 2 * 1024 * 1024) return (System.IO.File.ReadAllText(candidate), Path.GetRelativePath(root!, candidate).Replace('\\', '/')); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (null, src); }
            }
            return (null, src);
        }
        try
        {
            if (!System.IO.File.Exists(path)) return new(shownName, null, [new(true, shownName, 0, "the layout file does not exist.")], new Dictionary<string, UiNode>());
            if (new FileInfo(path).Length > 2 * 1024 * 1024) return new(shownName, null, [new(true, shownName, 0, "the layout file is larger than 2 MB.")], new Dictionary<string, UiNode>());
            var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
            return Parse(System.IO.File.ReadAllText(path), shownName, Read, relative);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(shownName, null, [new(true, shownName, 0, ex.Message)], new Dictionary<string, UiNode>()); }
    }

    internal static UiDocument Parse(string text, string file, IncludeReader? includes = null, string? relative = null)
    {
        var problems = new List<UiProblem>();
        var templates = new Dictionary<string, UiNode>(StringComparer.Ordinal);
        var root = ReadFile(text, file, problems);
        if (root is null) return new(file, null, problems, templates);
        if (root.Name is not ("Page" or "Dialog" or "Popup" or "Templates"))
            problems.Add(new(true, file, root.Line, "the root must be <Page>, <Dialog> or <Popup>, not <" + root.Name + ">."));
        Resolve(root, relative ?? file, includes, problems, templates, depth: 0, [relative ?? file]);
        foreach (var node in root.Descendants().Concat(templates.Values.SelectMany(t => t.Descendants())))
        {
            var name = node.Name == "Use" ? node["template"] : node.Element.Children == UiChildren.Template ? node["template"] : null;
            if (name is not null && !templates.ContainsKey(name)) problems.Add(new(true, node.File, node.Line, "no template named \"" + name + "\"."));
            if (node.Element.Children == UiChildren.Template && node["template"] is null && node.Children.Count == 0)
                problems.Add(new(true, node.File, node.Line, "<" + node.Name + "> needs a <Template> inside or template=\"name\"."));
        }
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in root.Descendants().Prepend(root))
            if (node["id"] is { } id && !ids.Add(id)) problems.Add(new(true, node.File, node.Line, "id \"" + id + "\" is used twice."));
        foreach (var bar in root.Descendants().Where(n => n.Name == "WebToolbar"))
            if (bar["for"] is not { } target || root.Descendants().All(n => n.Name != "WebView" || n["id"] != target))
                problems.Add(new(true, bar.File, bar.Line, "WebToolbar for=\"" + bar["for"] + "\" names no WebView."));
        return new(file, problems.Any(p => p.Error) ? null : root, problems, templates);
    }

    private static UiNode? ReadFile(string text, string file, List<UiProblem> problems)
    {
        XDocument xml;
        try
        {
            using var reader = XmlReader.Create(new StringReader(text), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 4_000_000 });
            xml = XDocument.Load(reader, LoadOptions.SetLineInfo);
        }
        catch (XmlException ex) { problems.Add(new(true, file, ex.LineNumber, ex.Message)); return null; }
        if (xml.Root is not { } rootElement) { problems.Add(new(true, file, 0, "the layout is empty.")); return null; }
        return Read(rootElement, null, file, problems);
    }

    /// <summary>Includes replaced by what they hold, named templates taken out into the table (recursively, at most 8 deep).</summary>
    private static void Resolve(UiNode node, string relative, IncludeReader? includes, List<UiProblem> problems, Dictionary<string, UiNode> templates, int depth, HashSet<string> chain)
    {
        for (var i = 0; i < node.Children.Count; i++)
        {
            var child = node.Children[i];
            if (child.Name == "Template" && child["name"] is { } name && node.Name is "Page" or "Dialog" or "Popup" or "Templates")
            {
                if (!templates.TryAdd(name, child)) problems.Add(new(true, child.File, child.Line, "template \"" + name + "\" is defined twice."));
                Resolve(child, relative, includes, problems, templates, depth, chain);
                node.Children.RemoveAt(i--);
                continue;
            }
            if (child.Name == "Include")
            {
                node.Children.RemoveAt(i);
                var src = child["src"] ?? "";
                if (includes is null) { problems.Add(new(true, child.File, child.Line, "<Include> is not available here.")); i--; continue; }
                if (depth >= MaxIncludeDepth) { problems.Add(new(true, child.File, child.Line, "includes are nested more than " + MaxIncludeDepth + " deep.")); i--; continue; }
                var (text, shown) = includes(src, relative);
                if (text is null) { problems.Add(new(true, child.File, child.Line, "<Include src=\"" + src + "\">: the file does not exist.")); i--; continue; }
                if (!chain.Add(shown)) { problems.Add(new(true, child.File, child.Line, "<Include src=\"" + src + "\"> includes itself.")); i--; continue; }
                var included = ReadFile(text, shown, problems);
                if (included is null) { chain.Remove(shown); i--; continue; }
                Resolve(included, shown, includes, problems, templates, depth + 1, chain);
                chain.Remove(shown);
                if (included.Name is "Page" or "Dialog" or "Popup") { problems.Add(new(true, shown, included.Line, "an included file cannot be a <" + included.Name + ">.")); i--; continue; }
                if (included.Name == "Templates") { i--; continue; }
                node.Children.Insert(i, included);
                continue;
            }
            Resolve(child, relative, includes, problems, templates, depth, chain);
        }
        if (node.Element.Children == UiChildren.One && node.Children.Count > 1)
            problems.Add(new(true, node.Children[1].File, node.Children[1].Line, "<" + node.Name + "> takes one child; put several into a <Stack>."));
    }

    private static int LineOf(XObject o) => o is IXmlLineInfo info && info.HasLineInfo() ? info.LineNumber : 0;

    private static UiNode? Read(XElement x, UiNode? parent, string file, List<UiProblem> problems)
    {
        var line = LineOf(x);
        if (x.Name.NamespaceName.Length > 0 && x.Name.NamespaceName != UiSchema.Namespace)
        {
            problems.Add(new(true, file, line, "<" + x.Name.LocalName + "> is in the unknown namespace " + x.Name.NamespaceName + "."));
            return null;
        }
        if (UiSchema.Find(x.Name.LocalName) is not { } element)
        {
            problems.Add(new(true, file, line, "unknown control <" + x.Name.LocalName + ">."));
            return null;
        }
        var attributes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var a in x.Attributes())
        {
            if (a.IsNamespaceDeclaration || a.Name.NamespaceName.Length > 0) continue;
            var name = a.Name.LocalName;
            if (UiSchema.Attribute(element, name) is not { } spec)
            {
                problems.Add(new(false, file, LineOf(a), "<" + element.Name + "> has no attribute " + name + " (ignored)."));
                continue;
            }
            if (Check(spec, a.Value) is { } wrong) problems.Add(new(true, file, LineOf(a), "<" + element.Name + " " + name + "=\"" + a.Value + "\">: " + wrong));
            // Sizes the root controls do not take from the common attributes (never silently ignored).
            else if (name is "width" or "height" && element.Name == "Dialog" && a.Value.StartsWith('{'))
                problems.Add(new(true, file, LineOf(a), "<Dialog " + name + "=\"" + a.Value + "\">: the dialog's size is a number, not a {binding}."));
            else if (name is "width" or "height" && element.Name is "Page" or "Popup" or "Use")
                problems.Add(new(false, file, LineOf(a), "<" + element.Name + "> has no " + name + " (ignored)."));
            attributes[name] = a.Value;
        }
        foreach (var required in element.Name switch { "Use" => new[] { "template" }, "Include" => ["src"], _ => [] })
            if (!attributes.ContainsKey(required)) problems.Add(new(true, file, line, "<" + element.Name + "> needs " + required + "=\"...\"."));
        if (x.Nodes().OfType<XText>().Any(t => !string.IsNullOrWhiteSpace(t.Value)))
            problems.Add(new(true, file, line, "<" + element.Name + "> takes no text inside; use text=\"...\"."));
        var childElements = x.Elements().ToArray();
        var children = new List<UiNode>();
        var rootLike = element.Name is "Page" or "Dialog" or "Popup" or "Templates";
        switch (element.Children)
        {
            case UiChildren.None when childElements.Length > 0:
                problems.Add(new(true, file, LineOf(childElements[0]), "<" + element.Name + "> takes no children."));
                break;
            case UiChildren.Template when childElements.Any(c => c.Name.LocalName != "Template") || childElements.Length > 1:
                problems.Add(new(true, file, LineOf(childElements[0]), "<" + element.Name + "> takes only one <Template>."));
                break;
        }
        foreach (var c in childElements)
        {
            var childName = c.Name.LocalName;
            if (childName is "Page" or "Dialog" or "Popup" or "Templates") { problems.Add(new(true, file, LineOf(c), "<" + childName + "> must be the root.")); continue; }
            if (childName == "Template" && element.Children != UiChildren.Template && !rootLike)
            { problems.Add(new(true, file, LineOf(c), "<Template> belongs into an <ItemGrid>, <List> or <Repeat>, or named beside the root's control.")); continue; }
            if (childName == "Template" && rootLike && c.Attribute("name") is null)
            { problems.Add(new(true, file, LineOf(c), "a <Template> beside the root's control needs a name.")); continue; }
            if (element.Name == "Templates" && childName is not ("Template" or "Include"))
            { problems.Add(new(true, file, LineOf(c), "<Templates> holds only named <Template>s.")); continue; }
            if (Read(c, null, file, problems) is { } node) children.Add(node);
        }
        return new UiNode(element, file, line, attributes, children);
    }

    internal static string? Check(UiAttribute spec, string value)
    {
        var binding = value.StartsWith('{') && value.EndsWith('}');
        if (binding)
        {
            if (!spec.Bindable) return "this attribute takes no {binding}.";
            return UiBinding.TryParse(value, out _, out var why) ? null : why;
        }
        if (value.StartsWith('@') && spec.Kind is UiAttributeKind.Text && spec.Bindable) return value.Length > 1 ? null : "@ needs a key.";
        switch (spec.Kind)
        {
            case UiAttributeKind.Bool: return value is "true" or "false" ? null : "use true or false.";
            case UiAttributeKind.Number: return Number.IsMatch(value.Trim()) ? null : "use a number.";
            case UiAttributeKind.Int: return Integer.IsMatch(value.Trim()) ? null : "use a whole number.";
            case UiAttributeKind.Thickness when spec.Name == "radius":
                return Thickness.IsMatch(value.Trim()) && value.Split(',').Length is 1 or 4 ? null : "use 1 or 4 numbers (8 / 8,8,0,0).";
            case UiAttributeKind.Thickness: return Thickness.IsMatch(value.Trim()) && value.Split(',').Length is 1 or 2 or 4 ? null : "use 1, 2 or 4 numbers (8 / 16,8 / 16,8,16,0).";
            case UiAttributeKind.IconName: return IconName.IsMatch(value) ? null : "use the name of an app icon (letters, digits and _), e.g. ui_settings.";
            case UiAttributeKind.Enum or UiAttributeKind.Run: return spec.Values!.Contains(value, StringComparer.Ordinal) ? null : "use " + string.Join(", ", spec.Values!) + ".";
            case UiAttributeKind.Handler: return Handler.IsMatch(value) ? null : "a handler is a function name (letters, digits and _).";
            case UiAttributeKind.Lengths: return value.Split(',').All(p => Length.IsMatch(p.Trim())) ? null : "use sizes such as 200,1,* or Auto,*.";
            case UiAttributeKind.Color: return HexColor.IsMatch(value) || ColorNames.Contains(value, StringComparer.Ordinal) ? null : "use #RRGGBB or " + string.Join(", ", ColorNames) + ".";
            case UiAttributeKind.File: return Plugins.PluginManifest.SafeRelative(value) ? null : "use a file inside the plugin.";
            case UiAttributeKind.Items: return "use a {path} to a list.";
            default: return null;
        }
    }

    internal static double ParseNumber(string text) => double.Parse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture);
}
