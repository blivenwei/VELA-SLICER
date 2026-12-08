using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Vela.Application;
using Vela.Application.Decals;
using Vela.Contracts;
namespace Vela.Desktop;

// Decal and old text part rows of the object list, and the conversion of old text parts.
public sealed partial class MainWindow
{
    private string? RewriteDecalSceneMessage(string message)
    {
        if (editor.SceneJson is not { } scene) return null;
        int? ByName(string name)
        {
            var k = 0;
            foreach (var obj in scene.GetProperty("objects").EnumerateArray())
            {
                if (obj.TryGetProperty("name", out var n) && n.ValueKind == System.Text.Json.JsonValueKind.String && n.GetString() == name) return k;
                k++;
            }
            return null;
        }
        return DecalTexts.SceneMessage(message, editor.DecalScene, ByName) is { } lines
            ? string.Join("\n", lines.Select(l => string.Format(CultureInfo.InvariantCulture, LocalText.Get(l.Source), l.Arguments)).Distinct()) : null;
    }

    private static string EffectName(string effect) => DecalTexts.EffectName(effect);

    private Control CreateDecalRow(ObjectListRow row, IReadOnlyList<FilamentChoice> filaments)
    {
        var scene = editor.DecalScene;
        var found = scene.Find(row.DecalKey!);
        var decal = found?.Decal; var owner = found?.Object;
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("18,*,Auto"), Height = 30, Margin = new Thickness(18, 0, 4, 0),
            Name = $"DecalRow_{row.ObjectIndex}_{row.DecalKey}", Background = Brushes.Transparent };
        Avalonia.Automation.AutomationProperties.SetAutomationId(grid, grid.Name);
        grid.Children.Add(new TextBlock { Text = "T", FontWeight = FontWeight.Bold, Foreground = ShellStyles.AccentText, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        var first = (decal?.IsSvg == true ? LocalText.Get("Shape decal") : (decal?.Source.Text ?? row.Name)).Split('\n')[0];
        var label = first + " · " + LocalText.Get(EffectName(decal?.MainGroup?.Effect ?? DecalProtocol.Raise));
        var name = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(4, 0), Foreground = ThemePalette.Brush("#505050") };
        // Failed: only the failing decal is red; waiting for confirmation: yellow and read-only.
        string? tip = null;
        if (owner is { Failed: true } && owner.FailedDecal == row.DecalKey)
        { grid.Background = ThemePalette.Brush("#FDECEA"); tip = DecalErrorText(new(ErrorCode.InvalidArgument, owner.Message)); }
        else if (owner is { NeedsConfirmation: true })
        { grid.Background = ThemePalette.Brush("#FFF8E1"); tip = LocalText.Get(DecalTexts.ObjectNeedsConfirmation); }
        else if (decal is not null && decal.Warnings.Any(x => DecalTexts.Shown(x, DebugSettings.Enabled))) tip = DecalWarningText(decal, null);
        if (RetainedForKey(row.DecalKey) is { } kept)
        { grid.Background = ThemePalette.Brush("#FDECEA"); tip = string.Format(CultureInfo.InvariantCulture, LocalText.Get(DecalRetainedRow), kept.Label) + "\n" + kept.Reason; }
        ToolTip.SetTip(name, tip is null ? label : label + "\n" + tip);
        AddAt(grid, name, column: 1);
        var choices = filaments.ToList();
        if (!choices.Any(x => x.Index == row.Selected)) choices.Add(new(row.Selected, Colors.Gray, "不可用"));
        var combo = new ComboBox { Name = $"DecalFilament_{row.ObjectIndex}_{row.DecalKey}", ItemsSource = choices,
            ItemTemplate = new FuncDataTemplate<FilamentChoice>((choice, _) => FilamentChip(choice), true), SelectedItem = choices.First(x => x.Index == row.Selected),
            Width = 118, Height = 26, Padding = new Thickness(4, 0), VerticalAlignment = VerticalAlignment.Center,
            IsEnabled = !busy && !closing && decal is { IsSvg: false } && owner is { NeedsConfirmation: false } && !DecalBlockedInTool(row.DecalKey) };
        // The decal's non-plate group filament goes through decal-edit update (the engine recolours the derived parts in the
        // same commit), not object-config.
        combo.SelectionChanged += (_, _) =>
        {
            if (buildingObjectList || rebuildingSidebar || combo.SelectedItem is not FilamentChoice selected || selected.Index == row.Selected || decal is null || owner is null) return;
            SetDecalFilament(decal, owner, selected.Index);
        };
        AddAt(grid, combo, column: 2);
        grid.PointerPressed += (_, e) =>
        {
            if (IsPreviewMode || e.Source is Visual source && source.FindAncestorOfType<ComboBox>(true) is not null) return;
            if (!e.GetCurrentPoint(null).Properties.IsLeftButtonPressed) return;
            if (decalOpen && decalCloseMode && decalState?.Key != row.DecalKey && !CloseDecalToolFor(() => { editor.SelectObjects([row.ObjectIndex]); OpenDecalTool(row.DecalKey); })) return;
            editor.SelectObjects([row.ObjectIndex]);
            OpenDecalTool(row.DecalKey);
        };
        return new Border { Child = grid, BorderBrush = ThemePalette.Brush("#EEEEEE"), BorderThickness = new Thickness(0, 1, 0, 0) };
    }

    /// <summary>The open tool edits this decal and its commit waits for the read-back: nothing else may change it.</summary>
    private bool DecalBlockedInTool(string? key) => decalOpen && DecalEditBlocked && key is not null && decalState?.Key == key;

    private void SetDecalFilament(DecalInfo decal, DecalObjectInfo owner, int filament)
    {
        // The same guard as the panel's handlers; the row's box goes back to the state's filament.
        if (decalOpen && decalState?.Key == decal.Key && !DecalEditable()) { status.Text = LocalText.Get(DecalClose.WaitForReadBack); RefreshSidebar(); return; }
        if (decalOpen && decalState?.Key == decal.Key) { decalState.SetFilament(filament); FillDecalPanel(); if (decalCloseMode) ReportDecalChange(); else SubmitDecal(); return; }
        // Another decal's change while the tool is open: the open one closes and generates first; this change runs only once that
        // succeeded (the row shows the stored filament again meanwhile).
        if (decalOpen && decalCloseMode && !CloseDecalToolFor(() => SetDecalFilament(decal, owner, filament))) { RefreshSidebar(); return; }
        var font = DecalFonts.ForDecal(decal.Source.FontFile, decal.Source.FontSha256, InstalledTextFonts());
        var state = DecalEditState.Load(decal, owner.Object, font.Match == DecalFontMatch.Missing ? null : font.Font?.Path);
        state.SetFilament(filament);
        var queue = new DecalSubmitQueue(state, editor.SendDecalEditAsync, () => editor.Document.Revision);
        queue.Completed += (_, outcome) => Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
        {
            queue.ResultApplied();
            if (outcome.Result.IsSuccess && !outcome.NotSent) await PrepareSceneRefreshAsync();
            busy = false;
            if (closing) return;
            if (!outcome.Result.IsSuccess) status.Text = DecalErrorText(outcome.Result);
            RefreshScene();
        });
        if (!queue.Submit(state.Assemble())) return;
        busy = true; UpdateAvailability();
    }

    private Control CreateTextPartRow(ObjectListRow row)
    {
        var part = row.TextPart!;
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("18,*,Auto"), Height = 30, Margin = new Thickness(18, 0, 4, 0),
            Name = $"ObjectRow_{row.ObjectIndex}_{row.VolumeIndex}", Background = Brushes.Transparent };
        Avalonia.Automation.AutomationProperties.SetAutomationId(grid, grid.Name);
        MarkRow(grid, RowSelected(editor.Selection, grid.Name));
        grid.PointerPressed += (_, e) => ObjectRowPressed(row, e);
        grid.Children.Add(new Border { Width = 6, Height = 6, CornerRadius = new CornerRadius(3), Background = ThemePalette.Brush("#B0B0B0"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        var label = string.Format(CultureInfo.InvariantCulture, LocalText.Get("Text: {0}"), (part.Text ?? row.Name).Split('\n')[0]);
        var name = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(4, 0), Foreground = ThemePalette.Brush("#505050") };
        ToolTip.SetTip(name, label);
        AddAt(grid, name, column: 1);
        var convert = TextButton("Convert to decal", () => ModelEditOperation = ConvertTextPartAsync(row.ObjectIndex, part));
        convert.Name = $"DecalConvert_{row.ObjectIndex}_{row.VolumeIndex}";
        convert.IsEnabled = !busy && !closing && editor.DecalToolServed(editor.Document.Snapshot().ProjectAuthority is not null);
        AddAt(grid, convert, column: 2);
        return new Border { Child = grid, BorderBrush = ThemePalette.Brush("#EEEEEE"), BorderThickness = new Thickness(0, 1, 0, 0) };
    }

    internal Func<DecalTextPart, Task<DecalFontChoice?>>? ConvertFontChooser { get; set; }

    /// <summary>The manual font choice: the installed fonts in a dialog. The engine's glyph check refuses a font that differs from
    /// the original, so a manual choice cannot silently change the text.</summary>
    private async Task<DecalFontChoice?> ChooseConvertFontAsync(DecalTextPart part)
    {
        var (dialog, chosen) = CreateConvertFontDialog(part, DecalFonts.PerFile(InstalledTextFonts()));
        await ShowWorkspaceDialogAsync(dialog);
        return chosen();
    }

    internal (Window Dialog, Func<DecalFontChoice?> Chosen) CreateConvertFontDialog(DecalTextPart part, IReadOnlyList<DecalFontChoice> fonts)
    {
        DecalFontChoice? result = null;
        var dialog = new Window { Title = LocalText.Get(DecalTexts.Tool), Width = 460, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = ShellStyles.SourceFont };
        var content = new StackPanel { Margin = new Thickness(20), Spacing = 12 };
        var missing = part.Font is { } d ? DecalFonts.DisplayName(d) : "?";
        content.Children.Add(new TextBlock { Text = string.Format(CultureInfo.InvariantCulture, LocalText.Get(DecalTexts.ConvertFontNotFound), missing), TextWrapping = TextWrapping.Wrap });
        var list = new ComboBox { Name = "DecalConvertFont", ItemsSource = fonts, HorizontalAlignment = HorizontalAlignment.Stretch, MaxDropDownHeight = 320, MinHeight = 28 };
        content.Children.Add(list);
        var buttons = ShellStyles.DialogButtonRow(8);
        var ok = TextButton("OK", () => { result = list.SelectedItem as DecalFontChoice; dialog.Close(); return Task.CompletedTask; });
        ok.Name = "DecalConvertFontOk"; ok.IsDefault = true; ok.IsEnabled = false;
        list.SelectionChanged += (_, _) => ok.IsEnabled = list.SelectedItem is DecalFontChoice;
        var cancel = TextButton("Cancel", () => { dialog.Close(); return Task.CompletedTask; }); cancel.IsCancel = true;
        buttons.Children.Add(ok); buttons.Children.Add(cancel);
        content.Children.Add(buttons); dialog.Content = content;
        return (dialog, () => result);
    }
    internal Func<string, Task<bool>>? ConvertConfirm { get; set; }

    internal async Task ConvertTextPartAsync(int objectIndex, DecalTextPart listed)
    {
        CancelDeferredDecalOpen();
        // The open tool always closes the usual way first: one place decides whether it may close now (red entries, a read-back in
        // progress, unsent edits or a request in flight) and keeps or drops this conversion as the switch; the conversion runs once
        // the tool has closed. Its later reload would otherwise drop whatever the panel still holds.
        if (decalOpen && !CloseDecalToolFor(() => ModelEditOperation = ConvertTextPartAsync(objectIndex, listed))) return;
        if (busy || closing) return;
        busy = true; UpdateAvailability();
        try
        {
            var first = await editor.InspectDecalPartsAsync(objectIndex, listed.Part, null);
            if (!first.IsSuccess || first.Value!.FirstOrDefault(p => p.Part == listed.Part) is not { } part) { status.Text = DecalErrorText(new(first.ErrorCode, first.Message)); return; }
            if (!part.Convertible) { status.Text = ConvertReasonText(part.Reason); return; }
            var font = part.Font is { } descriptor ? DecalFonts.ForTextPart(descriptor, InstalledTextFonts()) : null;
            if (font is null)
            {
                var missing = part.Font is { } d ? DecalFonts.DisplayName(d) : "?";
                status.Text = string.Format(CultureInfo.InvariantCulture, LocalText.Get(DecalTexts.ConvertFontNotFound), missing);
                // The user may choose a font by hand; the engine's glyph check refuses a different font.
                font = await (ConvertFontChooser ?? ChooseConvertFontAsync)(part);
                if (font is null) return;
            }
            var second = await editor.InspectDecalPartsAsync(objectIndex, listed.Part, font.Path);
            if (!second.IsSuccess || second.Value!.FirstOrDefault(p => p.Part == listed.Part) is not { Compare: { } compare } compared)
            { status.Text = DecalErrorText(new(second.ErrorCode, second.Message)); return; }
            if (compare.Result != "ok") { status.Text = ConvertReasonText(compare.Result); return; }
            var message = ConvertConfirmText(compared, compare);
            var accepted = ConvertConfirm is { } confirm ? await confirm(message) : await ConfirmConvertDialog(message);
            if (!accepted) return;
            var outcome = await SceneWorkAsync(null, () => editor.ConvertTextPartAsync(objectIndex, listed.Part, font.Path), o => o.Result.IsSuccess);
            if (!outcome.Result.IsSuccess) { status.Text = DecalErrorText(outcome.Result); return; }
            if (closing) return;
            busy = false;
            RefreshScene();
            if (outcome.Unresolved) ShowConvertReadBackPending();
            if (outcome.Decal is { } made)
            {
                editor.SelectObjects([objectIndex]);
                OpenDecalTool(made.Key);
            }
        }
        finally { busy = false; if (!closing) UpdateAvailability(); }
    }

    /// <summary>A reason or compare result in plain words; derive-failed carries the engine reason.</summary>
    internal static string ConvertReasonText(string? code)
    {
        if (code is null) return LocalText.Get(DecalTexts.Prefix);
        if (code.StartsWith("derive-failed", StringComparison.Ordinal))
        {
            var reason = code.Length > "derive-failed".Length ? code["derive-failed".Length..].TrimStart(':', ' ') : "";
            var detail = DecalTexts.Message(reason) is { } plain ? LocalText.Get(plain) : LocalText.Get(reason);
            return string.Format(CultureInfo.InvariantCulture, LocalText.Get(DecalTexts.Reason("derive-failed")!), detail);
        }
        return DecalTexts.Reason(code) is { } source ? LocalText.Get(source) : LocalText.Get(DecalTexts.Prefix) + code;
    }

    internal static string ConvertConfirmText(DecalTextPart part, DecalCompare compare)
    {
        static string N(double? v) => v is { } x ? Math.Round(x, 2).ToString("0.##", CultureInfo.InvariantCulture) : "?";
        static (string, string, string) Size(double[]? b) => b is { Length: 6 } ? (N(b[3] - b[0]), N(b[4] - b[1]), N(b[5] - b[2])) : ("?", "?", "?");
        var (w1, d1, h1) = Size(compare.OldBounds); var (w2, d2, h2) = Size(compare.NewBounds);
        var lines = new List<string>
        {
            LocalText.Get(DecalTexts.ConvertTitle),
            LocalText.Get(DecalTexts.ConvertOrca),
            string.Format(CultureInfo.InvariantCulture, LocalText.Get(DecalTexts.ConvertNumbers), N(compare.OldVolume), N(compare.NewVolume), w1, d1, h1, w2, d2, h2),
        };
        if (part.Warnings.Contains("paint-dropped")) lines.Add(LocalText.Get(DecalTexts.ConvertPaintDropped));
        if (part.Warnings.Contains("text-host")) lines.Add(LocalText.Get(DecalTexts.ConvertTextHost));
        return string.Join("\n", lines);
    }

    private async Task<bool> ConfirmConvertDialog(string message)
    {
        var accepted = false;
        var dialog = new Window { Title = LocalText.Get(DecalTexts.Tool), Width = 480, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = ShellStyles.SourceFont };
        var content = new StackPanel { Margin = new Thickness(20), Spacing = 16 };
        content.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
        var buttons = ShellStyles.DialogButtonRow(8);
        var ok = TextButton("Convert text", () => { accepted = true; dialog.Close(); return Task.CompletedTask; }); ok.IsDefault = true; ok.Name = "DecalConvertConfirm";
        var cancel = TextButton("Cancel", () => { dialog.Close(); return Task.CompletedTask; }); cancel.IsCancel = true;
        buttons.Children.Add(ok); buttons.Children.Add(cancel);
        content.Children.Add(buttons); dialog.Content = content;
        await ShowWorkspaceDialogAsync(dialog);
        return accepted;
    }
}
