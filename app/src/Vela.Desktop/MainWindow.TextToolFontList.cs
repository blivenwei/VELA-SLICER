using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Vela.Application.TextTool;
namespace Vela.Desktop;

// The text tool's font list as Bambu Studio 2.9.2.62 draws it (GLGizmoText.cpp draw_font_list 3242–3381 with ImGuiWrapper.cpp
// bbl_combo_with_filter 690–800, draw_font_preview 4393–4466): a closed field with the family's name; open, a search box with the search
// icon on the right (a clear icon while something is typed), under it one row per family with its name on the left and a preview of the
// panel's text in that font on the right, the current family highlighted and scrolled into view, 7.75 rows high. Families are read off
// the UI thread; previews are drawn off it for the rows that are shown and cached (D-TXT-002 §3.1).
public sealed partial class MainWindow
{
    private static Task<(IReadOnlyList<TextFontFamily> Faces, IReadOnlyList<TextFontFamily> Families)>? textFamiliesTask;
    private Button? textFontButton;
    private TextBlock? textFontLabel;
    private Popup? textFontPopup;
    private TextBox? textFontSearch;
    private ListBox? textFontList;
    private const double TextFontRowHeight = 32;
    /// <summary>The panel's text box: it draws its text in the chosen family.</summary>
    private TextBox? textTextBox;

    /// <summary>All faces and the families of the installed fonts, read once on the thread pool.</summary>
    private static Task<(IReadOnlyList<TextFontFamily> Faces, IReadOnlyList<TextFontFamily> Families)> TextFamilies()
    {
        return textFamiliesTask ??= Task.Run(() =>
        {
            IReadOnlyList<TextFontFamily> faces = TextFontFamilies.ReadAll(InstalledTextFonts().Select(f => f.Path).Distinct(StringComparer.OrdinalIgnoreCase));
            return (faces, TextFontFamilies.Build(faces));
        });
    }

    private static string UiLanguage => LocalText.Current.Language;

    /// <summary>The family of the panel's font (path and collection index), if the list is read.</summary>
    private TextFontFamily? CurrentTextFamily()
    {
        if (textFamiliesTask is not { IsCompletedSuccessfully: true } done) return null;
        var (faces, families) = done.Result;
        return TextFontFamilies.OfFace(families, faces, textValues.FontPath, textValues.FontIndex)
            ?? TextFontFamilies.Find(families, textValues.FontName);
    }

    private Control BuildTextFontList(Panel host)
    {
        textFontLabel = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var content = new DockPanel { LastChildFill = true };
        content.Children.Add(new Avalonia.Controls.Shapes.Path { Data = Geometry.Parse("M0,0 L5,5 L10,0"), Stroke = ShellStyles.MutedInk, StrokeThickness = 1.2, Width = 10, Height = 6,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 10, 0), [DockPanel.DockProperty] = Dock.Left });
        content.Children.Add(textFontLabel);
        var button = textFontButton = new Button { Name = "TextToolFont", Content = content, HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(2, 0), Height = TextLineHeight, MinHeight = 0, Background = ShellStyles.Surface,
            BorderBrush = ShellStyles.Outline, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(2) };

        var search = textFontSearch = new TextBox { Name = "TextToolFontSearch", BorderThickness = new Thickness(0), Background = Brushes.Transparent,
            Padding = new Thickness(8, 6, 28, 6), MinHeight = TextFontRowHeight, VerticalContentAlignment = VerticalAlignment.Center };
        var icon = new ShellIcon("im_text_search", 16, null);
        var close = new ShellIcon("im_text_search_close", 16, null) { IsVisible = false };
        var clear = new Button { Name = "TextToolFontSearchIcon", Content = new Panel { Children = { icon, close } }, Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(4),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) };
        clear.Click += (_, _) => { if (!string.IsNullOrEmpty(search.Text)) search.Text = ""; };
        var searchRow = new Grid { Children = { search, clear } };

        var list = textFontList = new ListBox { Name = "TextToolFontList", Height = TextFontRowHeight * 7.75, Background = ShellStyles.Surface, BorderThickness = new Thickness(0),
            ItemTemplate = new FuncDataTemplate<TextFontFamily>((_, _) => new TextFontRow(this), supportsRecycling: true) };
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        list.Styles.Add(new Avalonia.Styling.Style(x => x.OfType<ListBoxItem>())
        {
            Setters = { new Avalonia.Styling.Setter(ListBoxItem.PaddingProperty, new Thickness(0)), new Avalonia.Styling.Setter(ListBoxItem.MinHeightProperty, TextFontRowHeight) },
        });

        var popupBody = new StackPanel { Children = { searchRow, new Border { Height = 1, Background = ShellStyles.Outline }, list } };
        var popup = textFontPopup = new Popup
        {
            PlacementTarget = button, Placement = PlacementMode.BottomEdgeAlignedLeft, VerticalOffset = 4, IsLightDismissEnabled = true,
            Child = new Border { Name = "TextToolFontPopup", Child = popupBody, Background = ShellStyles.Surface, BorderBrush = ShellStyles.Outline, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4) },
        };
        host.Children.Add(popup);

        search.TextChanged += (_, _) => { icon.IsVisible = string.IsNullOrEmpty(search.Text); close.IsVisible = !icon.IsVisible; FillTextFontRows(); };
        search.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { popup.IsOpen = false; e.Handled = true; }
            else if (e.Key == Key.Enter && list.ItemCount > 0 && list.Items[0] is TextFontFamily first) { ChooseTextFamily(first); e.Handled = true; }
        };
        button.Click += async (_, _) =>
        {
            if (popup.IsOpen) { popup.IsOpen = false; return; }
            popupBody.Width = Math.Max(button.Bounds.Width, 300);
            search.Text = "";
            popup.IsOpen = true;
            await TextFamilies();
            if (!popup.IsOpen) return;
            FillTextFontRows();
            // Bambu: SetScrollHereY on the current family the first time the list is drawn
            if (CurrentTextFamily() is { } current && list.ItemsSource is IReadOnlyList<TextFontFamily> rows
                && rows.FirstOrDefault(r => r.EnglishName.Equals(current.EnglishName, StringComparison.OrdinalIgnoreCase)) is { } row)
                Dispatcher.UIThread.Post(() => list.ScrollIntoView(row), DispatcherPriority.Background);
            search.Focus();
        };
        textRefreshers.Add(RefreshTextFontButton);
        _ = TextFamilies().ContinueWith(_ => Dispatcher.UIThread.Post(RefreshTextFontButton), TaskScheduler.Default);
        return button;
    }

    private void FillTextFontRows()
    {
        if (textFontList is null || textFamiliesTask is not { IsCompletedSuccessfully: true } done) return;
        var language = UiLanguage;
        var rows = TextFontFamilies.Filter(TextFontFamilies.Sorted(done.Result.Families, language), textFontSearch?.Text, language);
        textFontList.ItemsSource = rows;
    }

    /// <summary>The closed field shows the family in the UI language (the stored name until the list is read); the text box draws
    /// its text in the family.</summary>
    private void RefreshTextFontButton()
    {
        var family = CurrentTextFamily();
        if (textFontLabel is not null) textFontLabel.Text = family?.DisplayName(UiLanguage) ?? (string.IsNullOrEmpty(textValues.FontName) ? " --- " : textValues.FontName);
        if (textTextBox is { } box && family is not null)
        {
            box.FontFamily = new FontFamily(family.TypographicFamily ?? family.EnglishName);
            box.FontWeight = (FontWeight)Math.Clamp(family.Weight, 100, 950);
            box.FontStyle = family.Italic ? FontStyle.Italic : FontStyle.Normal;
        }
    }

    /// <summary>A row was chosen (Bambu select_facename + update_default_boldness / italic, then the list closes).</summary>
    private void ChooseTextFamily(TextFontFamily family)
    {
        if (textFontPopup is not null) textFontPopup.IsOpen = false;
        textValues = textValues with { FontPath = family.Path, FontIndex = family.Index, FontName = family.DisplayName(UiLanguage) };
        textFontMissing = false; textMetrics = null;
        RefreshTextFontButton();
        _ = RefreshTextMetricsAsync();
        ScheduleTextSend();
    }

    /// <summary>One row: the family's name and, on the right, the preview drawn for it when the row is shown.</summary>
    private sealed class TextFontRow : Grid
    {
        private readonly MainWindow owner;
        private readonly TextBlock name = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 8, 0), TextTrimming = TextTrimming.CharacterEllipsis };
        private readonly Image preview = new() { Height = 20, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, Stretch = Stretch.None };
        private readonly TextBlock state = new() { VerticalAlignment = VerticalAlignment.Center, Foreground = ShellStyles.MutedInk, FontSize = 11 };
        private CancellationTokenSource? drawing;

        public TextFontRow(MainWindow owner)
        {
            this.owner = owner;
            Height = TextFontRowHeight;
            Background = Brushes.Transparent;
            ColumnDefinitions = new ColumnDefinitions("*,*");
            Children.Add(name);
            var right = new Grid { Children = { state, preview }, ClipToBounds = true, Margin = new Thickness(0, 0, 8, 0) };
            SetColumn(right, 1);
            Children.Add(right);
            Cursor = new Cursor(StandardCursorType.Hand);
            PointerReleased += (_, e) => { if (DataContext is TextFontFamily f && e.InitialPressMouseButton == MouseButton.Left) owner.ChooseTextFamily(f); };
            PointerEntered += (_, _) => { if (DataContext is TextFontFamily f) ToolTip.SetTip(this, f.DisplayName(UiLanguage)); };
        }

        protected override void OnDataContextChanged(EventArgs e)
        {
            base.OnDataContextChanged(e);
            Show();
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnDetachedFromVisualTree(e);
            drawing?.Cancel(); drawing = null;
        }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);
            Show();
        }

        private void Show()
        {
            drawing?.Cancel(); drawing = null;
            preview.Source = null; state.Text = "";
            if (DataContext is not TextFontFamily f) return;
            name.Text = f.DisplayName(UiLanguage);
            var selected = owner.CurrentTextFamily() is { } current && current.EnglishName.Equals(f.EnglishName, StringComparison.OrdinalIgnoreCase);
            Background = selected ? ShellStyles.Accent : Brushes.Transparent;
            name.Foreground = selected ? Brushes.White : ShellStyles.Ink;
            if (!IsAttachedToVisualTree()) return;
            var text = TextFontPreview.PreviewText(owner.textValues.Text);
            // light grey as Bambu (text colour at alpha / 5); white on the accent row
            uint ink = selected ? 0xC0FFFFFFu : 0xFF9A9A9Au;
            const int height = 18;
            if (TextFontPreview.TryGet(f.Path, f.Index, text, height, ink, out var cached)) { preview.Source = cached; return; }
            state.Text = " ... " + TT("Loading");
            var cts = drawing = new CancellationTokenSource();
            TextFontPreview.Request(f.Path, f.Index, text, height, ink, cts.Token, bitmap =>
            {
                if (!ReferenceEquals(drawing, cts) || !ReferenceEquals(DataContext, f)) return;
                state.Text = bitmap is null ? " " + TT("No symbol") : "";
                preview.Source = bitmap;
            });
        }

        private bool IsAttachedToVisualTree() => this.GetVisualRoot() is not null;
    }
}
