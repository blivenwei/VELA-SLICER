using Vela.Application;
using Vela.Contracts;
using Vela.Localization;

namespace Vela.Desktop;

// Lix's "auto_generate_gradients" preference (off by default): read when a project opens (it keeps the value it was opened with)
// and when a model is sliced. Turning it on with more than four physical filaments asks first.
public sealed partial class MainWindow
{
    internal const string AutoGradientsProjectText = "The opened project keeps this setting until it is opened again.";
    internal AutoGradientPreferenceStore AutoGradientStore { get; set; } =
        new(Path.Combine(DataRoot.Root, "preferences.json"));

    private void InitializeAutoGradients() => editor.AutoGenerateGradientsSource ??= () => AutoGradientStore.Load();

    internal int PhysicalFilamentCount()
    {
        try { return FilamentSlots.Count(editor.Document.Snapshot().ConfigurationJson); }
        catch (System.Text.Json.JsonException) { return 0; }
    }

    internal Task<bool> ChangeAutoGradients(bool value)
    {
        var saved = AutoGradientStore.Save(value);
        if (!saved.IsSuccess) { status.Text = saved.ErrorCode + ": " + saved.Message; return Task.FromResult(false); }
        status.Text = editor.Document.Snapshot().ProjectAuthority is not null ? LocalText.Get(AutoGradientsProjectText) : LocalText.Get("Preferences");
        return Task.FromResult(true);
    }
}
