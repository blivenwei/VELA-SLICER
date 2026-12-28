using Vela.Contracts;
using Vela.Rendering.WebGpu.PreviewModel;

namespace Vela.Rendering.WebGpu;

// The typical layer height the colour filter scales by.
public sealed partial class WebGpuPreviewRenderer
{
    public float LayerHeight { get; private set; }

    /// <summary>Median height of the extrusions (every k-th of at most ~200k samples), the pitch of the layer stack the colour
    /// filters work at; 0 without extrusions.</summary>
    public static float TypicalLayerHeight(PathVertices v)
    {
        var stride = Math.Max(1, v.Count / 200_000);
        var heights = new List<float>();
        for (var i = 0; i < v.Count; i += stride)
            if (v.Type[i] == PreviewMoveType.Extrude && v.Height[i] > 0 && float.IsFinite(v.Height[i])) heights.Add(v.Height[i]);
        if (heights.Count == 0) return 0;
        heights.Sort();
        return heights[heights.Count / 2];
    }
}
