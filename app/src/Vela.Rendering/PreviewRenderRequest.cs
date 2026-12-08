namespace Vela.Rendering;
public sealed record PreviewRenderRequest(string Path, long SceneRevision, Guid JobId, ulong Generation,
    byte[] ToolRgb, byte[] ColorPrintRgb, bool SpiralVase, string ExpectedSourceHead, CameraBounds? ClippingBounds = null, string? ExpectedCoreManifestSha256 = null,
    string? DeploymentDirectory = null, bool[]? ToolSilk = null)
{
    /// <summary>World offset (mm) the preview is drawn at: the origin of the sliced plate's grid cell when the preview is in bed
    /// coordinates (one plate of a multi-plate scene), zero otherwise. The original adds the plate origin to the toolpath vertices in
    /// its G-code processor; this preview stays in bed coordinates like its G-code, so the viewport draws it shifted.</summary>
    public System.Numerics.Vector3 PlateOrigin { get; init; }

    /// <summary>Called on the render thread as the WebGPU presenter moves through the load; the caller posts it to its own thread.
    /// Display only; null reports nothing. The native fallback reports nothing.</summary>
    public Action<PreviewLoadStage>? LoadProgress { get; init; }
}

/// <summary>Stages of a WebGPU preview load, in order.</summary>
public enum PreviewLoadStage
{
    PreparingView,
    Reading,
    Uploading,
    Summarizing,
}
