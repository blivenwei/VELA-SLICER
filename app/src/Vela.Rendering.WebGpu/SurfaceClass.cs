using Vela.Contracts;
using Vela.Rendering.WebGpu.PreviewModel;

namespace Vela.Rendering.WebGpu;

/// <summary>CPU mirror of the surface class id the main pass writes per pixel (Shaders surface_id; a test keeps the two in
/// step). The surface styles' depth smoothing, normal fit and colour filter never mix two ids, so surfaces that touch in depth
/// stay apart (support tip under the part, support interface, another filament). Support and tower carry no filament: they print
/// with whichever tool is active, so their layers alternate filaments on one surface. A wall whose layers alternate filaments
/// (mixed colours) is one surface too: the resolve pass marks such pixels (Shaders LAYERED, THIN), and there the filters join
/// the filaments.</summary>
public static class SurfaceClass
{
    public const byte Background = 0, Support = 33, SupportInterface = 65, Other = 97;

    public static byte For(PreviewMoveType type, LibRole role, int tool) =>
        type != PreviewMoveType.Extrude ? Other
        : role is LibRole.SupportMaterial or LibRole.SupportTransition ? Support
        : role == LibRole.SupportMaterialInterface ? SupportInterface
        : role is LibRole.Skirt or LibRole.WipeTower or LibRole.Custom or LibRole.Brim ? Other
        : (byte)(1 + (tool & 31));
}
