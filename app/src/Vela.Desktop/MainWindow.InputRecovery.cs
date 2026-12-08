using Avalonia.Platform.Storage;
using Vela.Application;
using Vela.Contracts;

namespace Vela.Desktop;

public sealed partial class MainWindow
{
    private async Task<string?> PickLocalInputAsync(ProjectOpenIntent intent)
    {
        if (LocalInputPicker is { } picker) return await picker(intent);
        var files = await PresentationStorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions {
            Title = LocalText.Get(intent == ProjectOpenIntent.OpenProject ? "Open" : "Import"), AllowMultiple = false,
            FileTypeFilter = ModelFileType });
        return files.Count == 0 ? null : files[0].TryGetLocalPath();
    }

    private async Task<KernelResult> OpenInputWithRecoveryAsync(string path, ProjectOpenIntent intent, ProjectOpenOrigin origin,
        KernelResult? initialFailure = null)
    {
        var failure = initialFailure;
        while (!closing)
        {
            KernelResult result;
            try { result = failure ?? await OpenLocalInputAsync(path, intent, origin); }
            catch (Exception ex) { result = new(ErrorCode.IoError, ex.Message); }
            failure = null;
            if (result.IsSuccess || result.ErrorCode == ErrorCode.Cancelled || Cli.CliCall.Current is not null) return result;
            var dialog = new ErrorRecoveryDialog(result.ErrorCode, path + "\n" + result.Message,
                suggestion: LocalText.Get("Your current project is kept. Retry this file or choose another file."),
                actions: [ErrorRecoveryResult.Retry, ErrorRecoveryResult.ChooseFile]);
            var choice = await ShowWorkspaceDialogAsync<ErrorRecoveryResult>(dialog);
            if (choice == ErrorRecoveryResult.Close) return result;
            if (choice == ErrorRecoveryResult.ChooseFile)
            {
                try { if (await PickLocalInputAsync(intent) is not { } selected) return new(ErrorCode.Cancelled); else path = selected; }
                catch (Exception ex) { failure = new(ErrorCode.IoError, ex.Message); }
            }
        }
        return new(ErrorCode.Cancelled);
    }
}
