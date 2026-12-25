using System.Numerics;
using Avalonia.OpenGL;

namespace Vela.Rendering;

public sealed record BedTexture(byte[] Rgba, int Width, int Height);
/// <summary>The selected printer's bed style (bed STL model + logo texture). ModelFilename is the effective STL path
/// (Bed3D::update_model_offset tests it for "bbl-3dp-").</summary>
public sealed record BedStyle(PreparedU1BedStl? Model, string? ModelFilename, BedTexture? Texture);

// Prepare-view and preview plate. Without a printer bed model: a filled plate under the printable area with the source grid (thin
// lines every step, bold every fifth) and its outline. With one: the STL lit like a volume (hotbed shader = this view's gouraud
// program) in DEFAULT_MODEL_COLOR, no plate fill, the grid in LINE_TOP_SEL_COLOR and the printer's logo texture over the printable
// area. Drawn before the model.
// Seen from below (Bambu bottom = !Camera::is_looking_downward()): no bed model, plate fill or logo, the grid in LINE_BOTTOM_COLOR at
// 40 %, plate icons / numbers / names at a quarter of their alpha, drawn after the opaque scene without depth writes, so the
// model's underside shows through the plate.

/// <summary>What the plate draws for one camera direction. Bottom is Bambu's <c>!is_looking_downward()</c> (forward . Z &lt; 0 means
/// looking down), so a horizontal view also counts as from below.</summary>
internal readonly record struct BedView(bool Bottom)
{
    /// <summary>Bambu PartPlate::LINE_BOTTOM_COLOR alpha; the colour is SceneViewport.BedBottomLineColor.</summary>
    public const float BottomLineAlpha = .4f;
    /// <summary>printbed.fs non_svg_color with transparent_background: alpha * 0.25.</summary>
    public const float BottomControlOpacity = .25f;
    /// <summary>The camera's unit vector from the target toward the eye. NaN counts as from below, as the C++ comparison does.</summary>
    public static BedView ForCamera(Vector3 backward) => new(!(backward.Z > 0));
    public bool Model => !Bottom;
    public bool Fill => !Bottom;
    public bool Logo => !Bottom;
    public float ControlOpacity => Bottom ? BottomControlOpacity : 1f;
    /// <summary>Bambu draws the bed after the opaque objects. This viewport draws the top view's bed first (its plate fill and model
    /// write depth, so the order does not change that picture) and moves only the view from below after the opaque scene, where the
    /// order decides whether the grid lies over the model's underside.</summary>
    public bool AfterOpaqueScene => Bottom;
    /// <summary>From below nothing of the plate writes depth, so the toolpath presenter gets no bed to occlude with.</summary>
    public bool OccludeToolpaths => !Bottom;
}

public sealed partial class SceneViewport
{
    // Light theme: a grey plate a little darker than the background, darker grid lines. Dark theme: the same steps on Bambu's dark
    // canvas (0.329), the lines lighter than the plate.
    private static Vector3 PlateColor => DarkTheme ? new(.26f, .26f, .28f) : new(.80f, .80f, .80f);
    private static Vector3 ThinLineColor => DarkTheme ? new(.36f, .36f, .38f) : new(.66f, .66f, .66f);
    private static Vector3 BoldLineColor => DarkTheme ? new(.44f, .44f, .47f) : new(.52f, .52f, .52f);
    private static Vector3 OutlineColor => DarkTheme ? new(.54f, .54f, .57f) : new(.40f, .40f, .40f);
    // Lix Bed3D::DEFAULT_MODEL_COLOR and PartPlate::LINE_TOP_SEL_COLOR (light theme); dark theme: Bambu DEFAULT_MODEL_COLOR_DARK and
    // LINE_TOP_DARK_COLOR.
    private static Vector3 BedModelColor => DarkTheme ? new(.255f, .255f, .283f) : new(.3255f, .337f, .337f);
    private static Vector3 ModelGridColor => DarkTheme ? new(.431f, .431f, .463f) : new(.5294f, .5451f, .5333f);

    /// <summary>The app's dark mode. Every viewport changes its clear colour and rebuilds its plates with the dark colours.</summary>
    public static bool DarkTheme { get; private set; }
    private static event Action? DarkThemeChanged;

    public static void SetDarkTheme(bool dark)
    {
        if (DarkTheme == dark) return;
        DarkTheme = dark;
        DarkThemeChanged?.Invoke();
    }

    private (IReadOnlyList<Vector2>? Contour, IReadOnlyList<Vector2> Origins, int Selected, BedStyle? Style)? lastBedPlates;

    private void OnDarkThemeChanged()
    {
        if (lastBedPlates is { } last) SetBedPlates(last.Contour, last.Origins, last.Selected, last.Style);
        else RequestNextFrameRendering();
    }

    protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        DarkThemeChanged += OnDarkThemeChanged;
        if (lastBedPlates is { } last && bedBuiltDark != DarkTheme) SetBedPlates(last.Contour, last.Origins, last.Selected, last.Style);
    }

    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        DarkThemeChanged -= OnDarkThemeChanged;
        base.OnDetachedFromVisualTree(e);
    }

    private bool bedBuiltDark;
    // Bambu PartPlate::LINE_BOTTOM_COLOR rgb; its alpha is BedView.BottomLineAlpha.
    internal static readonly Vector3 BedBottomLineColor = new(.8f, .8f, .8f);
    private const float PlateZ = -.30f;
    private float[] bedTriangles = [], bedLines = [], bedBottomLines = [], bedModel = [], bedLogo = [];
    private BedTexture? bedTexture;
    private CameraBounds? bedModelBounds;
    // Every plate of the grid (PartPlateList::get_bounding_box: each plate's extended box), for the near/far planes.
    private CameraBounds? bedPlatesBounds;
    private bool bedDirty = true, bedTextureDirty = true;
    private int bedVertexArray, bedVertexBuffer, bedTriangleVertices, bedLineVertices;
    private int bedModelVertexArray, bedModelVertexBuffer, bedModelVertices, bedLogoVertexArray, bedLogoVertexBuffer, bedLogoVertices;
    private int bedTextureId, bedTextureProgram, bedTextureMatrixLocation = -1, bedTextureOpacityLocation = -1;
    private unsafe delegate* unmanaged<int, int, void> glBlendFunc;
    private unsafe delegate* unmanaged<int, void> glGenerateMipmap;

    /// <summary>The printable area of the plate (world mm, as printable_area lists it) and the printer's bed style. Null removes the plate.</summary>
    public void SetBedPlate(IReadOnlyList<Vector2>? contour, BedStyle? style = null) => SetBedPlates(contour, [Vector2.Zero], 0, style);

    // Lix PartPlate colours, light theme: an unselected plate's background (UNSELECT_COLOR) and grid (LINE_TOP_COLOR). Dark theme: Bambu
    // UNSELECT_DARK_COLOR / LINE_TOP_DARK_COLOR.
    private static Vector3 UnselectedPlateColor => DarkTheme ? new(.384f, .384f, .412f) : new(.82f, .82f, .82f);
    private static Vector3 UnselectedLineColor => DarkTheme ? new(.431f, .431f, .463f) : new(.89f, .89f, .89f);
    private Vector2[] bedPlateOrigins = [Vector2.Zero];
    private int bedSelectedPlate;

    /// <summary>The first vertex of a plate in the fills, in the grids and in the grids seen from below.</summary>
    internal readonly record struct PlateStart(int Fill, int Line, int BottomLine);
    // Per plate, then the ends, so that one plate can be drawn without the others; the drawn* fields go with what the GL buffers hold.
    private PlateStart[] bedPlateStarts = [], drawnPlateStarts = [];
    private int drawnSelectedPlate;

    /// <summary>The vertices of the plates shown: from the first to the second; both equal when none is.</summary>
    internal static (PlateStart From, PlateStart To) ShownPlateVertices(PlateStart[] starts, ShownPlates shown)
    {
        var plates = starts.Length - 1;
        if (plates < 1) return default;
        if (shown.IsAll) return (starts[0], starts[plates]);
        for (var plate = 0; plate < plates; plate++) if (shown.Includes(plate)) return (starts[plate], starts[plate + 1]);
        return default;
    }

    /// <summary>The plates of a multi-plate scene: the printable area at every plate origin (world offsets of the plate grid). The
    /// selected plate is drawn as the single plate above (bed model moved to it, logo); the others with Lix's unselected background
    /// and grid. With more than one plate each carries its number right of its front-right corner (a square of 16 * depth / 200 mm).</summary>
    public void SetBedPlates(IReadOnlyList<Vector2>? contour, IReadOnlyList<Vector2> origins, int selected, BedStyle? style = null)
    {
        ArgumentNullException.ThrowIfNull(origins);
        if (origins.Count == 0) origins = [Vector2.Zero];
        if (selected < 0 || selected >= origins.Count) selected = 0;
        lastBedPlates = (contour, origins, selected, style); bedBuiltDark = DarkTheme;
        var triangles = new List<float>(); var lines = new List<float>(); var bottomLines = new List<float>(); float[] model = [], logo = [];
        CameraBounds? stlBounds = null, platesBounds = null;
        var starts = new List<PlateStart>(origins.Count + 1);
        if (contour is { Count: >= 3 })
            for (var plate = 0; plate < origins.Count; plate++)
            {
                starts.Add(Written());
                var origin = origins[plate];
                var shifted = contour.Select(p => p + origin).ToArray();
                var points = shifted.Select(p => new PreparePoint(p.X, p.Y)).ToArray();
                var minimum = new PreparePoint(shifted.Min(p => p.X), shifted.Min(p => p.Y));
                var maximum = new PreparePoint(shifted.Max(p => p.X), shifted.Max(p => p.Y));
                var current = plate == selected;
                var extended = PlateExtendedBounds(minimum, maximum);
                platesBounds = platesBounds is { } all ? all.Merge(extended) : extended;
                if (current && style?.Model is { } stl)
                {
                    // Bed3D::update_model_offset: origin to the printable bounding box centre, z -0.41 + GROUND_Z.
                    var placement = PrepareBedModelPlacement.Calculate(new(stl.NativeSelectionId, style.ModelFilename, true), points,
                        new((minimum.X + maximum.X) / 2, (minimum.Y + maximum.Y) / 2));
                    if (placement.IsSuccess) (model, stlBounds) = BuildBedModel(stl, placement.Value!.Translation);
                }
                var hasModel = current && model.Length != 0;
                if (!hasModel)
                    for (var i = 1; i + 1 < shifted.Length; i++)
                        foreach (var p in new[] { shifted[0], shifted[i], shifted[i + 1] }) Add(triangles, new(p.X, p.Y, PlateZ), current ? PlateColor : UnselectedPlateColor);
                var grid = PreparePlateGeometry.Build(points, minimum);
                if (grid.IsSuccess)
                {
                    var thin = hasModel ? ModelGridColor : current ? ThinLineColor : UnselectedLineColor;
                    var bold = hasModel ? ModelGridColor : current ? BoldLineColor : UnselectedLineColor;
                    foreach (var line in grid.Value!.ThinLines) { Line(lines, line, thin); Line(bottomLines, line, BedBottomLineColor); }
                    foreach (var line in grid.Value.BoldLines) { Line(lines, line, bold); Line(bottomLines, line, BedBottomLineColor); }
                    foreach (var line in grid.Value.ContourLines) { Line(lines, line, hasModel ? ModelGridColor : OutlineColor); Line(bottomLines, line, BedBottomLineColor); }
                    if (current && style?.Texture is not null) logo = BuildLogo(grid.Value.LogoQuad.AsSpan());
                }
                else
                    for (var i = 0; i < shifted.Length; i++)     // not a rectangle: outline only, no source grid
                    {
                        var a = shifted[i]; var b = shifted[(i + 1) % shifted.Length];
                        Add(lines, new(a.X, a.Y, -.26f), OutlineColor); Add(lines, new(b.X, b.Y, -.26f), OutlineColor);
                        Add(bottomLines, new(a.X, a.Y, -.26f), BedBottomLineColor); Add(bottomLines, new(b.X, b.Y, -.26f), BedBottomLineColor);
                    }
            }
        starts.Add(Written());
        var texture = logo.Length == 0 ? null : style?.Texture;
        lock (paintGate)
        {
            bedTriangles = triangles.ToArray(); bedLines = lines.ToArray(); bedBottomLines = bottomLines.ToArray(); bedModel = model; bedLogo = logo; bedModelBounds = stlBounds; bedPlatesBounds = platesBounds;
            bedPlateOrigins = origins.ToArray(); bedSelectedPlate = selected; bedPlateStarts = starts.ToArray();
            if (!ReferenceEquals(texture, bedTexture)) { bedTexture = texture; bedTextureDirty = true; }
            bedDirty = true;
        }
        RequestNextFrameRendering();

        PlateStart Written() => new(triangles.Count / 6, lines.Count / 6, bottomLines.Count / 6);
        static void Add(List<float> target, Vector3 p, Vector3 c) { target.Add(p.X); target.Add(p.Y); target.Add(p.Z); target.Add(c.X); target.Add(c.Y); target.Add(c.Z); }
        static void Line(List<float> target, PrepareLineSegment line, Vector3 c)
        {
            Add(target, new((float)line.Start.X, (float)line.Start.Y, (float)line.Start.Z), c);
            Add(target, new((float)line.End.X, (float)line.End.Y, (float)line.End.Z), c);
        }
    }

    /// <summary>PartPlate::calc_bounding_boxes: the plate's printable box at z 0 merged with its grabber box (x centre +- 20 % of the
    /// width, the 6 % of the depth in front of it, z +- 0.5; GRABBER_X_FACTOR 0.20, GRABBER_Y_FACTOR 0.03, GRABBER_Z_VALUE 0.5).</summary>
    internal static CameraBounds PlateExtendedBounds(PreparePoint minimum, PreparePoint maximum)
    {
        var plate = new CameraBounds(new((float)minimum.X, (float)minimum.Y, 0), new((float)maximum.X, (float)maximum.Y, 0));
        var halfX = (maximum.X - minimum.X) * .20; var halfY = (maximum.Y - minimum.Y) * .03;
        var centerX = (minimum.X + maximum.X) / 2; var centerY = minimum.Y - halfY;
        return plate.Merge(new(new((float)(centerX - halfX), (float)(centerY - halfY), -.5f), new((float)(centerX + halfX), (float)(centerY + halfY), .5f)));
    }

    public (IReadOnlyList<Vector2> Origins, int Selected) BedPlates { get { lock (paintGate) return (bedPlateOrigins, bedSelectedPlate); } }

    private static (float[] Vertices, CameraBounds Bounds) BuildBedModel(PreparedU1BedStl stl, PrepareVertex translation)
    {
        var offset = new Vector3((float)translation.X, (float)translation.Y, (float)translation.Z);
        var source = stl.Vertices; var indices = stl.Indices;
        var vertices = new float[indices.Length * SceneGeometry.Stride];
        for (var i = 0; i < indices.Length; i++)
        {
            var v = source[(int)indices[i]]; var p = v.Position + offset; var o = i * SceneGeometry.Stride;
            vertices[o] = p.X; vertices[o + 1] = p.Y; vertices[o + 2] = p.Z;
            vertices[o + 3] = v.Normal.X; vertices[o + 4] = v.Normal.Y; vertices[o + 5] = v.Normal.Z;
            vertices[o + 6] = BedModelColor.X; vertices[o + 7] = BedModelColor.Y; vertices[o + 8] = BedModelColor.Z;
        }
        return (vertices, new(stl.Minimum + offset, stl.Maximum + offset));
    }

    /// <summary>Two triangles (position xyz, uv) over the quad of PartPlate::generate_logo_polygon.</summary>
    private static float[] BuildLogo(ReadOnlySpan<PrepareTextureVertex> quad)
    {
        if (quad.Length != 4) return [];
        var result = new float[6 * 5]; var o = 0;
        foreach (var i in new[] { 0, 1, 2, 0, 2, 3 })
        {
            var q = quad[i];
            result[o++] = (float)q.Position.X; result[o++] = (float)q.Position.Y; result[o++] = (float)q.Position.Z;
            result[o++] = (float)q.Uv.X; result[o++] = (float)q.Uv.Y;
        }
        return result;
    }

    /// <summary>The bed data drawn next frame (tests render it offscreen: the headless platform has no GL).</summary>
    internal (float[] Triangles, float[] Lines, float[] Model, float[] Logo, BedTexture? Texture, CameraBounds? ModelBounds) BedSnapshot()
    { lock (paintGate) return (bedTriangles, bedLines, bedModel, bedLogo, bedTexture, bedModelBounds); }

    /// <summary>The grid drawn from below next frame: the same segments as the top grid, all in LINE_BOTTOM_COLOR.</summary>
    internal float[] BedBottomLinesSnapshot() { lock (paintGate) return bedBottomLines; }

    internal PlateStart[] BedPlateStarts { get { lock (paintGate) return bedPlateStarts; } }

    private void InitBed(GlInterface gl, string prefix)
    {
        var vertexShader = gl.CreateShader(0x8B31);
        var fragmentShader = gl.CreateShader(0x8B30);
        try
        {
            // As Lix printbed.vs / printbed.fs (non-svg path, transparent_background 0). The texture is premultiplied, so blending with
            // (1, 1 - a) equals Lix's straight-alpha (a, 1 - a).
            var error = gl.CompileShaderAndGetError(vertexShader, prefix + """
                in vec3 position;
                in vec2 uv;
                uniform mat4 viewProjection;
                out vec2 texCoord;
                void main() { texCoord = uv; gl_Position = viewProjection * vec4(position, 1.0); }
                """);
            if (!string.IsNullOrEmpty(error)) throw new InvalidOperationException(error);
            error = gl.CompileShaderAndGetError(fragmentShader, prefix + """
                uniform sampler2D logo;
                uniform float opacity;
                in vec2 texCoord;
                out vec4 fragmentColor;
                void main() { fragmentColor = texture(logo, texCoord) * opacity; }
                """);
            if (!string.IsNullOrEmpty(error)) throw new InvalidOperationException(error);
            bedTextureProgram = gl.CreateProgram();
            gl.AttachShader(bedTextureProgram, vertexShader);
            gl.AttachShader(bedTextureProgram, fragmentShader);
            gl.BindAttribLocationString(bedTextureProgram, 0, "position");
            gl.BindAttribLocationString(bedTextureProgram, 1, "uv");
            error = gl.LinkProgramAndGetError(bedTextureProgram);
            if (!string.IsNullOrEmpty(error)) throw new InvalidOperationException(error);
        }
        finally { gl.DeleteShader(vertexShader); gl.DeleteShader(fragmentShader); }
        bedTextureMatrixLocation = gl.GetUniformLocationString(bedTextureProgram, "viewProjection");
        // premultiplied texels: scaling the whole texel scales its alpha (printbed.fs transparent_background)
        bedTextureOpacityLocation = gl.GetUniformLocationString(bedTextureProgram, "opacity");
        unsafe
        {
            glBlendFunc = (delegate* unmanaged<int, int, void>)gl.GetProcAddress("glBlendFunc");
            glGenerateMipmap = (delegate* unmanaged<int, void>)gl.GetProcAddress("glGenerateMipmap");
        }
    }

    private unsafe void UniformBedTextureOpacity(GlInterface gl, float opacity)
    {
        if (glUniform1f == null) glUniform1f = (delegate* unmanaged<int, float, void>)gl.GetProcAddress("glUniform1f");
        if (glUniform1f != null && bedTextureOpacityLocation >= 0) glUniform1f(bedTextureOpacityLocation, opacity);
    }

    private unsafe void RenderBed(GlInterface gl, Matrix4x4 matrix, Matrix4x4 view, BedView look)
    {
        if (flatProgram == 0 || assemblyView && !showToolpaths) return;
        gl.Disable(0x0BE2); // Opaque bed passes must not inherit the compositor's blending state.
        var shown = showToolpaths ? ShownPlates.All : PlatesShown;
        if (shown == ShownPlates.None) return;
        if (bedVertexArray == 0)
        {
            bedVertexArray = gl.GenVertexArray(); bedVertexBuffer = gl.GenBuffer();
            bedModelVertexArray = gl.GenVertexArray(); bedModelVertexBuffer = gl.GenBuffer();
            bedLogoVertexArray = gl.GenVertexArray(); bedLogoVertexBuffer = gl.GenBuffer();
            bedDirty = bedTextureDirty = true;
        }
        if (bedDirty)
        {
            float[] triangles, lines, bottomLines, model, logo;
            lock (paintGate)
            {
                triangles = bedTriangles; lines = bedLines; bottomLines = bedBottomLines; model = bedModel; logo = bedLogo; bedDirty = false;
                drawnPlateStarts = bedPlateStarts; drawnSelectedPlate = bedSelectedPlate;
            }
            var all = new float[triangles.Length + lines.Length + bottomLines.Length];
            triangles.CopyTo(all, 0); lines.CopyTo(all, triangles.Length); bottomLines.CopyTo(all, triangles.Length + lines.Length);
            gl.BindVertexArray(bedVertexArray); gl.BindBuffer(0x8892, bedVertexBuffer);
            fixed (float* pointer = all) gl.BufferData(0x8892, all.Length * sizeof(float), (nint)pointer, 0x88E4);
            bedTriangleVertices = triangles.Length / 6; bedLineVertices = lines.Length / 6;
            gl.BindVertexArray(bedModelVertexArray); gl.BindBuffer(0x8892, bedModelVertexBuffer);
            fixed (float* pointer = model) gl.BufferData(0x8892, model.Length * sizeof(float), (nint)pointer, 0x88E4);
            bedModelVertices = model.Length / SceneGeometry.Stride;
            gl.BindVertexArray(bedLogoVertexArray); gl.BindBuffer(0x8892, bedLogoVertexBuffer);
            fixed (float* pointer = logo) gl.BufferData(0x8892, logo.Length * sizeof(float), (nint)pointer, 0x88E4);
            bedLogoVertices = logo.Length / 5;
        }
        if (bedTextureDirty) UploadBedTexture(gl);
        var (from, to) = ShownPlateVertices(drawnPlateStarts, shown);
        if (look.Bottom) { RenderBedFromBelow(gl, matrix, from.BottomLine, to.BottomLine - from.BottomLine); return; }

        // Bed3D::render_model first (depth tested and written); the hotbed shader's lighting is the scene's. It and the logo are at the
        // selected plate.
        var selectedShown = shown.Includes(drawnSelectedPlate);
        if (selectedShown && bedModelVertices != 0 && program != 0)
        {
            gl.BindVertexArray(bedModelVertexArray); gl.BindBuffer(0x8892, bedModelVertexBuffer);
            BindSceneLayout(gl);
            gl.UseProgram(program);
            // A recreated GL program starts with alpha = 0. The bed is drawn before scene meshes,
            // so initialize its shared shader state here, including after a project tab is reattached.
            SetSceneUniforms(gl);
            gl.UniformMatrix4fv(matrixLocation, 1, false, &matrix);
            gl.UniformMatrix4fv(viewLocation, 1, false, &view);
            if (glUniform1i == null) glUniform1i = (delegate* unmanaged<int, int, void>)gl.GetProcAddress("glUniform1i");
            if (glUniform1i != null && highlightLocation >= 0) glUniform1i(highlightLocation, 0);
            gl.DrawArrays(0x0004, 0, bedModelVertices);
        }
        // Then the plate: fill, grid without depth writes, logo over the grid.
        gl.BindVertexArray(bedVertexArray); gl.BindBuffer(0x8892, bedVertexBuffer);
        if (to != from)
        {
            gl.VertexAttribPointer(0, 3, 0x1406, 0, 24, 0);
            gl.VertexAttribPointer(1, 3, 0x1406, 0, 24, 12);
            gl.EnableVertexAttribArray(0); gl.EnableVertexAttribArray(1);
            gl.UseProgram(flatProgram);
            gl.UniformMatrix4fv(flatMatrixLocation, 1, false, &matrix);
            if (to.Fill != from.Fill) gl.DrawArrays(0x0004, from.Fill, to.Fill - from.Fill);
            if (bedModelVertices != 0) gl.DepthMask(0);
            if (to.Line != from.Line) gl.DrawArrays(0x0001, bedTriangleVertices + from.Line, to.Line - from.Line);
        }
        if (selectedShown && bedLogoVertices != 0 && bedTextureId != 0 && bedTextureProgram != 0 && glBlendFunc != null)
        {
            gl.DepthMask(0);
            gl.Enable(0x0BE2); glBlendFunc(1, 0x0303);
            gl.BindVertexArray(bedLogoVertexArray); gl.BindBuffer(0x8892, bedLogoVertexBuffer);
            gl.VertexAttribPointer(0, 3, 0x1406, 0, 20, 0);
            gl.VertexAttribPointer(1, 2, 0x1406, 0, 20, 12);
            gl.EnableVertexAttribArray(0); gl.EnableVertexAttribArray(1);
            gl.UseProgram(bedTextureProgram);
            gl.UniformMatrix4fv(bedTextureMatrixLocation, 1, false, &matrix);
            UniformBedTextureOpacity(gl, 1);
            gl.ActiveTexture(0x84C0); gl.BindTexture(0x0DE1, bedTextureId);
            gl.DrawArrays(0x0004, 0, bedLogoVertices);
            gl.BindTexture(0x0DE1, 0);
            gl.Disable(0x0BE2);
        }
        gl.DepthMask(1);
    }

    /// <summary>The plate seen from below: only the grid, every line in LINE_BOTTOM_COLOR at 40 %, depth tested but not written,
    /// blended over what the opaque scene drew.</summary>
    private unsafe void RenderBedFromBelow(GlInterface gl, Matrix4x4 matrix, int first, int count)
    {
        if (count == 0) return;
        if (glBlendColor == null) glBlendColor = (delegate* unmanaged<float, float, float, float, void>)gl.GetProcAddress("glBlendColor");
        if (glBlendColor == null || glBlendFunc == null) return;
        gl.BindVertexArray(bedVertexArray); gl.BindBuffer(0x8892, bedVertexBuffer);
        gl.VertexAttribPointer(0, 3, 0x1406, 0, 24, 0);
        gl.VertexAttribPointer(1, 3, 0x1406, 0, 24, 12);
        gl.EnableVertexAttribArray(0); gl.EnableVertexAttribArray(1);
        gl.UseProgram(flatProgram);
        gl.UniformMatrix4fv(flatMatrixLocation, 1, false, &matrix);
        gl.DepthMask(0);
        // the flat program writes alpha 1: GL_CONSTANT_ALPHA / GL_ONE_MINUS_CONSTANT_ALPHA gives Bambu's (a, 1 - a) with a = 0.4
        gl.Enable(0x0BE2); glBlendColor(0, 0, 0, BedView.BottomLineAlpha); glBlendFunc(0x8003, 0x8004);
        gl.DrawArrays(0x0001, bedTriangleVertices + bedLineVertices + first, count);
        glBlendColor(0, 0, 0, 0); gl.Disable(0x0BE2);
        gl.DepthMask(1);
    }

    private unsafe void UploadBedTexture(GlInterface gl)
    {
        BedTexture? texture;
        lock (paintGate) { texture = bedTexture; bedTextureDirty = false; }
        if (bedTextureId != 0) { gl.DeleteTexture(bedTextureId); bedTextureId = 0; }
        if (texture is null || texture.Width <= 0 || texture.Height <= 0 || texture.Rgba.Length != texture.Width * texture.Height * 4) return;
        bedTextureId = gl.GenTexture();
        gl.ActiveTexture(0x84C0); gl.BindTexture(0x0DE1, bedTextureId);
        fixed (byte* pixels = texture.Rgba) gl.TexImage2D(0x0DE1, 0, 0x1908, texture.Width, texture.Height, 0, 0x1908, 0x1401, (nint)pixels);
        gl.TexParameteri(0x0DE1, 0x2802, 0x2901); gl.TexParameteri(0x0DE1, 0x2803, 0x2901);
        gl.TexParameteri(0x0DE1, 0x2800, 0x2601);
        if (glGenerateMipmap != null) { glGenerateMipmap(0x0DE1); gl.TexParameteri(0x0DE1, 0x2801, 0x2703); }
        else gl.TexParameteri(0x0DE1, 0x2801, 0x2601);
        gl.BindTexture(0x0DE1, 0);
    }

    private void ReleaseBed(GlInterface? gl)
    {
        if (gl is not null)
        {
            foreach (var buffer in new[] { bedVertexBuffer, bedModelVertexBuffer, bedLogoVertexBuffer }) if (buffer != 0) gl.DeleteBuffer(buffer);
            foreach (var array in new[] { bedVertexArray, bedModelVertexArray, bedLogoVertexArray }) if (array != 0) gl.DeleteVertexArray(array);
            if (bedTextureId != 0) gl.DeleteTexture(bedTextureId);
            if (bedTextureProgram != 0) gl.DeleteProgram(bedTextureProgram);
        }
        bedVertexArray = bedVertexBuffer = bedTriangleVertices = bedLineVertices = 0;
        bedModelVertexArray = bedModelVertexBuffer = bedModelVertices = bedLogoVertexArray = bedLogoVertexBuffer = bedLogoVertices = 0;
        bedTextureId = bedTextureProgram = 0; bedTextureMatrixLocation = bedTextureOpacityLocation = -1;
        unsafe { glBlendFunc = null; glGenerateMipmap = null; }
        bedDirty = bedTextureDirty = true;
    }
}
