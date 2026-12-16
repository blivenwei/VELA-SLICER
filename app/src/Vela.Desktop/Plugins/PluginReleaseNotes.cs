using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace Vela.Desktop.Plugins;

/// <summary>One plugin release's notes: its version, tag, when it was published, the release text (Markdown, as written on GitHub)
/// and its page.</summary>
internal sealed record ReleaseNote(string Version, string Tag, DateTimeOffset? Published, string Body, string Url);

/// <summary>The notes of the releases an update brings (newest first). <see cref="Problem"/>: why the release list could not be read;
/// <see cref="Notes"/> may then still hold the newest release's notes from the plugin list (<see cref="OnlyLatest"/>).</summary>
internal sealed record ReleaseNotesResult(StoreProblem Problem, IReadOnlyList<ReleaseNote> Notes, bool OnlyLatest = false, int Status = 0, DateTimeOffset? RetryAfter = null);

internal enum NoteBlockKind { Heading, Bullet, Paragraph, Code }

/// <summary>A piece of a line: plain, bold or code text, or a link (an absolute http/https address only).</summary>
internal sealed record NoteSpan(string Text, bool Bold = false, bool Code = false, string? Link = null);

/// <summary>A block of the notes: a heading (level 1-6), a list item (indent level 0-3, its marker "•" or "1."), a paragraph or a code line.</summary>
internal sealed record NoteBlock(NoteBlockKind Kind, int Level, IReadOnlyList<NoteSpan> Spans, string Marker = "")
{
    internal string PlainText => string.Concat(Spans.Select(s => s.Text));
}

/// <summary>
/// The release-notes convention of plugin releases (D-PLG-007 10) and a small Markdown reader for them. A release text is English,
/// then a line holding only <c>---</c>, then Chinese (zh_CN; zh_TW reads it too). The part matching the UI language is shown, else
/// English; a text without the line is shown whole. Paragraphs starting with "Install:" / "安装：" / "安裝：" (the install hint older
/// releases carried) are left out. Only headings, list items, bold, code and links are drawn; HTML tags and images are dropped,
/// nothing is run.
/// </summary>
internal static class ReleaseNotesText
{
    /// <summary>Longest release text read (characters); the rest is cut.</summary>
    internal const int MaxBodyChars = 20_000;

    private static readonly Regex Separator = new(@"^\s{0,3}-{3,}\s*$", RegexOptions.CultureInvariant);
    private static readonly Regex Fence = new(@"^\s{0,3}(```|~~~)", RegexOptions.CultureInvariant);
    private static readonly Regex Comment = new("<!--.*?-->", RegexOptions.CultureInvariant | RegexOptions.Singleline);
    private static readonly Regex Tag = new(@"</?[A-Za-z][A-Za-z0-9-]*(\s[^<>]*)?/?>", RegexOptions.CultureInvariant);
    private static readonly Regex Heading = new(@"^\s{0,3}(#{1,6})\s+(.*?)\s*#*\s*$", RegexOptions.CultureInvariant);
    private static readonly Regex Bullet = new(@"^(\s*)([-*+]|\d{1,3}[.)])\s+(.*)$", RegexOptions.CultureInvariant);
    private static readonly Regex Rule = new(@"^\s{0,3}([-*_])(\s*\1){2,}\s*$", RegexOptions.CultureInvariant);
    private static readonly Regex InstallLine = new(@"^(\*\*)?\s*(Install|安装|安裝)\s*(\*\*)?\s*[:：]", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex LinkAt = new(@"\G!?\[([^\]\n]*)\]\(\s*<?([^\s()<>]+)>?(?:\s+""[^""]*"")?\s*\)", RegexOptions.CultureInvariant);
    private static readonly Regex UrlAt = new(@"\G(https?://[^\s<>()]+)", RegexOptions.CultureInvariant);
    private static readonly Regex AngledUrlAt = new(@"\G<(https?://[^\s<>]+)>", RegexOptions.CultureInvariant);

    /// <summary>The part of <paramref name="body"/> for <paramref name="language"/> (zh_CN, zh_TW, en...), install hints left out.</summary>
    internal static string Section(string? body, string? language)
    {
        var text = Normalised(body);
        var lines = text.Split('\n');
        var cut = -1;
        var fenced = false;
        for (var i = 0; i < lines.Length; i++)
        {
            if (Fence.IsMatch(lines[i])) fenced = !fenced;
            else if (!fenced && Separator.IsMatch(lines[i])) { cut = i; break; }
        }
        string part;
        if (cut < 0) part = text;
        else
        {
            var english = string.Join('\n', lines[..cut]);
            var chinese = string.Join('\n', lines[(cut + 1)..]);
            var wantsChinese = language is not null && language.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
            part = wantsChinese && chinese.Trim().Length > 0 ? chinese : english.Trim().Length > 0 ? english : chinese;
        }
        return WithoutInstallHint(part).Trim();
    }

    private static string Normalised(string? body)
    {
        var text = (body ?? "").Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        if (text.Length > MaxBodyChars) text = text[..MaxBodyChars];
        return text.TrimStart('﻿');
    }

    /// <summary>Drops the paragraphs whose first line is an install hint ("Install: …", "安装：…").</summary>
    internal static string WithoutInstallHint(string text)
    {
        var kept = new List<string>();
        var paragraph = new List<string>();
        void Flush()
        {
            if (paragraph.Count > 0 && !InstallLine.IsMatch(paragraph[0].Trim())) { kept.AddRange(paragraph); kept.Add(""); }
            paragraph.Clear();
        }
        foreach (var line in text.Split('\n'))
            if (line.Trim().Length == 0) Flush(); else paragraph.Add(line);
        Flush();
        return string.Join('\n', kept);
    }

    /// <summary>The blocks of a Markdown text (headings, list items, paragraphs, code lines); HTML comments and tags removed.</summary>
    internal static IReadOnlyList<NoteBlock> Parse(string markdown)
    {
        var blocks = new List<NoteBlock>();
        var text = Tag.Replace(Comment.Replace(Normalised(markdown), ""), "");
        var paragraph = new StringBuilder();
        NoteBlockKind? open = null;
        var level = 0;
        var marker = "";
        void Flush()
        {
            if (open is { } kind && paragraph.ToString().Trim() is { Length: > 0 } content) blocks.Add(new(kind, level, Inline(content), marker));
            paragraph.Clear(); open = null; marker = "";
        }
        var fenced = false;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd();
            if (Fence.IsMatch(line)) { Flush(); fenced = !fenced; continue; }
            if (fenced) { if (line.Length > 0) blocks.Add(new(NoteBlockKind.Code, 0, [new NoteSpan(line, Code: true)])); continue; }
            if (line.Trim().Length == 0) { Flush(); continue; }
            if (Heading.Match(line) is { Success: true } h) { Flush(); blocks.Add(new(NoteBlockKind.Heading, h.Groups[1].Length, Inline(h.Groups[2].Value))); continue; }
            if (Rule.IsMatch(line)) { Flush(); continue; }
            if (Bullet.Match(line) is { Success: true } b)
            {
                Flush();
                open = NoteBlockKind.Bullet;
                level = Math.Min(3, b.Groups[1].Value.Replace("\t", "    ", StringComparison.Ordinal).Length / 2);
                marker = char.IsDigit(b.Groups[2].Value[0]) ? b.Groups[2].Value.TrimEnd(')', '.') + "." : "•";
                paragraph.Append(b.Groups[3].Value);
                continue;
            }
            var content = line.TrimStart();
            while (content.StartsWith('>')) content = content[1..].TrimStart();
            if (open is null) { open = NoteBlockKind.Paragraph; level = 0; }
            if (paragraph.Length > 0) paragraph.Append(' ');
            paragraph.Append(content);
        }
        Flush();
        return blocks;
    }

    /// <summary>The spans of one line: **bold** / __bold__, `code`, [text](url), &lt;url&gt; and bare http(s) addresses; images keep
    /// their alt text; a backslash escapes the next character; single * and _ are dropped as emphasis marks only around words.</summary>
    internal static IReadOnlyList<NoteSpan> Inline(string text)
    {
        var spans = new List<NoteSpan>();
        var run = new StringBuilder();
        var bold = false;
        void Add(NoteSpan span) { if (span.Text.Length == 0) return; if (spans.Count > 0 && spans[^1] is { Code: false, Link: null } last && span is { Code: false, Link: null } && last.Bold == span.Bold) spans[^1] = last with { Text = last.Text + span.Text }; else spans.Add(span); }
        void Close() { if (run.Length > 0) { Add(new NoteSpan(run.ToString(), bold)); run.Clear(); } }
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (c == '\\' && i + 1 < text.Length && char.IsPunctuation(text[i + 1]) | char.IsSymbol(text[i + 1])) { run.Append(text[i + 1]); i += 2; continue; }
            if (c == '`')
            {
                var end = text.IndexOf('`', i + 1);
                if (end > i) { Close(); Add(new NoteSpan(text[(i + 1)..end], bold, Code: true)); i = end + 1; continue; }
            }
            if ((c == '*' || c == '_') && i + 1 < text.Length && text[i + 1] == c) { Close(); bold = !bold; i += 2; continue; }
            if (c is '[' or '!' && LinkAt.Match(text, i) is { Success: true } link)
            {
                Close();
                var label = Inline(link.Groups[1].Value).Aggregate("", (s, x) => s + x.Text);
                if (c == '!') Add(new NoteSpan(label, bold));
                else Add(new NoteSpan(label.Length > 0 ? label : link.Groups[2].Value, bold, Link: SafeLink(link.Groups[2].Value)));
                i += link.Length;
                continue;
            }
            if ((c == 'h' || c == '<') && (i == 0 || !char.IsLetterOrDigit(text[i - 1]))
                && (c == '<' ? AngledUrlAt.Match(text, i) : UrlAt.Match(text, i)) is { Success: true } url)
            {
                var address = url.Groups[1].Value;
                // A bare address does not take the sentence's closing punctuation.
                var shown = c == '<' ? address : address.TrimEnd('.', ',', ';', ':', '!', '?', '\'', '"');
                Close();
                Add(new NoteSpan(shown, bold, Link: SafeLink(shown)));
                i += c == '<' ? url.Length : shown.Length;
                continue;
            }
            if ((c == '*' || c == '_') && Emphasis(text, i)) { i++; continue; }
            run.Append(c);
            i++;
        }
        Close();
        return spans;
    }

    /// <summary>A single * or _ that opens or closes emphasis (next to a word on one side, space or edge on the other).</summary>
    private static bool Emphasis(string text, int i)
    {
        var before = i > 0 ? text[i - 1] : ' ';
        var after = i + 1 < text.Length ? text[i + 1] : ' ';
        var opens = (char.IsWhiteSpace(before) || char.IsPunctuation(before)) && !char.IsWhiteSpace(after);
        var closes = !char.IsWhiteSpace(before) && (char.IsWhiteSpace(after) || char.IsPunctuation(after));
        if (text[i] == '_' && char.IsLetterOrDigit(before) && char.IsLetterOrDigit(after)) return false;   // snake_case
        if (!(opens ^ closes)) return false;
        // Only when a partner exists: "a * b" or "2*3" stay as written.
        return opens ? text.IndexOf(text[i], i + 1) > i + 1 : text.LastIndexOf(text[i], i - 1) >= 0;
    }

    /// <summary>An absolute http or https address, else null (the text shows without a link).</summary>
    internal static string? SafeLink(string address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) && string.IsNullOrEmpty(uri.UserInfo)
            ? uri.AbsoluteUri : null;

    /// <summary>One line per block as plain text ("• " before list items), at most <paramref name="lines"/>; "…" when more follow.
    /// Headings and code are left out: the lines say what changed.</summary>
    internal static string Summary(IEnumerable<NoteBlock> blocks, int lines)
    {
        var all = blocks.Where(b => b.Kind is NoteBlockKind.Bullet or NoteBlockKind.Paragraph).Select(b => (b.Kind == NoteBlockKind.Bullet ? new string(' ', b.Level * 2) + b.Marker + " " : "") + b.PlainText).ToList();
        var shown = all.Take(lines).ToList();
        if (all.Count > lines) shown.Add("…");
        return string.Join('\n', shown);
    }

    /// <summary>The release versions an update from <paramref name="installed"/> to <paramref name="latest"/> brings, newest first:
    /// installed &lt; version ≤ latest. An unknown installed version (null or "?") brings the latest release only. Drafts, pre-releases
    /// and tags that are not v&lt;version&gt; are left out; at most <paramref name="max"/>.</summary>
    internal static IReadOnlyList<ReleaseNote> Between(IEnumerable<ReleaseNote> releases, string? installed, string latest, int max = 20)
    {
        var known = installed is not null && PluginStoreVersions.Valid(installed);
        return releases.Where(r => PluginStoreVersions.Valid(r.Version) && PluginManifest.CompareVersions(r.Version, latest) <= 0
                && (known ? PluginManifest.CompareVersions(r.Version, installed!) > 0 : PluginManifest.CompareVersions(r.Version, latest) == 0))
            .GroupBy(r => r.Version, StringComparer.Ordinal).Select(g => g.First())
            .OrderByDescending(r => r, Comparer<ReleaseNote>.Create((a, b) => PluginManifest.CompareVersions(a.Version, b.Version)))
            .Take(max).ToList();
    }
}

internal static class PluginStoreVersions
{
    private static readonly Regex SemVer = new(@"^\d{1,9}\.\d{1,9}\.\d{1,9}(-[0-9A-Za-z.-]+)?(\+[0-9A-Za-z.-]+)?$", RegexOptions.CultureInvariant);
    internal static bool Valid(string? version) => version is not null && SemVer.IsMatch(version);
}

/// <summary>
/// Draws release notes (D-PLG-007 10.4): per release a line "version · date", then its blocks; collapsed, only the first
/// <see cref="CollapsedRows"/> rows show with "Show more". Links are buttons that open the address in the browser.
/// </summary>
internal static class ReleaseNotesView
{
    internal const int CollapsedRows = 10;

    /// <summary>Test seam: opens a link of the notes in the browser (http/https only).</summary>
    internal static Action<string> OpenLink { get; set; } = url =>
    {
        if (ReleaseNotesText.SafeLink(url) is null) return;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        { Vela.Application.Diagnostics.AppLog.Warning("plugins", "open link failed: " + ex.Message); }
    };

    /// <summary>The rows of <paramref name="notes"/> in <paramref name="language"/>; <paramref name="expanded"/> false shows the first
    /// rows and "Show more", which calls <paramref name="toggle"/> ("Show less" when expanded).</summary>
    internal static Control Build(IReadOnlyList<ReleaseNote> notes, string? language, bool expanded, Action toggle, string name)
    {
        var rows = new List<Control>();
        foreach (var note in notes)
        {
            var date = note.Published is { } at ? " · " + at.ToLocalTime().ToString("d", CultureInfo.CurrentCulture) : "";
            rows.Add(new TextBlock { Name = "NotesVersion", Text = note.Version + date, FontWeight = FontWeight.SemiBold, Foreground = ShellStyles.Ink, Margin = new Thickness(0, rows.Count == 0 ? 0 : 6, 0, 0) });
            var blocks = ReleaseNotesText.Parse(ReleaseNotesText.Section(note.Body, language));
            if (blocks.Count == 0) rows.Add(Muted(LocalText.Get("No notes were written for this version.")));
            foreach (var block in blocks) rows.Add(Block(block));
        }
        var panel = new StackPanel { Name = name, Spacing = 3 };
        var shown = expanded ? rows.Count : Math.Min(rows.Count, CollapsedRows);
        foreach (var row in rows.Take(shown)) panel.Children.Add(row);
        if (rows.Count > CollapsedRows)
        {
            var more = new Button { Name = "NotesMore", Content = LocalText.Get(expanded ? "Show less" : "Show more"), Background = Brushes.Transparent, BorderThickness = new Thickness(0),
                Padding = new Thickness(0), Foreground = ShellStyles.AccentText, HorizontalAlignment = HorizontalAlignment.Left, Cursor = new Cursor(StandardCursorType.Hand) };
            more.Classes.Add("tool");
            more.Click += (_, _) => toggle();
            panel.Children.Add(more);
        }
        return panel;
    }

    internal static TextBlock Muted(string text) => new() { Name = "NotesNote", Text = text, Foreground = ShellStyles.MutedInk, FontSize = 12, TextWrapping = TextWrapping.Wrap };

    private static Control Block(NoteBlock block)
    {
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = ShellStyles.DialogText };
        NoteSpan? before = null;
        foreach (var span in block.Spans)
        {
            // Avalonia's text layout first tries the previous run's font for a character the app font lacks: Chinese after a bold
            // run stayed bold. A zero-width space (in the app font) between them makes the next run look up its own font.
            if (before is { Bold: true } && !span.Bold) text.Inlines!.Add(new Run("\u200B"));
            text.Inlines!.Add(Span(span));
            before = span;
        }
        switch (block.Kind)
        {
            case NoteBlockKind.Heading:
                text.FontWeight = FontWeight.SemiBold;
                text.Foreground = ShellStyles.Ink;
                text.Margin = new Thickness(0, 4, 0, 0);
                if (block.Level <= 2) text.FontSize = ShellStyles.SmallFontSize + 1;
                return text;
            case NoteBlockKind.Code:
                text.FontFamily = PluginStyles.Mono;
                text.FontSize = 12;
                return text;
            case NoteBlockKind.Bullet:
                var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 6, Margin = new Thickness(4 + block.Level * 14, 0, 0, 0) };
                grid.Children.Add(new TextBlock { Text = block.Marker, Foreground = ShellStyles.DialogText });
                Grid.SetColumn(text, 1); grid.Children.Add(text);
                return grid;
            default:
                return text;
        }
    }

    private static Inline Span(NoteSpan span)
    {
        if (span.Link is { } url)
        {
            var label = new TextBlock { Text = span.Text, Foreground = ShellStyles.AccentText, TextDecorations = TextDecorations.Underline, FontWeight = span.Bold ? FontWeight.SemiBold : FontWeight.Normal };
            var button = new Button { Name = "NotesLink", Content = label, Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(0),
                Cursor = new Cursor(StandardCursorType.Hand), Tag = url, MinHeight = 0,
                // An inline control sits on the baseline with its bottom edge: lowered by the font's descent to line up with the text.
                Margin = new Thickness(0, 0, 0, -Math.Round(ShellStyles.SmallFontSize * 0.25)) };
            button.Classes.Add("tool");
            ToolTip.SetTip(button, url);
            button.Click += (_, _) => OpenLink(url);
            return new InlineUIContainer(button) { BaselineAlignment = BaselineAlignment.Baseline };
        }
        var run = new Run(span.Text);
        if (span.Bold) run.FontWeight = FontWeight.SemiBold;
        if (span.Code) { run.FontFamily = PluginStyles.Mono; run.Background = ThemePalette.Brush("#F0F1F3", "#2E3238"); }
        return run;
    }
}
