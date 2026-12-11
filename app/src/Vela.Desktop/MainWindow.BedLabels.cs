using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Vela.Application;
using Vela.Contracts;
using Vela.Desktop.PrepareParity;
namespace Vela.Desktop;

// Sidebar bed type. The plate set is the native one of the configured printer (re-read whenever printer model or plate change); a U1
// always lists all 7 official plates and support_multi_bed_types follows the chosen plates (EditorSession.WithMultiBedTypes, D-BED-001
// 0.3). A plate outside the set is shown as is and flagged, never rewritten here. Without a native schema the row stays read-only.
public sealed partial class MainWindow
{
 internal const string BedTypeKey = "curr_bed_type";
 internal const string UnsupportedBedTypeText = "This printer does not support the current bed type. Please select another one.";
 internal const string MultiBedTypesKey = EditorSession.MultiBedTypesKey;
 private TextBox? globalBedTypeValue;
 private OptionDefinition? bedTypeDefinition;
 private string? bedTypeContext;
 private Task? bedTypeLoad;
 internal Task? BedTypeSchemaLoad => bedTypeLoad;

 private ComboBox? bedTypeCombo;
 private string BedTypePrinterContext() => Config("printer_model") + "\n";
 private string BedTypeContext() => BedTypePrinterContext() + Config(BedTypeKey);

 private void EnsureBedTypeSchema()
 {
  if (closing || bedTypeLoad is { IsCompleted: false }) return;
  if (configuration.ValueKind != JsonValueKind.Object || !configuration.TryGetProperty(BedTypeKey, out _)) return;
  var context = BedTypeContext();
  if (context == bedTypeContext) return;
  bedTypeLoad = LoadBedTypeSchemaAsync(context);
 }

 private async Task LoadBedTypeSchemaAsync(string context)
 {
  KernelResult<IReadOnlyList<OptionDefinition>> result;
  try { result = await (OptionSchemaSource ?? (keys => editor.GetOptionSchemaAsync(keys)))([BedTypeKey]); }
  catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException) { result = new(ErrorCode.WorkerExited, null, ex.Message); }
  bedTypeLoad = null;
  if (closing) return;
  // Busy/Cancelled leave the context unread, so the next sidebar rebuild asks again.
  if (result.ErrorCode is ErrorCode.Busy or ErrorCode.Cancelled) return;
  bedTypeContext = context;
  bedTypeDefinition = result.IsSuccess ? result.Value!.FirstOrDefault(x => x.Key == BedTypeKey && x.Enum is { Count: > 0 }) : null;
  // Only the bed type row is rebuilt (posted: a source may complete synchronously inside the sidebar build).
  Dispatcher.UIThread.Post(() =>
  {
   if (closing) return;
   if (bedTypeHost is { } host) host.Child = BedTypeRowContent(editor.Document.Snapshot());
   if (editor.Selection.IsEmpty && ActiveLayerRow() is null) RefreshProcessObjectDetails(force: true);
  });
 }

 private Border? bedTypeHost;
 private Control CreateGlobalBedTypeRow(SceneSnapshot snapshot)
 {
  EnsureBedTypeSchema();
  bedTypeHost = new Border { Child = BedTypeRowContent(snapshot) };
  return bedTypeHost;
 }

 private Control BedTypeRowContent(SceneSnapshot snapshot)
 {
  var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,152"), RowDefinitions = new RowDefinitions("Auto,Auto"), Margin = new Thickness(26, 2, 28, 2), Name = "BedTypeRow" };
  row.Children.Add(Label("Bed type"));
  globalBedTypeValue = null; bedTypeCombo = null;
  var current = GlobalBedType(snapshot);
  // The plate set follows the printer; while a changed plate is re-read the previous set stays shown.
  if (bedTypeDefinition is { Enum: { } plates } && bedTypeContext?.StartsWith(BedTypePrinterContext(), StringComparison.Ordinal) == true
      && ParameterReadOnlyReason(snapshot) is null)
  {
   var items = plates.Select(v => new ComboBoxItem { Content = LocalText.Get(v.Label.Length != 0 ? v.Label : v.Value), Tag = v.Value }).ToList();
   var listed = plates.Any(v => v.Value == current);
   var supported = snapshot.ProjectAuthority is not null ? listed : bedTypeContext == BedTypeContext() ? bedTypeDefinition.CurrentSupported ?? listed : listed;
   if (!listed) items.Add(new ComboBoxItem { Content = current, Tag = current });
   var combo = new ComboBox { ItemsSource = items, SelectedItem = items.First(x => (string)x.Tag! == current), MinHeight = 26,
    HorizontalAlignment = HorizontalAlignment.Stretch, Name = "BedTypeCombo" };
   if (bedTypeDefinition.Tooltip.Length != 0) ToolTip.SetTip(combo, LocalText.Get(bedTypeDefinition.Tooltip));
   combo.SelectionChanged += (_, _) =>
   {
    if (combo.SelectedItem is ComboBoxItem { Tag: string value } && value != current) SubmitParameter(BedTypeKey, BedTypeKey, () => value);
   };
   AddAt(row, combo, column: 1);
   bedTypeCombo = combo;
   var notes = new StackPanel { Spacing = 2 };
   var plate = editor.GetPlateSettings(editor.ActivePlateIndex);
   if (plate.Value?.Values.BedType is { } ownBed)
    notes.Children.Add(new TextBlock { Text = LocalText.Get("Current plate uses its own bed type.") + " "
        + LocalText.Get(plates.FirstOrDefault(p => p.Value == ownBed)?.Label ?? ownBed), TextWrapping = TextWrapping.Wrap,
        FontSize = ShellStyles.SmallFontSize, Name = "BedTypePlateOverride" });
   if (!supported)
   {
    combo.BorderBrush = Brushes.Firebrick;
    notes.Children.Add(new TextBlock { Text = LocalText.Get(UnsupportedBedTypeText), Foreground = ShellStyles.ErrorText, TextWrapping = TextWrapping.Wrap, FontSize = 11, Name = "BedTypeUnsupported" });
   }
   AddError(notes, BedTypeKey);
   if (notes.Children.Count != 0) { Grid.SetColumnSpan(notes, 2); AddAt(row, notes, row: 1); }
   return row;
  }
  globalBedTypeValue = new TextBox { IsReadOnly = true, MinHeight = 26, Name = "BedTypeValue" };
  AddAt(row, globalBedTypeValue, column: 1); UpdateGlobalBedTypePresentation(snapshot); return row;
 }

 private void RefreshGlobalBedTypePresentation()
 {
  if (closing) return;
  if (bedTypeCombo is not null && bedTypeDefinition?.Enum is { } plates)
   foreach (var item in bedTypeCombo.Items.OfType<ComboBoxItem>())
    if (plates.FirstOrDefault(v => v.Value == (string?)item.Tag) is { } plate) item.Content = LocalText.Get(plate.Label.Length != 0 ? plate.Label : plate.Value);
  if (globalBedTypeValue is not null) UpdateGlobalBedTypePresentation(editor.Document.Snapshot());
 }

 private void UpdateGlobalBedTypePresentation(SceneSnapshot snapshot)
 {
  if(closing||globalBedTypeValue is null)return;
  var globalJson=EditorSession.GlobalPlateConfiguration(snapshot);
  var utf8=Encoding.UTF8.GetBytes(globalJson);
  var binding=new BedLabelPresentationBinding(editor.SessionId,snapshot.ContentKey,snapshot.Revision,
      Convert.ToHexString(SHA256.HashData(utf8)).ToLowerInvariant(),LocalText.Current.Language,snapshot.Presets?.Request.Printer);
  var projected=BedLabelPresentationProjector.Project(utf8,binding,binding,binding.SelectedPresetName,
      LegacyBedLabelPage.Sidebar,(msgid,context)=>LocalText.Get(msgid,context));
  if(projected.IsSuccess)
  {
   globalBedTypeValue.Text=projected.Value!.Text;
   ToolTip.SetTip(globalBedTypeValue,projected.Value.IsRawFallback?LocalText.Get("Read Only"):null);
   return;
  }
  // Safe display fallback only; never replace effective config or guess a selected default.
  globalBedTypeValue.Text="";
  try
  {
   using var json=JsonDocument.Parse(globalJson);
   if(json.RootElement.ValueKind==JsonValueKind.Object&&json.RootElement.TryGetProperty(BedTypeKey,out var value)&&value.ValueKind==JsonValueKind.String)
    globalBedTypeValue.Text=value.GetString();
  }
  catch(JsonException) { /* Invalid source remains a readonly empty display. */ }
  ToolTip.SetTip(globalBedTypeValue,LocalText.Get("Read Only"));
 }

 private static string GlobalBedType(SceneSnapshot snapshot)
 {
  using var json=JsonDocument.Parse(EditorSession.GlobalPlateConfiguration(snapshot));
  return json.RootElement.TryGetProperty(BedTypeKey,out var value)&&value.ValueKind==JsonValueKind.String?value.GetString()??"":"";
 }
}
