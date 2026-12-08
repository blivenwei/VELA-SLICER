using System.Numerics;

namespace Vela.Rendering;

/// <summary>The assembly view (Bambu CanvasAssembleView) draws the objects only: no bed, plates or plate controls; the scene holds
/// model parts only, so no wipe tower; the selection is outlined, not boxed. The section view clips with its own plane.</summary>
public sealed partial class SceneViewport
{
    private volatile bool assemblyView;
    private Vector4? assemblyClipPlane;

    public bool AssemblyView
    {
        get => assemblyView;
        set { assemblyView = value; if (!value) lock (paintGate) assemblyClipPlane = null; RequestNextFrameRendering(); }
    }

    /// <summary>The assembly view's section plane (as <see cref="PaintClipPlane"/>: world points p with Xyz·p &gt; W are not drawn); null
    /// shows everything. Used only while <see cref="AssemblyView"/> is on and no painting tool is open.</summary>
    public Vector4? AssemblyClipPlane
    {
        get { lock (paintGate) return assemblyClipPlane; }
        set { lock (paintGate) assemblyClipPlane = value; RequestNextFrameRendering(); }
    }

    /// <summary>Frames all model parts shown (margin 1.25 as zoom_to_selection); false without geometry.</summary>
    public bool FitModelParts()
    {
        if (ModelPartBounds() is not { } bounds) return false;
        var (width, height) = PixelViewport();
        Camera.Fit(bounds, width, height, 1.25);
        autoFit = null; fitBedNeeded = fitPlateNeeded = false;
        RequestNextFrameRendering();
        return true;
    }

    public (Vector3 Target, double Distance, double Zoom, Vector3 Backward) SaveCamera() => Camera.Save();

    public void RestoreCamera((Vector3 Target, double Distance, double Zoom, Vector3 Backward) saved)
    {
        Camera.Restore(saved);
        autoFit = null; fitBedNeeded = fitPlateNeeded = false;
        RequestNextFrameRendering();
    }
}
