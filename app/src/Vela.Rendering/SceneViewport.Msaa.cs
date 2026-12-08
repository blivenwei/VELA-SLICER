using Avalonia.OpenGL;

namespace Vela.Rendering;

/// <summary>
/// Multisampling of the prepare view, as Lix (4 samples by default): bed, meshes and paint overlays are drawn into an own
/// multisampled framebuffer (RGBA8 colour, 24-bit depth) and resolved into Avalonia's framebuffer with a blit. Without it the
/// one- and two-pixel triangles of a dense scan flicker. Where the GL cannot multisample (missing entry points, no samples, an
/// incomplete framebuffer) the view draws straight into Avalonia's framebuffer and says so once in the log.
/// </summary>
public sealed partial class SceneViewport
{
    private const int MsaaSamplesWanted = 4;
    private int msaaFramebuffer, msaaColor, msaaDepth, msaaWidth, msaaHeight, msaaSamples;
    private bool msaaUnavailable;
    private unsafe delegate* unmanaged<int, int, int, int, int, void> glRenderbufferStorageMultisample;
    private unsafe delegate* unmanaged<int, int, int, int, int, int, int, int, int, int, void> glBlitFramebuffer;
    private unsafe delegate* unmanaged<int, int> glCheckFramebufferStatus;

    /// <summary>The framebuffer to draw this frame into: the multisampled one (bound, sized to the view), or <paramref name="fb"/> when
    /// multisampling is unavailable.</summary>
    private unsafe int BeginMsaa(GlInterface gl, int fb, int width, int height)
    {
        if (msaaUnavailable) return fb;
        if (glBlitFramebuffer == null)
        {
            glRenderbufferStorageMultisample = (delegate* unmanaged<int, int, int, int, int, void>)gl.GetProcAddress("glRenderbufferStorageMultisample");
            glBlitFramebuffer = (delegate* unmanaged<int, int, int, int, int, int, int, int, int, int, void>)gl.GetProcAddress("glBlitFramebuffer");
            glCheckFramebufferStatus = (delegate* unmanaged<int, int>)gl.GetProcAddress("glCheckFramebufferStatus");
            if (glRenderbufferStorageMultisample == null || glBlitFramebuffer == null || glCheckFramebufferStatus == null)
                return MsaaUnavailable(gl, fb, "glRenderbufferStorageMultisample / glBlitFramebuffer / glCheckFramebufferStatus missing");
        }
        if (msaaFramebuffer == 0 || msaaWidth != width || msaaHeight != height)
        {
            gl.GetIntegerv(0x8D57, out var maximum);
            var samples = Math.Min(MsaaSamplesWanted, maximum);
            if (samples < 2) return MsaaUnavailable(gl, fb, "GL_MAX_SAMPLES " + maximum);
            if (msaaFramebuffer == 0) { msaaFramebuffer = gl.GenFramebuffer(); msaaColor = gl.GenRenderbuffer(); msaaDepth = gl.GenRenderbuffer(); }
            gl.BindFramebuffer(0x8D40, msaaFramebuffer);
            gl.BindRenderbuffer(0x8D41, msaaColor);
            glRenderbufferStorageMultisample(0x8D41, samples, 0x8058, width, height);
            gl.FramebufferRenderbuffer(0x8D40, 0x8CE0, 0x8D41, msaaColor);
            gl.BindRenderbuffer(0x8D41, msaaDepth);
            glRenderbufferStorageMultisample(0x8D41, samples, 0x81A6, width, height);
            gl.FramebufferRenderbuffer(0x8D40, 0x8D00, 0x8D41, msaaDepth);
            var status = glCheckFramebufferStatus(0x8D40);
            if (status != 0x8CD5)
                return MsaaUnavailable(gl, fb, "multisampled framebuffer incomplete, status 0x" + status.ToString("X4"));
            msaaWidth = width; msaaHeight = height; msaaSamples = samples;
            DiagnoseOnce("msaa", () => "prepare view multisampled: " + samples + " samples (" + width + "x" + height + ", about "
                + ((long)width * height * samples * 8 / 1048576.0).ToString("0") + " MB of colour and depth)");
        }
        gl.BindFramebuffer(0x8D40, msaaFramebuffer);
        return msaaFramebuffer;
    }

    private unsafe void EndMsaa(GlInterface gl, int target, int fb, int width, int height)
    {
        if (target == fb) return;
        gl.BindFramebuffer(0x8CA8, msaaFramebuffer);
        gl.BindFramebuffer(0x8CA9, fb);
        glBlitFramebuffer(0, 0, width, height, 0, 0, width, height, 0x4000, 0x2600);
        gl.BindFramebuffer(0x8D40, fb);
    }

    private int MsaaUnavailable(GlInterface gl, int fb, string reason)
    {
        msaaUnavailable = true;
        ReleaseMsaa(gl);
        gl.BindFramebuffer(0x8D40, fb);
        DiagnoseOnce("msaa", () => "prepare view without multisampling (drawn straight into the view's framebuffer): " + reason);
        return fb;
    }

    private void ReleaseMsaa(GlInterface? gl)
    {
        if (gl is not null)
        {
            if (msaaFramebuffer != 0) gl.DeleteFramebuffer(msaaFramebuffer);
            if (msaaColor != 0) gl.DeleteRenderbuffer(msaaColor);
            if (msaaDepth != 0) gl.DeleteRenderbuffer(msaaDepth);
        }
        msaaFramebuffer = msaaColor = msaaDepth = msaaWidth = msaaHeight = msaaSamples = 0;
        unsafe { glRenderbufferStorageMultisample = null; glBlitFramebuffer = null; glCheckFramebufferStatus = null; }
    }
}
