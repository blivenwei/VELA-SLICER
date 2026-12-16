namespace Vela.Desktop.ContextMenus;

/// <summary>One model of Add Handy models ▸: its menu label, its file in resources/handy_models, whether this app ships it, and
/// whether it is "Orca String Hell" (the min_width_top_surface suggestion follows).</summary>
public sealed record HandyModel(string Label, string File, bool Bundled, bool StringHell = false);

/// <summary>
/// The seven handy models in 2.4.1's order. D-UI-001 4.6 item 6: a model is bundled only when its licence allows it; the others
/// stay hidden. Licence check (2026-11-22; the 3MF files carry no licence metadata and resources/handy_models has no licence file):
/// <list type="bullet">
/// <item>Orca Cube, Orca Tolerance Test: OrcaSlicer's own models in its AGPL-3.0 repository (no separate notice): bundled.</item>
/// <item>3DBenchy: CC0 1.0 since 2025-02-14 (3dbenchy.com/license): bundled.</item>
/// <item>Voron Cube: Voron Design, GPL-3.0 (VoronDesign/Voron-2 repository): bundled.</item>
/// <item>Autodesk FDM Test: no original source or licence found (re-uploads disagree): hidden.</item>
/// <item>Stanford Bunny: Stanford 3D Scanning Repository, not for commercial use or products for sale without permission: hidden.</item>
/// <item>Orca String Hell: Orca's model, but by its author "pretty much a clone of the top part of the Autodesk FDM test model"
/// (OrcaSlicer PR #3892), whose licence is unknown: hidden. Its suggestion dialog is in place for when it is cleared.</item>
/// </list>
/// The bundled files are copied from Snapmaker Orca 2.4.1 resources/handy_models into Assets/HandyModels (output folder handy_models).
/// </summary>
public static class HandyModels
{
    public const string Folder = "handy_models";

    public static IReadOnlyList<HandyModel> All { get; } =
    [
        new("Orca Cube", "OrcaCube_v2.3mf", Bundled: true),
        new("Orca Tolerance Test", "OrcaToleranceTest.stl", Bundled: true),
        new("3DBenchy", "3DBenchy.3mf", Bundled: true),
        new("Autodesk FDM Test", "ksr_fdmtest_v4.3mf", Bundled: false),
        new("Voron Cube", "Voron_Design_Cube_v7.3mf", Bundled: true),
        new("Stanford Bunny", "Stanford_Bunny.3mf", Bundled: false),
        new("Orca String Hell", "Orca_stringhell.3mf", Bundled: false, StringHell: true),
    ];

    public static string PathOf(HandyModel model) => Path.Combine(Vela.Contracts.PlatformFileNames.DataFolder(AppContext.BaseDirectory, Folder), model.File);
}
