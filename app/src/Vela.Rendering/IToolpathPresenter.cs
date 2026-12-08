using System.Text.Json;
using Vela.Rendering.WebGpu;

namespace Vela.Rendering;

/// <summary>An alternative toolpath renderer layered over <see cref="SceneViewport"/> (the WebGPU preview). While
/// <see cref="Available"/> it owns the preview: it loads the preview records itself and draws the toolpaths, and the viewport draws
/// the bed with <see cref="DisplayedCamera"/> so both come from the same camera. When it becomes unavailable the viewport loads the
/// native GLES preview and replays the slider and legend state.</summary>
public interface IToolpathPresenter
{
    bool Available { get; }
    bool Presenting { get; }
    CameraFrame? DisplayedCamera { get; }
    bool Visible { set; }
    event Action? FrameChanged;
    /// <summary>Raised on the UI thread with the summary after a command changed it.</summary>
    event Action<JsonElement>? SummaryChanged;
    /// <summary>Raised once on the UI thread when the presenter failed for good (reason with its ErrorCode).</summary>
    event Action<string>? Unavailable;
    Task<JsonElement> LoadAsync(PreviewRenderRequest request, CancellationToken cancellationToken = default);
    void Clear();
    void SetViewType(uint value);
    void SetRoleVisible(uint nativeRole, bool value);
    void SetOptionVisible(uint option, bool value);
    void SetLayerRange(ulong first, ulong last);
    void SetStepRange(ulong first, ulong last);
    bool SupportsStyles { get; }
    void SetStyle(PreviewStyle style, PreviewStyleParameters? look = null);
    void SetQuality(PreviewQuality? quality);
    /// <summary>The preview player's toolhead: nozzle tip, colour, opacity; null hides it. Drawn translucent after the toolpaths, depth
    /// tested against them, not written. <paramref name="dot"/> (live print view): an opaque ball at the nozzle tip, depth tested and
    /// written, drawn before the head; shown only with the head.</summary>
    void SetToolhead(System.Numerics.Vector3? nozzle, System.Numerics.Vector3 color, float alpha, NozzleDot? dot);
    /// <summary>The preview player's in-progress move: the enabled range ends at libvgcode vertex <paramref name="vertex"/>, moved to
    /// <paramref name="fraction"/> of its line, drawn by the toolpath pipeline itself; a negative vertex removes it.</summary>
    void SetPlaybackTail(long vertex, float fraction);
    /// <summary>The live print view's resume marker: flat <paramref name="rings"/> (halo, outline, dot) centred on
    /// <paramref name="at"/>; null removes it. Drawn last, unlit and blended over everything (no depth test), so no toolpath hides it.</summary>
    void SetMarker(System.Numerics.Vector3? at, IReadOnlyList<Vela.Rendering.WebGpu.MarkerRing> rings);
    /// <summary>Lines not drawn, as inclusive libvgcode vertex ranges (the line from vertex i to i + 1 is line i); empty draws every
    /// line again. Cleared by a new load.</summary>
    void SetHiddenRecords(IReadOnlyList<(long First, long Last)> lines);
    /// <summary>Requests a frame for the viewport's current camera; false when nothing changed. The bed rectangle (if any) occludes
    /// toolpaths seen from below, as in the viewport's own depth buffer.</summary>
    bool RequestFrame(CameraFrame camera, int width, int height, CameraBounds? bed);
    void WaitForFrame(TimeSpan timeout);
}

/// <summary>Effects of the WebGPU preview. Low: tubes only; Medium: + shadows; High: + ambient occlusion; Ultra: + materials.</summary>
public enum PreviewQuality { Low, Medium, High, Ultra }
