using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Contracts;
namespace Vela.Desktop;

internal sealed partial class MixedFilamentDialog
{
    private readonly SemaphoreSlim previewGate = new(1, 1);
    private readonly Dictionary<string, MixedFilamentRecipe> colorCache = new(StringComparer.Ordinal);
    private readonly Dictionary<(int A, int B), LinearGradientBrush> pairBrushCache = new();
    private CancellationTokenSource? previewDelay;
    private long previewVersion;
    private string? recommendationKey;
    private bool recommendationLoading;
    private sealed record Recommendation(MixedFilamentRecipe Recipe, IBrush Brush);
    private readonly Dictionary<string, Recommendation[]> recommendationCache = new(StringComparer.Ordinal);

    private void QueuePreview(bool immediate = false)
    {
        if (closed || saving || !Window.IsVisible) return;
        var version = ++previewVersion;
        previewDelay?.Cancel(); previewDelay?.Dispose(); previewDelay = new();
        apply.IsEnabled = false;
        recommendationLoading = true;
        MixedFilamentEdit edit;
        try { edit = Collect(); }
        catch (ArgumentException ex)
        {
            ClearPendingPreview(); ShowPendingRecommendations(); recommendationMessage.IsVisible = false; reachPanel.IsVisible = false;
            stripes.Pattern = []; stripes.InvalidateVisual(); legend.Children.Clear();
            triangle.IsVisible = ratioTrack.IsVisible = false; UpdateMixLayout();
            message.Text = ex.Message; return;
        }
        if (colorCache.TryGetValue(PreviewKey(edit), out var cached))
        {
            DisplayResolvedPreview(cached);
            ShowReach(edit);
            if (!TryDisplayRecommendations(cached)) ShowPendingRecommendations();
        }
        else
        {
            ClearPendingPreview();
            reachPanel.IsVisible = false;
            if (edit.TargetColor is null && edit.Recipe is { } schematic) DisplaySchematic(schematic);
            else
            {
                stripes.Pattern = []; stripes.InvalidateVisual(); legend.Children.Clear();
                triangle.IsVisible = ratioTrack.IsVisible = false; UpdateMixLayout();
            }
            ShowPendingRecommendations();
        }
        _ = RefreshPreviewAsync(version, edit, immediate, previewDelay.Token);
    }
    private static string PreviewKey(MixedFilamentEdit edit) => JsonSerializer.Serialize(edit, WorkerProtocol.JsonOptions);
    private void ClearPendingPreview()
    {
        // Never label the previous mode's colour as this mode's result; estimated colours remain native-authoritative, including cache hits.
        blended.Background = Brushes.Transparent; blended.Opacity = 1;
        blended.Child = Text(LocalText.Get("Updating preview…"), 12, Hint);
        gradientEffect.Background = Brushes.Transparent; gradientEffect.Child = Text(LocalText.Get("Updating preview…"), 12, Hint);
        predicted.Text = ""; message.Text = LocalText.Get("Updating preview…");
    }
    private void DisplayResolvedPreview(MixedFilamentRecipe recipe)
    {
        if (mode == 2)
        {
            matched = recipe;
            updating = true; ratioTrack.Minimum = (int)minimum.Value; ratioTrack.Maximum = 100 - (int)minimum.Value; ratioTrack.Value = recipe.MixBPercent;
            if (!string.IsNullOrEmpty(recipe.GradientComponentWeights))
                triangle.SetWeights(recipe.GradientComponentWeights.Split('/').Select(w => int.Parse(w, CultureInfo.InvariantCulture)).ToArray());
            updating = false;
            ratioTrack.IsVisible = string.IsNullOrEmpty(recipe.GradientComponentWeights);
            triangle.IsVisible = !ratioTrack.IsVisible; triangle.MinimumPercent = (int)minimum.Value; UpdateMixLayout();
        }
        else { ratioTrack.Minimum = 0; ratioTrack.Maximum = 100; }
        DisplaySchematic(recipe);
        blended.Child = null; blended.Background = Color.TryParse(recipe.DisplayColor, out var color) ? new SolidColorBrush(color) : Brushes.Transparent;
        blended.Opacity = 1; predicted.Text = LocalText.Get("Estimated color") + ": " + recipe.DisplayColor; message.Text = ""; apply.IsEnabled = true;
        if (pairBrushCache.TryGetValue((recipe.ComponentA, recipe.ComponentB), out var brush))
        { gradientEffect.Child = null; gradientEffect.Background = VerticalBrush(brush, recipe.GradientStart >= recipe.GradientEnd); }
        else { gradientEffect.Background = Brushes.Transparent; gradientEffect.Child = Text(LocalText.Get("Updating preview…"), 12, Hint); }
    }
    private bool Current(long version) => !closed && !saving && version == previewVersion;
    private async Task RefreshPreviewAsync(long version, MixedFilamentEdit edit, bool immediate, CancellationToken ct)
    {
        var shown = false;
        try
        {
            if (!immediate) await Task.Delay(140, ct);
            await previewGate.WaitAsync(ct);
            try
            {
                if (!Current(version)) return;
                var result = await PreviewRecipeAsync(edit);
                if (!Current(version)) return;
                if (!result.IsSuccess || result.Value is null) { ShowFailure(result.ErrorCode, result.Message); return; }
                var recipe = result.Value;
                DisplayResolvedPreview(recipe);
                shown = true;
                ShowReach(edit);
                await RefreshRecommendationsAsync(version, recipe);
                if (!Current(version)) return;
                var brush = await PairBrushAsync(recipe.ComponentA, recipe.ComponentB, version);
                if (!Current(version)) return;
                if (brush is not null)
                {
                    ratioTrack.TrackBrush = brush; ratioTrack.InvalidateVisual();
                    gradientEffect.Child = null; gradientEffect.Background = VerticalBrush(brush, recipe.GradientStart >= recipe.GradientEnd);
                }
            }
            finally { previewGate.Release(); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (ArgumentException ex) { if (Current(version)) ShowFailure(ErrorCode.InvalidArgument, ex.Message); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException or JsonException)
        { if (Current(version)) ShowFailure(ErrorCode.WorkerExited, ex.Message); }
        // Any other failure still ends "Updating preview…": the call is fire-and-forget, so an escaping exception would leave the
        // dialog waiting forever.
        // A recipe already shown stays usable; only the recommendations that failed end their loading.
        catch (Exception ex)
        {
            if (!Current(version)) return;
            if (shown) EndRecommendationLoading("Recommendations are temporarily unavailable. Adjust the selection to retry."); else ShowFailure(ErrorCode.InternalError, ex.Message);
        }
    }
    private async Task<KernelResult<MixedFilamentRecipe>> PreviewRecipeAsync(MixedFilamentEdit edit)
    {
        var key = PreviewKey(edit);
        if (colorCache.TryGetValue(key, out var cached)) return new(ErrorCode.Success, cached);
        var result = await preview(edit);
        if (!result.IsSuccess || result.Value is null) return new(result.ErrorCode, null, result.Message);
        var resolved = original.StableId == 0 ? result.Value.Recipes.LastOrDefault() : result.Value.Recipes.FirstOrDefault(r => r.StableId == original.StableId);
        if (resolved is null) return new(ErrorCode.ProtocolMismatch, null, LocalText.Get("Native preview returned no recipe."));
        if (colorCache.Count >= 256) colorCache.Clear();
        colorCache[key] = resolved;
        RememberReach(edit, result.Value, resolved);
        return new(ErrorCode.Success, resolved);
    }
    private async Task<LinearGradientBrush?> PairBrushAsync(int a, int b, long version)
    {
        if (pairBrushCache.TryGetValue((a, b), out var cached)) return cached;
        var stops = new GradientStops();
        foreach (var percent in new[] { 0, 12, 25, 37, 50, 62, 75, 87, 100 })
        {
            if (!Current(version)) return null;
            var result = await PreviewRecipeAsync(new("upsert", PairRecipe(a, b, percent), original.StableId));
            if (!result.IsSuccess || result.Value is null || !Color.TryParse(result.Value.DisplayColor, out var color)) return null;
            stops.Add(new GradientStop(color, percent / 100.0));
        }
        var brush = new LinearGradientBrush { StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative), GradientStops = stops };
        pairBrushCache[(a, b)] = brush;
        return brush;
    }
    private static LinearGradientBrush VerticalBrush(LinearGradientBrush source, bool aToB)
    {
        var stops = new GradientStops();
        foreach (var stop in source.GradientStops) stops.Add(new GradientStop(stop.Color, stop.Offset));
        return new LinearGradientBrush { StartPoint = new RelativePoint(0, aToB ? 1 : 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, aToB ? 0 : 1, RelativeUnit.Relative), GradientStops = stops };
    }
    private void DisplaySchematic(MixedFilamentRecipe recipe)
    {
        ratioTrack.SourceA = PhysicalColor(recipe.ComponentA);
        ratioTrack.SourceB = PhysicalColor(recipe.ComponentB);
        ratioTrack.TrackBrush = pairBrushCache.GetValueOrDefault((recipe.ComponentA, recipe.ComponentB));
        ratioTrack.InvalidateVisual();
        var ids = new[] { recipe.ComponentA, recipe.ComponentB };
        var shares = new[] { 100 - recipe.MixBPercent, recipe.MixBPercent };
        if (!string.IsNullOrEmpty(recipe.GradientComponentWeights))
        {
            ids = recipe.GradientComponentIds.Where(char.IsDigit).Select(c => c - '0').ToArray();
            shares = recipe.GradientComponentWeights.Split('/').Select(x => int.Parse(x, CultureInfo.InvariantCulture)).ToArray();
            triangle.SetColors(PhysicalColor(ids[0]), PhysicalColor(ids[1]), PhysicalColor(ids[2]));
            triangle.SetWeights(shares);
        }
        if (mode == 1)
        {
            var tokens = Regex.Matches(recipe.ManualPattern, @"\[([1-4])\]|([1-4])").Select(m => int.Parse(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value, CultureInfo.InvariantCulture)).ToArray();
            stripes.Pattern = tokens.Select(n => n - 1).ToArray();
            ids = tokens.Distinct().Order().ToArray(); shares = ids.Select(n => tokens.Length == 0 ? 0 : (int)Math.Round(100.0 * tokens.Count(t => t == n) / tokens.Length)).ToArray();
        }
        else
        {
            var divisor = shares.Aggregate(GreatestCommonDivisor);
            var counts = shares.Select(w => w / divisor).ToArray();
            if (counts.Sum() > 20 && counts.Length == 2) counts = shares.Select(w => w == 0 ? 0 : Math.Max(1, (int)Math.Round(w * .2))).ToArray();
            var total = counts.Sum(); var emitted = new int[counts.Length]; var sequence = new List<int>();
            for (var pos = 0; pos < total; pos++)
            {
                // Upstream distributes three-way stripes by largest deficit. Two-way stripes follow the
                // integer boundary crossings used in draw_strip (including pure A/pure B endpoints).
                var best = counts.Length == 2 ? ((pos + 1) * counts[1] / total > pos * counts[1] / total ? 1 : 0)
                    : Enumerable.Range(0, counts.Length).MaxBy(i => (pos + 1.0) * counts[i] / total - emitted[i]);
                emitted[best]++; sequence.Add(ids[best] - 1);
            }
            stripes.Pattern = sequence.ToArray();
        }
        stripes.Colors = Enumerable.Range(1, 4).Select(PhysicalColor).ToArray(); stripes.InvalidateVisual();
        legend.Children.Clear();
        for (var i = 0; i < ids.Length; i++)
        {
            var item = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            item.Children.Add(ShellStyles.FilamentBadge(PhysicalColor(ids[i]), ids[i].ToString(), 20, 13)); item.Children.Add(Text(shares[i] + "%", 14)); legend.Children.Add(item);
        }
    }
    // Ratio pairs 25/50/75; three-colour equal and 50:25:25; gradient recommendations have both directions (as Lix). Native preview
    // filters incompatible sources.
    private string RecommendationKey(MixedFilamentRecipe recipe) => JsonSerializer.Serialize(
        new { mode, sourceCount, minimum = (int)minimum.Value, target = target.Text, currentRecipe = recipe }, WorkerProtocol.JsonOptions);
    private void ShowPendingRecommendations()
    {
        recommendations.MinHeight = Math.Max(recommendations.MinHeight, recommendations.Bounds.Height);
        recommendations.Children.Clear(); recommendationKey = null;
        recommendationMessage.Text = LocalText.Get("Loading recommendations…"); recommendationMessage.IsVisible = true;
    }
    private bool TryDisplayRecommendations(MixedFilamentRecipe recipe)
    {
        if (mode is 1 or PaletteMode) { recommendationLoading = false; return true; }
        var key = RecommendationKey(recipe);
        if (recommendationKey == key) { recommendationLoading = false; return true; }
        if (!recommendationCache.TryGetValue(key, out var cached)) return false;
        DisplayRecommendations(key, cached); return true;
    }
    private void DisplayRecommendations(string key, IReadOnlyList<Recommendation> cards)
    {
        recommendations.Children.Clear(); recommendations.MinHeight = 0;
        foreach (var card in cards) recommendations.Children.Add(CreateRecommendation(card.Recipe, card.Brush, recommendations.Children.Count == 0));
        recommendationKey = key; recommendationLoading = false;
        recommendationMessage.Text = cards.Count == 0 ? LocalText.Get("No compatible mixed recipes for these filaments.") : "";
        recommendationMessage.IsVisible = cards.Count == 0;
    }
    private async Task RefreshRecommendationsAsync(long version, MixedFilamentRecipe currentRecipe)
    {
        if (TryDisplayRecommendations(currentRecipe)) return;
        var key = RecommendationKey(currentRecipe);
        var nextCards = new List<Recommendation>();
        var candidates = new List<MixedFilamentRecipe> { currentRecipe };
        for (var a = 1; a <= 4; a++) for (var b = a + 1; b <= 4; b++)
        {
            if (mode == 0 && sourceCount == 3) continue;
            foreach (var p in mode is 0 or 2 ? new[] { 25, 50, 75 } : new[] { 50 })
            { if (p >= minimum.Value && p <= 100 - minimum.Value || mode != 2) candidates.Add(PairRecipe(a, b, p, mode)); }
        }
        if (mode == 0 && sourceCount == 3 || mode == 2)
            for (var a = 1; a <= 2; a++) for (var b = a + 1; b <= 3; b++) for (var c = b + 1; c <= 4; c++)
                foreach (var shares in new[] { new[] { 33, 33, 34 }, new[] { 50, 25, 25 }, new[] { 25, 50, 25 }, new[] { 25, 25, 50 } })
                    if (mode != 2 || shares.All(w => w >= minimum.Value)) candidates.Add(PairRecipe(a, b, 50, mode) with { DistributionMode = 0, GradientComponentIds = $"{a}{b}{c}", GradientComponentWeights = string.Join("/", shares) });
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var candidate in candidates)
        {
            if (!Current(version)) return;
            var signature = JsonSerializer.Serialize(candidate with { StableId = 0, DisplayColor = "", VirtualId = 0 }, WorkerProtocol.JsonOptions);
            if (!seen.Add(signature)) continue;
            var result = await PreviewRecipeAsync(new("upsert", candidate, original.StableId));
            if (!Current(version)) return;
            if (!result.IsSuccess)
            {
                // A transient queue/worker failure is not a completed recommendation set.
                if (result.ErrorCode is ErrorCode.Busy or ErrorCode.Cancelled or ErrorCode.WorkerExited)
                { recommendationMessage.Text = LocalText.Get("Recommendations are temporarily unavailable. Adjust the selection to retry."); return; }
                continue;
            }
            if (result.Value is null || !Color.TryParse(result.Value.DisplayColor, out var color)) continue;
            if (mode == 3)
            {
                var horizontal = await PairBrushAsync(candidate.ComponentA, candidate.ComponentB, version);
                if (!Current(version)) return;
                if (horizontal is null) continue;
                nextCards.Add(new(candidate with { GradientStart = .8, GradientEnd = .2 }, VerticalBrush(horizontal, true)));
                nextCards.Add(new(candidate with { ComponentA = candidate.ComponentB, ComponentB = candidate.ComponentA, GradientStart = .8, GradientEnd = .2 }, VerticalBrush(horizontal, false)));
            }
            else nextCards.Add(new(result.Value, new SolidColorBrush(color)));
        }
        // Resolve the whole native set before replacing its visuals. Clearing and adding after each
        // await exposes empty/partial palettes and repeatedly changes the auto-sized window height.
        if (recommendationCache.Count >= 32) recommendationCache.Clear();
        recommendationCache[key] = nextCards.ToArray();
        DisplayRecommendations(key, nextCards);
    }
    private Button CreateRecommendation(MixedFilamentRecipe recipe, IBrush brush, bool selected)
    {
        var chip = new Button { Height = 28, MinWidth = 28, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(3), CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1), BorderBrush = selected ? ThemePalette.Brush("#969BA2") : Edge, Background = ShellStyles.Surface,
            Content = new Border { Background = brush, Height = 20, CornerRadius = new CornerRadius(2) } };
        chip.Classes.Add("mixed-recommendation");
        var summary = recipe.GradientComponentWeights.Length > 0 ? recipe.GradientComponentIds + " · " + recipe.GradientComponentWeights
            : $"{recipe.ComponentA} ({100 - recipe.MixBPercent}%) + {recipe.ComponentB} ({recipe.MixBPercent}%)";
        ToolTip.SetTip(chip, summary); Avalonia.Automation.AutomationProperties.SetName(chip, LocalText.Get("Mixed filament") + " " + summary);
        chip.Click += (_, _) => { if (!recommendationLoading) UseRecommendation(recipe); }; return chip;
    }
    private void UseRecommendation(MixedFilamentRecipe recipe)
    {
        updating = true;
        var ids = recipe.GradientComponentWeights.Length > 0 ? recipe.GradientComponentIds.Where(char.IsDigit).Select(c => c - '0').ToArray() : new[] { recipe.ComponentA, recipe.ComponentB };
        sourceCount = ids.Length;
        for (var i = 0; i < ids.Length; i++) components[i].SelectedIndex = ids[i] - 1;
        if (ids.Length == 3) triangle.SetWeights(recipe.GradientComponentWeights.Split('/').Select(w => int.Parse(w, CultureInfo.InvariantCulture)).ToArray());
        ratioTrack.Value = recipe.MixBPercent;
        if (mode == 3) gradientAToB = recipe.GradientStart >= recipe.GradientEnd;
        if (mode == 2) { matchByTarget = false; matched = recipe; target.Text = recipe.DisplayColor; UpdateTargetColor(); }
        updating = false; SetMode(mode);
    }
    internal const string MinimumTooHighText = "The minimum mix ratio is too high to mix this color from these filaments. Lower it and try again.";
    /// <summary>Official 2.4.1 match panel text when no recipe exists (MixedColorMatchPanel.cpp, e.g. no compatible filament pair).</summary>
    internal const string NoMatchText = "Unable to create a color mix from the current physical filament colors within the selected range.";
    internal const string NoPreviewText = "No preview available.";
    internal const string NoRecommendationsText = "No recommendations until the mix can be previewed.";
    /// <summary>Plain words for the engine's match refusals (its English messages); null for any other failure.</summary>
    internal static string? MatchFailureText(string? engineMessage) =>
        engineMessage is null ? null
        : engineMessage.Contains("below minimum component percentage", StringComparison.Ordinal)
            || engineMessage.Contains("Minimum mixture must be", StringComparison.Ordinal) ? LocalText.Get(MinimumTooHighText)
        : engineMessage.Contains("Native matching found no mixed recipe", StringComparison.Ordinal) ? LocalText.Get(NoMatchText)
        : null;
    /// <summary>A failed preview ends every pending state: the blend and gradient placeholders and the recommendation loading
    /// say there is no result instead of "Updating preview…". A colour already shown stays, dimmed.</summary>
    private void ShowFailure(ErrorCode error, string? text)
    {
        var plain = MatchFailureText(text);
        message.Text = plain ?? error + ": " + EngineText.Message(text); apply.IsEnabled = false;
        if (blended.Child is not null)
        {
            blended.Background = Brushes.Transparent; blended.Opacity = 1; blended.Child = Text(plain ?? LocalText.Get(NoPreviewText), 12, Hint);
            predicted.Text = "";
        }
        else blended.Opacity = .35;
        if (gradientEffect.Child is not null) gradientEffect.Child = Text(LocalText.Get(NoPreviewText), 12, Hint);
        EndRecommendationLoading(NoRecommendationsText);
    }
    private void EndRecommendationLoading(string reason)
    {
        if (recommendationKey is null)
        {
            recommendations.Children.Clear(); recommendations.MinHeight = 0;
            recommendationMessage.Text = LocalText.Get(reason); recommendationMessage.IsVisible = true;
        }
        recommendationLoading = false;
    }
    private async Task SaveAsync()
    {
        if (saving || closed) return;
        saving = true; previewVersion++; previewDelay?.Cancel(); apply.IsEnabled = false;
        var body = (Control)Window.Content!; body.IsEnabled = false;
        try
        {
            await previewGate.WaitAsync();
            try
            {
                var edit = Collect(); var result = await PreviewRecipeAsync(edit);
                if (!result.IsSuccess || result.Value is null) { ShowFailure(result.ErrorCode, result.Message); return; }
                var applied = await commit(edit);
                if (!applied.IsSuccess) { ShowFailure(applied.ErrorCode, applied.Message); return; }
                saving = false; Window.Close();
            }
            finally { previewGate.Release(); }
        }
        catch (ArgumentException ex) { message.Text = ex.Message; }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException) { ShowFailure(ErrorCode.WorkerExited, ex.Message); }
        finally { saving = false; if (!closed) { body.IsEnabled = true; apply.IsEnabled = true; } }
    }
}
