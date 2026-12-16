using System.Text.Json;
using System.Text.RegularExpressions;
using Vela.Contracts;

namespace Vela.Desktop.Plugins;

/// <summary>A rule of a web source's link handling: <see cref="Event"/> is navigation, scheme, new_window, message or empty (every
/// event); <see cref="Match"/> a .NET regular expression with a 50 ms timeout.</summary>
internal sealed record LinkRule(string Event, string Match)
{
    internal static readonly string[] Events = ["navigation", "scheme", "new_window", "message"];
    internal static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(50);
    private Regex? regex;

    internal Regex? Regex => regex ??= TryCompile(Match);

    internal static Regex? TryCompile(string pattern)
    {
        try { return new Regex(pattern, RegexOptions.CultureInvariant, Timeout); }
        catch (ArgumentException) { return null; }
    }

    /// <summary>True when the rule takes this event. A match that runs past the timeout counts as no match.</summary>
    internal bool Matches(string kind, string text)
    {
        if (Event.Length > 0 && Event != kind) return false;
        if (Regex is not { } r) return false;
        try { return r.IsMatch(text); }
        catch (RegexMatchTimeoutException) { return false; }
    }
}

/// <summary>The "links" of a web source: the standard slicer links (rules from the slicer package), the plugin's own take / outside /
/// block rules, and an optional script injected before every page.</summary>
internal sealed record LinkSpec(bool Standard, IReadOnlyList<LinkRule> Take, IReadOnlyList<LinkRule> Outside, IReadOnlyList<LinkRule> Block, string? Script)
{
    internal static readonly LinkSpec None = new(false, [], [], [], null);

    /// <summary>On the UI thread: "take" (the standard rules first when <see cref="Standard"/>), then "outside", then "block"; null
    /// when none matches.</summary>
    internal string? Decide(IReadOnlyList<LinkRule> standardRules, string kind, string text)
    {
        if ((Standard ? standardRules : []).Concat(Take).Any(r => r.Matches(kind, text))) return "take";
        if (Outside.Any(r => r.Matches(kind, text))) return "outside";
        if (Block.Any(r => r.Matches(kind, text))) return "block";
        return null;
    }
}

/// <summary>A home page source (component <c>home-source@1</c>): its layout is <c>template:web</c> (<see cref="WebSourceView"/>),
/// <c>template:library</c> or an XML file of the plugin. <see cref="UserAgent"/> is sent by its HTTP client (empty: the app's).</summary>
internal sealed record HomeSourceSpec(string Id, string Title, string Subtitle, string Layout, string Url, IReadOnlyList<string> Domains, string Profile, LinkSpec Links,
    string UserAgent = "")
{
    internal const string WebLayout = "template:web";
    internal const string LibraryLayout = "template:library";
    internal const string LibraryDetailLayout = "template:library-detail";
    internal static readonly string[] Templates = [WebLayout, LibraryLayout];

    internal static readonly IEqualityComparer<HomeSourceSpec> SameLayout = EqualityComparer<HomeSourceSpec>.Create(
        (a, b) => a is not null && b is not null && a.Id == b.Id && a.Layout == b.Layout && a.Title == b.Title && a.Subtitle == b.Subtitle && a.Url == b.Url
            && a.Profile == b.Profile && a.UserAgent == b.UserAgent && a.Domains.SequenceEqual(b.Domains),
        s => HashCode.Combine(s.Id, s.Layout));

    internal bool UsesLayoutEngine => Layout != WebLayout;

    internal string StartUrl(string language) => Url.Replace("{lang}", language, StringComparison.Ordinal);

    internal bool InDomains(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttps) return false;
        foreach (var domain in Domains)
        {
            var bare = domain.StartsWith("*.", StringComparison.Ordinal) ? domain[2..] : domain;
            if (uri.Host.Equals(bare, StringComparison.OrdinalIgnoreCase)) return true;
            if (domain.StartsWith("*.", StringComparison.Ordinal) && uri.Host.EndsWith("." + bare, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}

/// <summary>A printer agent component (<c>printer-agent@1</c>): the agent id the app registers, its name and description, the device
/// page section title, the capabilities and the credential prompt's texts. Texts may be @keys of the plugin's strings.</summary>
internal sealed record PrinterAgentSpec(string Id, string Name, string Description, string Section, IReadOnlyList<string> Capabilities,
    string CredentialLabel, string CredentialHint, string CredentialNote);

/// <summary>The popup of a viewport button: a panel over the 3D view drawn from a <c>&lt;Popup&gt;</c> layout.</summary>
internal sealed record ViewportPopupSpec(string Title, string Layout, double Width, double Height, double MinWidth, double MinHeight, bool Resizable, bool Draggable, bool Remember);

/// <summary>A button in the 3D view's lower left row (component <c>viewport-button@1</c>): a monochrome SVG icon, the pages it shows
/// on, its order and an optional popup; without one a click calls on_click of the class registered with <c>@viewport_button</c>.</summary>
internal sealed record ViewportButtonSpec(string Id, string Icon, string Tooltip, IReadOnlyList<string> Pages, int Order, string Shortcut, ViewportPopupSpec? Popup);

internal sealed record PluginManifest(string Id, string Name, string Version, int Api, string Author, string License, string Description,
    string? Entry, string? Icon, IReadOnlyList<string> Dependencies, IReadOnlyDictionary<string, string> Strings, IReadOnlyList<string> Network,
    IReadOnlyList<HomeSourceSpec> HomeSources, IReadOnlyList<PrinterAgentSpec>? PrinterAgentList = null, IReadOnlyList<ViewportButtonSpec>? ViewportButtonList = null,
    IReadOnlyList<string>? Platforms = null)
{
    /// <summary>"platforms" (D-PLG-007 9): the release platforms the plugin runs on (<see cref="PluginRuntime.KnownPlatforms"/>; other
    /// names are kept for later apps); null when plugin.json has none, which means everywhere (pure Python).</summary>
    internal bool RunsOn(string? platform) => Platforms is null || (platform is not null && Platforms.Contains(platform, StringComparer.Ordinal));

    internal const string FileName = "plugin.json";
    /// <summary>Plugin interface major version of this app; the previous major is accepted too, there is none before 1.</summary>
    internal const int CurrentApi = 1, OldestApi = 1;
    internal const string HomeSourceType = "home-source@1", PrinterAgentType = "printer-agent@1", ViewportButtonType = "viewport-button@1";
    internal static readonly string[] ComponentTypes = [HomeSourceType, PrinterAgentType, ViewportButtonType];
    internal IReadOnlyList<ViewportButtonSpec> ViewportButtons => ViewportButtonList ?? [];
    internal IReadOnlyList<PrinterAgentSpec> PrinterAgents => PrinterAgentList ?? [];
    private const string RequirementName = "[A-Za-z0-9](?:[A-Za-z0-9._-]*[A-Za-z0-9])?";
    private const string RequirementVersion = @"(?:===|==|!=|<=|>=|~=|<|>)\s*[A-Za-z0-9.*+!_-]+";
    private const string MarkerValue = @"(?:python_version|python_full_version|os_name|sys_platform|platform_release|platform_system|platform_version|platform_machine|platform_python_implementation|implementation_name|implementation_version|extra|'[A-Za-z0-9._ *+!-]*'|""[A-Za-z0-9._ *+!-]*"")";
    private const string MarkerCompare = @"\(*\s*" + MarkerValue + @"\s*(?:===|==|!=|<=|>=|~=|<|>|not\s+in|in)\s*" + MarkerValue + @"\s*\)*";
    private static readonly Regex RequirementPattern = new(
        "^" + RequirementName + @"(?:\s*\[\s*" + RequirementName + @"(?:\s*,\s*" + RequirementName + @")*\s*\])?"
        + @"(?:\s*\(?\s*" + RequirementVersion + @"(?:\s*,\s*" + RequirementVersion + @")*\s*\)?)?"
        + @"(?:\s*;\s*" + MarkerCompare + @"(?:\s+(?:and|or)\s+" + MarkerCompare + @")*)?\s*\z", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));

    private static readonly Regex ArchiveName = new(@"\.(whl|zip|egg|tar|tgz|tbz|tlz|txz|gz|bz2|lz|lzma|xz|zst)$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    internal static bool IsPlainRequirement(string requirement)
    {
        if (requirement.Length is 0 or > 200 || requirement.StartsWith('-') || requirement.Any(char.IsControl)) return false;
        var name = requirement.Split([' ', '[', '(', ';', '<', '>', '=', '!', '~'], 2)[0];
        if (ArchiveName.IsMatch(name)) return false;
        try { return RequirementPattern.IsMatch(requirement); }
        catch (RegexMatchTimeoutException) { return false; }
    }

    private static readonly Regex IdPattern = new("^[a-z0-9](?:[a-z0-9._-]{0,62}[a-z0-9])?$", RegexOptions.CultureInvariant);
    private static readonly Regex VersionPattern = new(@"^(0|[1-9]\d{0,8})\.(0|[1-9]\d{0,8})\.(0|[1-9]\d{0,8})(?:-([0-9A-Za-z.-]{1,40}))?(?:\+[0-9A-Za-z.-]{1,40})?$", RegexOptions.CultureInvariant);
    private static readonly Regex HostPattern = new(@"^(\*\.)?[a-z0-9]([a-z0-9-]*[a-z0-9])?(\.[a-z0-9]([a-z0-9-]*[a-z0-9])?)+$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex PlatformPattern = new("^[a-z0-9]+(?:-[a-z0-9]+){1,3}$", RegexOptions.CultureInvariant);

    internal static bool ValidId(string? id) => id is not null && IdPattern.IsMatch(id) && !id.Contains("..", StringComparison.Ordinal);

    /// <summary>Reads and checks a manifest. <paramref name="directory"/> (when given) is where the files it names must exist.</summary>
    internal static KernelResult<PluginManifest> Parse(string json, string? directory)
    {
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
            return Read(document.RootElement, directory);
        }
        catch (JsonException ex) { return Fail("plugin.json is not valid JSON: " + ex.Message); }
    }

    internal static KernelResult<PluginManifest> Load(string directory)
    {
        var path = Path.Combine(directory, FileName);
        try
        {
            if (!File.Exists(path)) return Fail("plugin.json is missing.");
            if (new FileInfo(path).Length > 1024 * 1024) return Fail("plugin.json is larger than 1 MB.");
            return Parse(File.ReadAllText(path), directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, null, ex.Message); }
    }

    private static KernelResult<PluginManifest> Fail(string message) => new(ErrorCode.ConfigurationInvalid, null, message);

    private static KernelResult<PluginManifest> Read(JsonElement root, string? directory)
    {
        if (root.ValueKind != JsonValueKind.Object) return Fail("plugin.json must be an object.");
        string? Text(JsonElement owner, string name) => owner.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        bool Wrong(JsonElement owner, string name, JsonValueKind kind) => owner.TryGetProperty(name, out var v) && v.ValueKind != kind && v.ValueKind != JsonValueKind.Null;

        var id = Text(root, "id");
        if (!ValidId(id)) return Fail("id must use only a-z, 0-9, '.', '_' and '-' (1-64 characters, starting and ending with a letter or digit).");
        var name = Text(root, "name");
        if (string.IsNullOrWhiteSpace(name) || name.Length > 100) return Fail("name is required (at most 100 characters).");
        var version = Text(root, "version");
        if (version is null || !VersionPattern.IsMatch(version)) return Fail("version must be a semantic version such as 1.0.0.");
        if (!root.TryGetProperty("api", out var apiValue) || apiValue.ValueKind != JsonValueKind.Number || !apiValue.TryGetInt32(out var api))
            return Fail("api is required (a whole number).");
        if (api is < OldestApi or > CurrentApi) return new(ErrorCode.Unsupported, null, "api " + api + " is not supported by this app (supported: " + OldestApi + "-" + CurrentApi + ").");
        foreach (var field in new[] { "author", "license", "description", "entry", "icon" })
            if (Wrong(root, field, JsonValueKind.String)) return Fail(field + " must be a string.");
        var entry = Text(root, "entry");
        if (entry is { Length: 0 }) entry = null;
        if (entry is not null)
        {
            if (!SafeRelative(entry) || !entry.EndsWith(".py", StringComparison.OrdinalIgnoreCase)) return Fail("entry must be a .py file inside the plugin.");
            var stem = entry[..^3].Replace('\\', '/');
            if (!stem.Split('/').All(part => Regex.IsMatch(part, "^[A-Za-z_][A-Za-z0-9_]*$"))) return Fail("entry must be an importable module name (letters, digits and '_').");
            if (directory is not null && !File.Exists(Path.Combine(directory, entry))) return Fail("entry " + entry + " does not exist.");
        }
        var icon = Text(root, "icon");
        if (icon is { Length: 0 }) icon = null;
        if (icon is not null && !SafeRelative(icon)) return Fail("icon must be a file inside the plugin.");

        if (Wrong(root, "dependencies", JsonValueKind.Array)) return Fail("dependencies must be an array.");
        var dependencies = new List<string>();
        if (root.TryGetProperty("dependencies", out var deps) && deps.ValueKind == JsonValueKind.Array)
            foreach (var d in deps.EnumerateArray())
            {
                if (d.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(d.GetString())) return Fail("dependencies must be strings.");
                var requirement = d.GetString()!.Trim();
                if (!IsPlainRequirement(requirement))
                    return Fail("dependency \"" + requirement + "\" is not a plain requirement (a package name with optional [extras], versions such as >=1.2 and a ; marker; options, URLs and paths are not allowed).");
                dependencies.Add(requirement);
            }

        if (Wrong(root, "platforms", JsonValueKind.Array)) return Fail("platforms must be an array.");
        List<string>? platforms = null;
        if (root.TryGetProperty("platforms", out var plats) && plats.ValueKind == JsonValueKind.Array)
        {
            platforms = [];
            foreach (var p in plats.EnumerateArray())
            {
                if (p.ValueKind != JsonValueKind.String || p.GetString() is not { } platform || !PlatformPattern.IsMatch(platform))
                    return Fail("platforms must be names such as \"win-x64\" or \"macos-arm64\".");
                if (!platforms.Contains(platform, StringComparer.Ordinal)) platforms.Add(platform);
            }
            if (platforms.Count == 0) return Fail("platforms must name at least one platform (leave it out for a plugin that runs everywhere).");
        }

        if (Wrong(root, "strings", JsonValueKind.Object)) return Fail("strings must be an object.");
        var strings = new Dictionary<string, string>(StringComparer.Ordinal);
        if (root.TryGetProperty("strings", out var s) && s.ValueKind == JsonValueKind.Object)
            foreach (var p in s.EnumerateObject())
            {
                if (p.Value.ValueKind != JsonValueKind.String || !SafeRelative(p.Value.GetString()!)) return Fail("strings." + p.Name + " must be a file inside the plugin.");
                strings[p.Name] = p.Value.GetString()!;
            }

        var network = new List<string>();
        if (Wrong(root, "declares", JsonValueKind.Object)) return Fail("declares must be an object.");
        if (root.TryGetProperty("declares", out var declares) && declares.ValueKind == JsonValueKind.Object && declares.TryGetProperty("network", out var net))
        {
            if (net.ValueKind != JsonValueKind.Array) return Fail("declares.network must be an array.");
            foreach (var n in net.EnumerateArray())
            {
                if (n.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(n.GetString())) return Fail("declares.network must be strings.");
                network.Add(n.GetString()!);
            }
        }

        if (!root.TryGetProperty("components", out var components) || components.ValueKind != JsonValueKind.Array || components.GetArrayLength() == 0)
            return Fail("components must list at least one component.");
        var sources = new List<HomeSourceSpec>();
        var agents = new List<PrinterAgentSpec>();
        var buttons = new List<ViewportButtonSpec>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var component in components.EnumerateArray())
        {
            if (component.ValueKind != JsonValueKind.Object) return Fail("every component must be an object.");
            var type = Text(component, "type");
            if (string.IsNullOrWhiteSpace(type)) return Fail("every component needs a type.");
            if (!type.Contains('@', StringComparison.Ordinal)) type += "@1";
            if (!ComponentTypes.Contains(type, StringComparer.Ordinal)) return new(ErrorCode.Unsupported, null, "component type " + type + " is not known to this app.");
            var componentId = Text(component, "id") ?? id!;
            if (!ValidId(componentId)) return Fail("component id " + componentId + " must use only a-z, 0-9, '.', '_' and '-'.");
            if (!ids.Add(componentId)) return Fail("component id " + componentId + " is used twice.");
            if (type == PrinterAgentType)
            {
                var (agent, why) = ReadPrinterAgent(component, componentId);
                if (agent is null) return why ?? Fail("component " + componentId + " is not valid.");
                agents.Add(agent);
                continue;
            }
            if (type == ViewportButtonType)
            {
                var (button, why) = ReadViewportButton(component, componentId, directory);
                if (button is null) return why ?? Fail("component " + componentId + " is not valid.");
                buttons.Add(button);
                continue;
            }
            var (source, problem) = ReadHomeSource(component, componentId, directory);
            if (source is null) return problem ?? Fail("component " + componentId + " is not valid.");
            sources.Add(source);
        }

        return new(ErrorCode.Success, new PluginManifest(id!, name!.Trim(), version, api, Text(root, "author") ?? "", Text(root, "license") ?? "",
            Text(root, "description") ?? "", entry, icon, dependencies, strings, network, sources, agents, buttons, platforms));
    }

    /// <summary>A printer-agent component: {"type": "printer-agent", "id", "name", "description", "section", "capabilities": [...],
    /// "credential": {"label", "hint", "note"}}. The registry refuses a taken id when the plugin loads.</summary>
    private static (PrinterAgentSpec?, KernelResult<PluginManifest>?) ReadPrinterAgent(JsonElement c, string id)
    {
        static string? Text(JsonElement owner, string name) => owner.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        (PrinterAgentSpec?, KernelResult<PluginManifest>?) Bad(string message, ErrorCode code = ErrorCode.ConfigurationInvalid) =>
            (null, new(code, null, "component " + id + ": " + message));
        var known = Vela.Application.Device.Agents.PluginAgentCapabilityNames.Known;
        var name = Text(c, "name");
        if (string.IsNullOrWhiteSpace(name) || name.Length > 100) return Bad("name is required (at most 100 characters).");
        var section = Text(c, "section");
        if (section is { Length: > 100 }) return Bad("section must be at most 100 characters.");
        if (!c.TryGetProperty("capabilities", out var caps) || caps.ValueKind != JsonValueKind.Array || caps.GetArrayLength() == 0)
            return Bad("capabilities must list at least one of " + string.Join(", ", known.Keys) + ".");
        var capabilities = new List<string>();
        foreach (var item in caps.EnumerateArray())
        {
            var cap = item.ValueKind == JsonValueKind.String ? item.GetString() ?? "" : "";
            if (!known.ContainsKey(cap)) return Bad("capability " + (cap.Length > 0 ? cap : item.ToString()) + " is not supported by this app version.", ErrorCode.Unsupported);
            if (!capabilities.Contains(cap, StringComparer.Ordinal)) capabilities.Add(cap);
        }
        var credential = c.TryGetProperty("credential", out var cred) && cred.ValueKind == JsonValueKind.Object ? cred : default;
        string CredentialText(string field) => credential.ValueKind == JsonValueKind.Object ? Text(credential, field) ?? "" : "";
        return (new PrinterAgentSpec(id, name.Trim(), Text(c, "description") ?? "", string.IsNullOrWhiteSpace(section) ? name.Trim() : section.Trim(), capabilities,
            CredentialText("label"), CredentialText("hint"), CredentialText("note")), null);
    }

    /// <summary>A viewport-button component: {"type": "viewport-button@1", "id", "icon", "tooltip", "pages", "order", "shortcut",
    /// "popup": {...}}.</summary>
    private static (ViewportButtonSpec?, KernelResult<PluginManifest>?) ReadViewportButton(JsonElement c, string id, string? directory)
    {
        static string? Text(JsonElement owner, string name) => owner.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        static double? Number(JsonElement owner, string name) => owner.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
        static bool Flag(JsonElement owner, string name, bool fallback) =>
            owner.TryGetProperty(name, out var v) ? v.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => fallback } : fallback;
        (ViewportButtonSpec?, KernelResult<PluginManifest>?) Bad(string message) => (null, new(ErrorCode.ConfigurationInvalid, null, "component " + id + ": " + message));
        var icon = Text(c, "icon");
        if (icon is null || !SafeRelative(icon) || !icon.EndsWith(".svg", StringComparison.OrdinalIgnoreCase)) return Bad("icon must be an .svg file inside the plugin.");
        if (directory is not null && !File.Exists(Path.Combine(directory, icon))) return Bad("icon " + icon + " does not exist.");
        var tooltip = Text(c, "tooltip") ?? "";
        if (tooltip.Length > 100) return Bad("tooltip must be at most 100 characters.");
        var pages = new List<string>();
        if (c.TryGetProperty("pages", out var p) && p.ValueKind != JsonValueKind.Null)
        {
            if (p.ValueKind != JsonValueKind.Array) return Bad("pages must be an array of prepare / preview.");
            foreach (var item in p.EnumerateArray())
            {
                var page = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
                if (page is not ("prepare" or "preview")) return Bad("pages may only hold prepare and preview.");
                if (!pages.Contains(page)) pages.Add(page);
            }
        }
        if (pages.Count == 0) pages.AddRange(["prepare", "preview"]);
        var order = c.TryGetProperty("order", out var o) && o.ValueKind == JsonValueKind.Number && o.TryGetInt32(out var n) ? n : 100;
        var shortcut = Text(c, "shortcut") ?? "";
        ViewportPopupSpec? popup = null;
        if (c.TryGetProperty("popup", out var pop) && pop.ValueKind != JsonValueKind.Null)
        {
            if (pop.ValueKind != JsonValueKind.Object) return Bad("popup must be an object.");
            var layout = Text(pop, "layout");
            if (layout is null || !SafeRelative(layout) || !layout.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) return Bad("popup.layout must be an .xml file inside the plugin.");
            if (directory is not null && !File.Exists(Path.Combine(directory, layout))) return Bad("popup.layout " + layout + " does not exist.");
            double width = Number(pop, "width") ?? 420, height = Number(pop, "height") ?? 620;
            double minWidth = Number(pop, "min_width") ?? Math.Min(width, 340), minHeight = Number(pop, "min_height") ?? Math.Min(height, 400);
            if (width is < 120 or > 4000 || height is < 120 or > 4000 || minWidth < 120 || minHeight < 120 || minWidth > width || minHeight > height)
                return Bad("popup sizes must be 120-4000 and min_width / min_height at most width / height.");
            popup = new ViewportPopupSpec(Text(pop, "title") ?? tooltip, layout.Replace('\\', '/'), width, height, minWidth, minHeight,
                Flag(pop, "resizable", true), Flag(pop, "draggable", true), Flag(pop, "remember", true));
        }
        return (new ViewportButtonSpec(id, icon.Replace('\\', '/'), tooltip, pages, order, shortcut, popup), null);
    }

    private static (HomeSourceSpec?, KernelResult<PluginManifest>?) ReadHomeSource(JsonElement c, string id, string? directory)
    {
        KernelResult<PluginManifest>? problem = null;
        var spec = Read();
        return (spec, problem);
        HomeSourceSpec? Read()
        {
        string? Text(string name) => c.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        HomeSourceSpec? Bad(string message, ErrorCode code = ErrorCode.ConfigurationInvalid) { problem = new(code, null, "component " + id + ": " + message); return null; }

        var title = Text("title");
        if (string.IsNullOrWhiteSpace(title)) return Bad("title is required.");
        var layout = Text("layout");
        if (string.IsNullOrWhiteSpace(layout)) return Bad("layout is required (template:web, template:library or a ui/*.xml file).");
        if (layout.StartsWith("template:", StringComparison.Ordinal))
        {
            if (!HomeSourceSpec.Templates.Contains(layout, StringComparer.Ordinal)) return Bad("layout " + layout + " is not a template of this app version (template:web, template:library).", ErrorCode.Unsupported);
        }
        else
        {
            if (!SafeRelative(layout) || !layout.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) return Bad("layout must be template:web, template:library or an .xml file inside the plugin.");
            if (directory is not null && !File.Exists(Path.Combine(directory, layout))) return Bad("layout " + layout + " does not exist.");
            layout = layout.Replace('\\', '/');
        }
        var url = Text("url");
        var start = (Uri?)null;
        if ((url is not null || layout == HomeSourceSpec.WebLayout)
            && (url is null || !Uri.TryCreate(url.Replace("{lang}", "en", StringComparison.Ordinal), UriKind.Absolute, out start) || start.Scheme != Uri.UriSchemeHttps))
            return Bad("url must be an https address.");
        var userAgent = Text("user_agent") ?? "";
        if (userAgent.Length > 200 || userAgent.Any(ch => ch < 0x20 || ch > 0x7E)) return Bad("user_agent must be printable ASCII (at most 200 characters).");
        var domains = new List<string>();
        if (c.TryGetProperty("domains", out var d))
        {
            if (d.ValueKind != JsonValueKind.Array) return Bad("domains must be an array.");
            foreach (var item in d.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || !HostPattern.IsMatch(item.GetString()!)) return Bad("domains must be host names such as example.com or *.example.com.");
                domains.Add(item.GetString()!.ToLowerInvariant());
            }
        }
        var profile = Text("profile") ?? "shared";
        if (profile is not ("shared" or "own")) return Bad("profile must be shared or own.");
        var links = LinkSpec.None;
        if (c.TryGetProperty("links", out var l) && l.ValueKind != JsonValueKind.Null)
        {
            var (read, why) = ReadLinks(l, directory);
            if (read is null) return Bad(why ?? "links are not valid.");
            links = read;
        }
        return new HomeSourceSpec(id, title, Text("subtitle") ?? "", layout, url ?? "", domains, profile, links, userAgent.Trim());
        }
    }

    internal static (LinkSpec? Links, string? Problem) ReadLinks(JsonElement l, string? directory)
    {
        if (l.ValueKind == JsonValueKind.String)
            return l.GetString() == "standard" ? (LinkSpec.None with { Standard = true }, null) : (null, "links must be \"standard\" or an object.");
        if (l.ValueKind != JsonValueKind.Object) return (null, "links must be \"standard\" or an object.");
        string? problem = null;
        List<LinkRule>? Rules(string name)
        {
            var list = new List<LinkRule>();
            if (!l.TryGetProperty(name, out var array) || array.ValueKind == JsonValueKind.Null) return list;
            if (array.ValueKind != JsonValueKind.Array) { problem = "links." + name + " must be an array."; return null; }
            foreach (var r in array.EnumerateArray())
            {
                if (r.ValueKind != JsonValueKind.Object) { problem = "links." + name + " must hold objects."; return null; }
                var ev = r.TryGetProperty("event", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString()! : "";
                if (ev.Length > 0 && !LinkRule.Events.Contains(ev)) { problem = "links." + name + ": unknown event " + ev + "."; return null; }
                var match = r.TryGetProperty("match", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString()! : null;
                if (string.IsNullOrEmpty(match) || LinkRule.TryCompile(match) is null) { problem = "links." + name + ": match must be a valid regular expression."; return null; }
                list.Add(new LinkRule(ev, match));
            }
            return list;
        }
        var take = Rules("take"); if (take is null) return (null, problem);
        var outside = Rules("outside"); if (outside is null) return (null, problem);
        var block = Rules("block"); if (block is null) return (null, problem);
        var standard = l.TryGetProperty("standard", out var st) && st.ValueKind == JsonValueKind.True;
        var script = l.TryGetProperty("script", out var sc) && sc.ValueKind == JsonValueKind.String ? sc.GetString() : null;
        if (script is not null)
        {
            if (!SafeRelative(script) || !script.EndsWith(".js", StringComparison.OrdinalIgnoreCase)) return (null, "links.script must be a .js file inside the plugin.");
            if (directory is not null && !File.Exists(Path.Combine(directory, script))) return (null, "links.script " + script + " does not exist.");
        }
        return (new LinkSpec(standard, take, outside, block, script), null);
    }

    internal static KernelResult<LinkSpec> ReadLinksFile(string path, string directory)
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 256 * 1024) return new(ErrorCode.ConfigurationInvalid, null, "the links file is missing or larger than 256 KB.");
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var (links, problem) = ReadLinks(document.RootElement, directory);
            return links is null ? new(ErrorCode.ConfigurationInvalid, null, problem) : new(ErrorCode.Success, links);
        }
        catch (JsonException ex) { return new(ErrorCode.ConfigurationInvalid, null, ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, null, ex.Message); }
    }

    internal static bool SafeRelative(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 260 || Path.IsPathRooted(path) || path.Contains(':', StringComparison.Ordinal)) return false;
        var parts = path.Replace('\\', '/').Split('/');
        return parts.All(p => p.Length > 0 && p != "." && p != ".." && p.Trim().Length == p.Length && !p.EndsWith('.') && p.IndexOfAny(Path.GetInvalidFileNameChars()) < 0);
    }

    internal static int CompareVersions(string a, string b)
    {
        static (long[] Core, string? Pre) Split(string v)
        {
            var plus = v.IndexOf('+'); if (plus >= 0) v = v[..plus];
            var dash = v.IndexOf('-');
            var core = (dash >= 0 ? v[..dash] : v).Split('.').Select(x => long.TryParse(x, out var n) ? n : 0).ToArray();
            return (core, dash >= 0 ? v[(dash + 1)..] : null);
        }
        var (ca, pa) = Split(a); var (cb, pb) = Split(b);
        for (var i = 0; i < 3; i++) { var c = ca.ElementAtOrDefault(i).CompareTo(cb.ElementAtOrDefault(i)); if (c != 0) return c; }
        if (pa is null || pb is null) return pa is null ? (pb is null ? 0 : 1) : -1;
        var xa = pa.Split('.'); var xb = pb.Split('.');
        for (var i = 0; i < Math.Min(xa.Length, xb.Length); i++)
        {
            var na = long.TryParse(xa[i], out var ia); var nb = long.TryParse(xb[i], out var ib);
            var c = na && nb ? ia.CompareTo(ib) : na ? -1 : nb ? 1 : string.CompareOrdinal(xa[i], xb[i]);
            if (c != 0) return Math.Sign(c);
        }
        return xa.Length.CompareTo(xb.Length);
    }
}
