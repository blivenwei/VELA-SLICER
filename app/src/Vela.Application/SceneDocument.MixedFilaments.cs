using Vela.Contracts;
namespace Vela.Application;

public sealed partial class SceneDocument
{
    internal void EditModelMixedFilaments(string path, string configurationJson, SceneGeometry geometry,
        ProjectPipelineIdentity identity, ObjectFilamentMap? filaments, PaintMap? paint, PresetState? presets = null,
        string? presetBaselineJson = null, PaintMap? effectivePaint = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(identity);
        ValidateConfiguration(configurationJson);
        var frozen = FreezeGeometry(geometry);
        lock (sync)
        {
            EnsureEditable();
            Commit(current with { KernelInputPath = path, ConfigurationJson = configurationJson, Geometry = frozen,
                InputIdentity = identity, ObjectFilaments = filaments, Paint = paint, EffectivePaint = effectivePaint,
                Presets = presets ?? current.Presets, PresetBaselineJson = presetBaselineJson ?? current.PresetBaselineJson });
        }
    }
}
