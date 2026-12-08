using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Vela.Application.Tco.Safety;
using Vela.Contracts;

namespace Vela.Desktop.Tco.Safety;

/// <summary>Diagnostic bundle: one action that zips the slice's TCO data to a user-chosen path. The G-code body is left out
/// unless the user ticks the checkbox.</summary>
public sealed class TcoDiagnosticWindow : Window
{
    private readonly Func<CancellationToken, Task<KernelResult<TcoDiagnosticInputs>>> collect;
    public CheckBox IncludeGcode { get; }
    public Button SaveButton { get; }
    public TextBlock Status { get; }
    public KernelResult<TcoDiagnosticManifest>? LastResult { get; private set; }

    public TcoDiagnosticWindow(Func<CancellationToken, Task<KernelResult<TcoDiagnosticInputs>>> collect)
    {
        this.collect = collect ?? throw new ArgumentNullException(nameof(collect));
        Title = "导出诊断包"; Name = "TcoDiagnostic"; Width = 460; SizeToContent = SizeToContent.Height; CanResize = false;
        FontFamily = ShellStyles.SourceFont; FontSize = 12;
        IncludeGcode = new CheckBox { Name = "TcoDiagnosticIncludeGcode", Content = "包含 G-code 正文（默认不包含，文件可能很大）", IsChecked = false };
        SaveButton = new Button { Name = "TcoDiagnosticSave", Content = "保存诊断包…" };
        SaveButton.Click += async (_, _) => await SaveAsync();
        var close = new Button { Content = "关闭" };
        close.Click += (_, _) => Close();
        Status = new TextBlock { Name = "TcoDiagnosticStatus", TextWrapping = TextWrapping.Wrap };
        Content = new StackPanel
        {
            Spacing = 8, Margin = new Thickness(16),
            Children =
            {
                new TextBlock { TextWrapping = TextWrapping.Wrap, Text =
                    "诊断包包含：TCO_HEADER 行、校验报告、PRINT_SUMMARY / TIME_BREAKDOWN / TOOLCHANGE_EVENTS、生效的 u1tco_* 开关、" +
                    "标定标签（不含完整标定数据）、软件与 SDK 标识（bridge SHA、coreManifestSha256）、本会话的回退记录。" },
                IncludeGcode, Status,
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Children = { SaveButton, close } },
            },
        };
    }

    private async Task SaveAsync()
    {
        SaveButton.IsEnabled = false;
        try
        {
            var picked = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "保存诊断包", DefaultExtension = "zip", SuggestedFileName = "tco-diagnostic-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture) + ".zip",
                FileTypeChoices = [new FilePickerFileType("Zip") { Patterns = ["*.zip"] }],
            });
            if (picked?.TryGetLocalPath() is not { } path) { Status.Text = picked is null ? "" : "需要本地文件路径。"; return; }
            var result = await WriteAsync(path, IncludeGcode.IsChecked == true);
            Status.Text = result.IsSuccess
                ? "已保存：" + path + "（" + result.Value!.Entries.Length + " 个文件" + (result.Value.Missing.Length == 0 ? "" : "，缺少 " + string.Join(", ", result.Value.Missing)) + "）"
                : result.ErrorCode + ": " + result.Message;
            // Clearing restores the inherited brush; assigning null would hide the text.
            if (result.IsSuccess) Status.ClearValue(TextBlock.ForegroundProperty); else Status.Foreground = ThemePalette.Brush("#C62828");
        }
        finally { SaveButton.IsEnabled = true; }
    }

    /// <summary>Collects the inputs and writes the bundle; exposed for UI tests that cannot drive the picker.</summary>
    public async Task<KernelResult<TcoDiagnosticManifest>> WriteAsync(string path, bool includeGcode, CancellationToken ct = default)
    {
        var inputs = await collect(ct);
        LastResult = inputs.Value is { } value
            ? await TcoDiagnosticBundle.WriteAsync(value, path, includeGcode, DateTimeOffset.UtcNow, ct)
            : new(inputs.ErrorCode == ErrorCode.Success ? ErrorCode.ProtocolMismatch : inputs.ErrorCode, null, inputs.Message);
        return LastResult;
    }
}
