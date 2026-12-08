using Vela.Contracts;

namespace Vela.Application;

public sealed partial class WorkerClient
{
    // Matches Vela.Worker's launch variable for the kernel message language.
    internal const string LanguageEnvironment = "VELA_UI_LANGUAGE";

    private void AttachLanguage(string? launched)
    {
        KernelLanguage.Changed += OnKernelLanguageChanged;
        // A change between launch and subscription is forwarded now.
        if (KernelLanguage.Current is { } now && now != launched) OnKernelLanguageChanged(now);
    }

    private void DetachLanguage() => KernelLanguage.Changed -= OnKernelLanguageChanged;

    private void OnKernelLanguageChanged(string language)
    {
        if (Volatile.Read(ref disposed) != 0 || Volatile.Read(ref exited) != 0) return;
        _ = SendLanguageAsync(language);
    }

    private async Task SendLanguageAsync(string language)
    {
        try
        {
            var result = await RequestAsync("set-language", new { language });
            if (result.ErrorCode != ErrorCode.Success) AddLog("set-language: " + result.ErrorCode + " " + result.Message);
        }
        catch (Exception ex) { AddLog("set-language: " + ex.Message); }
    }
}
