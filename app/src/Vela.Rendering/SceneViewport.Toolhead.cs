using System.Numerics;
using Avalonia.OpenGL;
using Vela.Rendering.WebGpu;

namespace Vela.Rendering;

/// <summary>One record of the in-progress G-code line, nozzle path from <see cref="From"/> to <see cref="To"/> (the last one cut at the
/// head's position): an extrusion is a bead of <see cref="Width"/> x <see cref="Height"/> whose top is the nozzle height, else a thin line.</summary>
public readonly record struct ToolheadBead(Vector3 From, Vector3 To, float Width, float Height, bool Extrusion, Vector3 Color);

/// <summary>The in-progress G-code line of the player. The WebGPU preview draws it in its own pipeline: the enabled range ends at
/// libvgcode vertex <see cref="Vertex"/>, moved to <see cref="Fraction"/> of its line. The GLES fallback draws <see cref="Beads"/> itself.</summary>
public sealed record ToolheadTailDraw(long Vertex, float Fraction, ToolheadBead[] Beads);

/// <summary>The live print view's nozzle dot: an opaque ball centred on the nozzle tip in <see cref="Color"/> (the filament the record
/// prints with), <see cref="Diameter"/> mm across (the record's line width). Shown and hidden with the head it belongs to.</summary>
public readonly record struct NozzleDot(Vector3 Color, float Diameter);

// The simulated toolhead of the preview player: a cone (the nozzle, tip at the nozzle position, 2 mm high, base radius 2) under the body
// (56 x 103 x 131: 28 left and right of the nozzle, 66.3 in front (-Y), 36.7 behind), translucent, grey, red on a collision move. Built
// once at the origin = nozzle tip and translated by the scene shader's move offset.
// While the WebGPU toolpath layer presents, its frame covers this GL viewport, so the presenter draws the head and the in-progress
// move in its own pass, against the toolpaths' depth; GL draws them only for the native GLES preview.
public sealed partial class SceneViewport
{
    private sealed record ToolheadState(Vector3 Nozzle, Vector3 Color, float Alpha, NozzleDot? Dot = null);
    private ToolheadState? toolhead;
    private int toolheadShows, nozzleDotShows;
    internal int ToolheadShows => toolheadShows;
    internal int NozzleDotShows => nozzleDotShows;
    internal (Vector3 At, NozzleDot Dot)? NozzleDotShown => Volatile.Read(ref toolhead) is { Dot: { } dot } state ? (state.Nozzle, dot) : null;
    private int dotVertexArray, dotVertexBuffer, dotVertices;
    private NozzleDot dotBuilt = new(new(-1), -1);
    public const int NozzleDotSlices = 16, NozzleDotStacks = 8;
    private ToolheadTailDraw? toolheadTail;
    private Vector3 toolheadBuiltColor = new(-1);
    private int toolheadVertexArray, toolheadVertexBuffer, toolheadSolidVertices;
    private int beadVertexArray, beadVertexBuffer, beadCapacity;
    private float[] beadVertices = [];

    /// <summary>Shows the simulated toolhead with its nozzle tip at <paramref name="nozzle"/> in <paramref name="color"/> at
    /// <paramref name="alpha"/> opacity; null hides it. <paramref name="dot"/> adds the opaque nozzle dot at the tip; it goes with the
    /// head (one state, so the two never show apart for a frame). Drawn in the preview only.</summary>
    public void SetToolhead(Vector3? nozzle, Vector3 color, float alpha, NozzleDot? dot = null)
    {
        if (dot is { } d && !(float.IsFinite(d.Diameter) && d.Diameter > 0)) dot = null;
        var next = nozzle is { } at ? new ToolheadState(at, color, Math.Clamp(alpha, 0, 1), dot) : null;
        if (Volatile.Read(ref toolhead) == next) return;
        Volatile.Write(ref toolhead, next);
        if (next is not null) toolheadShows++;
        if (next?.Dot is not null) nozzleDotShows++;
        toolpathPresenter?.SetToolhead(next?.Nozzle, color, next?.Alpha ?? 0, next?.Dot);
        RequestNextFrameRendering();
    }

    // The live print view's resume marker at the predicted resume point: a solid theme-orange dot with a light outline and a slow
    // breathing orange halo, flat on the point, unlit, drawn over everything (no toolpath, part or head hides it)
    private sealed record MarkerState(Vector3 At, float Phase);
    private MarkerState? marker;
    private int markerVertexArray, markerVertexBuffer;
    private float[] markerVertexData = [];
    public const float MarkerDiameter = 5, MarkerOutlineWidth = 0.6f;
    /// <summary>The halo ring: its width (mm), its outer radius from <see cref="MarkerHaloInnerReach"/> (breath in) to
    /// <see cref="MarkerHaloOuterReach"/> (breath out), its opacity from <see cref="MarkerHaloStrongest"/> to <see
    /// cref="MarkerHaloFaintest"/>.</summary>
    public const float MarkerHaloWidth = 0.8f, MarkerHaloInnerReach = 3.9f, MarkerHaloOuterReach = 5.2f, MarkerHaloStrongest = .55f, MarkerHaloFaintest = .15f;
    public const double MarkerHaloPeriodSeconds = 1.8;
    /// <summary>The dot's colour: the app's theme orange (#FF6B1C); the outline's: near white.</summary>
    public static readonly Vector3 MarkerColor = new(1f, 0x6B / 255f, 0x1C / 255f), MarkerOutlineColor = new(.97f, .97f, .97f);

    internal (Vector3 At, float Phase)? MarkerShown => Volatile.Read(ref marker) is { } m ? (m.At, m.Phase) : null;

    /// <summary>The resume marker centred on <paramref name="at"/>, its halo at <paramref name="haloPhase"/> of a breath (0..1, <see
    /// cref="MarkerRings"/>);
    /// null removes it. Drawn in the preview only, by the presenter while it presents.</summary>
    public void SetMarker(Vector3? at, float haloPhase)
    {
        var phase = float.IsFinite(haloPhase) ? haloPhase - MathF.Floor(haloPhase) : 0;
        var next = at is { } point ? new MarkerState(point, phase) : null;
        if (Volatile.Read(ref marker) == next) return;
        Volatile.Write(ref marker, next);
        toolpathPresenter?.SetMarker(next?.At, next is null ? [] : MarkerRings(next.Phase));
        RequestNextFrameRendering();
    }

    /// <summary>The marker's rings in drawing order: the breathing halo (<paramref name="haloPhase"/> 0: drawn in and strongest,
    /// 0.5: out and faintest, a cosine between), the light outline, the solid dot.</summary>
    public static MarkerRing[] MarkerRings(float haloPhase)
    {
        var breath = (1 - MathF.Cos(2 * MathF.PI * haloPhase)) / 2;
        var haloOuter = MarkerHaloInnerReach + (MarkerHaloOuterReach - MarkerHaloInnerReach) * breath;
        const float dot = MarkerDiameter / 2;
        return
        [
            new(haloOuter - MarkerHaloWidth, haloOuter, MarkerColor, MarkerHaloStrongest + (MarkerHaloFaintest - MarkerHaloStrongest) * breath),
            new(dot, dot + MarkerOutlineWidth, MarkerOutlineColor, 1),
            new(0, dot, MarkerColor, 1),
        ];
    }

    public const int MarkerRingStride = 6;

    public static float[] BuildMarkerRingGeometry(MarkerRing ring, Vector3 center)
    {
        var points = ring.Triangles();
        var data = new float[points.Length * MarkerRingStride];
        for (var i = 0; i < points.Length; i++)
        {
            var at = i * MarkerRingStride;
            var p = points[i] + center;
            data[at] = p.X; data[at + 1] = p.Y; data[at + 2] = p.Z;
            data[at + 3] = ring.Color.X; data[at + 4] = ring.Color.Y; data[at + 5] = ring.Color.Z;
        }
        return data;
    }

    /// <summary>The nozzle dot: a ball of <paramref name="diameter"/> centred on the origin in one colour, SceneGeometry layout,
    /// outward wound.</summary>
    public static float[] BuildNozzleDotGeometry(Vector3 color, float diameter)
    {
        var data = new List<float>(NozzleDotSlices * NozzleDotStacks * 6 * SceneGeometry.Stride);
        var r = diameter / 2;
        static Vector3 N(int slice, int stack)
        {
            float theta = MathF.PI * stack / NozzleDotStacks, phi = 2 * MathF.PI * slice / NozzleDotSlices;
            return new(MathF.Sin(theta) * MathF.Cos(phi), MathF.Sin(theta) * MathF.Sin(phi), MathF.Cos(theta));
        }
        void Vertex(Vector3 n) { var p = n * r; data.Add(p.X); data.Add(p.Y); data.Add(p.Z); data.Add(n.X); data.Add(n.Y); data.Add(n.Z); data.Add(color.X); data.Add(color.Y); data.Add(color.Z); }
        for (var stack = 0; stack < NozzleDotStacks; stack++)
            for (var slice = 0; slice < NozzleDotSlices; slice++)
            {
                Vector3 a = N(slice, stack), b = N(slice, stack + 1), c = N(slice + 1, stack + 1), d = N(slice + 1, stack);
                if (stack > 0) { Vertex(a); Vertex(b); Vertex(d); }
                if (stack < NozzleDotStacks - 1) { Vertex(d); Vertex(b); Vertex(c); }
            }
        return data.ToArray();
    }

    public void SetToolheadTail(ToolheadTailDraw? tail)
    {
        var current = Volatile.Read(ref toolheadTail);
        if (current == tail || (current is not null && tail is not null && current.Vertex == tail.Vertex && current.Fraction == tail.Fraction
            && current.Beads.AsSpan().SequenceEqual(tail.Beads))) return;
        Volatile.Write(ref toolheadTail, tail);
        toolpathPresenter?.SetPlaybackTail(tail?.Vertex ?? -1, tail?.Fraction ?? 0);
        RequestNextFrameRendering();
    }

    public static float[] BuildToolheadGeometry(Vector3 color)
    {
        var data = new List<float>();
        void Vertex(Vector3 p, Vector3 n) { data.Add(p.X); data.Add(p.Y); data.Add(p.Z); data.Add(n.X); data.Add(n.Y); data.Add(n.Z); data.Add(color.X); data.Add(color.Y); data.Add(color.Z); }
        void Triangle(Vector3 a, Vector3 b, Vector3 c)
        {
            var n = Vector3.Normalize(Vector3.Cross(b - a, c - a));
            Vertex(a, n); Vertex(b, n); Vertex(c, n);
        }
        const int segments = 24; const float radius = 2, cone = 2;
        for (var i = 0; i < segments; i++)
        {
            var a0 = 2 * MathF.PI * i / segments; var a1 = 2 * MathF.PI * (i + 1) / segments;
            Triangle(Vector3.Zero, new(radius * MathF.Cos(a1), radius * MathF.Sin(a1), cone), new(radius * MathF.Cos(a0), radius * MathF.Sin(a0), cone));
        }
        AddBox(new(-28, -66.3f, cone), new(28, 36.7f, 133), (a, b, c) => Triangle(a, b, c));
        return data.ToArray();
    }

    private static void AddBox(Vector3 lo, Vector3 hi, Action<Vector3, Vector3, Vector3> triangle)
    {
        Vector3 P(int x, int y, int z) => new(x == 0 ? lo.X : hi.X, y == 0 ? lo.Y : hi.Y, z == 0 ? lo.Z : hi.Z);
        void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d) { triangle(a, b, c); triangle(a, c, d); }
        Quad(P(0, 0, 0), P(0, 1, 0), P(1, 1, 0), P(1, 0, 0));
        Quad(P(0, 0, 1), P(1, 0, 1), P(1, 1, 1), P(0, 1, 1));
        Quad(P(0, 0, 0), P(1, 0, 0), P(1, 0, 1), P(0, 0, 1));
        Quad(P(0, 1, 0), P(0, 1, 1), P(1, 1, 1), P(1, 1, 0));
        Quad(P(0, 0, 0), P(0, 0, 1), P(0, 1, 1), P(0, 1, 0));
        Quad(P(1, 0, 0), P(1, 1, 0), P(1, 1, 1), P(1, 0, 1));
    }

    internal const float TravelBeadSize = 0.1f;
    internal const int BeadVerticesPerSegment = 36;

    internal static int BuildBeadGeometry(ReadOnlySpan<ToolheadBead> beads, ref float[] buffer)
    {
        var needed = beads.Length * BeadVerticesPerSegment * SceneGeometry.Stride;
        if (buffer.Length < needed) buffer = new float[Math.Max(needed, 2 * buffer.Length)];
        var data = buffer;
        var at = 0;
        foreach (var bead in beads)
        {
            var d = bead.To - bead.From;
            var length = d.Length();
            var along = length > 1e-5f ? d / length : Vector3.UnitX;
            var side = Vector3.Cross(along, Vector3.UnitZ);
            side = side.LengthSquared() > 1e-8f ? Vector3.Normalize(side) : Vector3.UnitY;
            var up = Vector3.Normalize(Vector3.Cross(side, along));
            float halfWidth, top, bottom;
            if (bead.Extrusion && bead.Width > 0 && bead.Height > 0) { halfWidth = bead.Width / 2; top = 0; bottom = -bead.Height; }
            else { halfWidth = TravelBeadSize / 2; top = TravelBeadSize / 2; bottom = -TravelBeadSize / 2; }
            var color = bead.Color;
            Vector3 C(int end, int s, int z) => (end == 0 ? bead.From : bead.To) + (s == 0 ? -halfWidth : halfWidth) * side + (z == 0 ? bottom : top) * up;
            void Vertex(Vector3 p, Vector3 n)
            {
                data[at++] = p.X; data[at++] = p.Y; data[at++] = p.Z; data[at++] = n.X; data[at++] = n.Y; data[at++] = n.Z;
                data[at++] = color.X; data[at++] = color.Y; data[at++] = color.Z;
            }
            void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 e, Vector3 n) { Vertex(a, n); Vertex(b, n); Vertex(c, n); Vertex(a, n); Vertex(c, n); Vertex(e, n); }
            Quad(C(0, 0, 1), C(0, 1, 1), C(1, 1, 1), C(1, 0, 1), up);
            Quad(C(0, 0, 0), C(1, 0, 0), C(1, 1, 0), C(0, 1, 0), -up);
            Quad(C(0, 0, 0), C(0, 0, 1), C(1, 0, 1), C(1, 0, 0), -side);
            Quad(C(0, 1, 0), C(1, 1, 0), C(1, 1, 1), C(0, 1, 1), side);
            Quad(C(0, 0, 0), C(0, 1, 0), C(0, 1, 1), C(0, 0, 1), -along);
            Quad(C(1, 0, 0), C(1, 0, 1), C(1, 1, 1), C(1, 1, 0), along);
        }
        return at / SceneGeometry.Stride;
    }

    /// <summary>The player's in-progress move and head over the native GLES preview. Every GL state set here is the one the
    /// frame had before (depth test on Less-or-equal, depth writes on, blending off, scene uniforms at their defaults); the
    /// frame unbinds the program, vertex array and buffer after it.</summary>
    private unsafe void RenderToolhead(GlInterface gl, Matrix4x4 matrix, Matrix4x4 view, bool presenting)
    {
        // the WebGPU presenter draws both in its own pass (its frame covers this viewport)
        if (presenting || program == 0) return;
        var state = Volatile.Read(ref toolhead);
        var tail = Volatile.Read(ref toolheadTail);
        var disc = Volatile.Read(ref marker);
        if (state is null && tail is null && disc is null) return;
        gl.UseProgram(program);
        gl.UniformMatrix4fv(matrixLocation, 1, false, &matrix);
        gl.UniformMatrix4fv(viewLocation, 1, false, &view);
        SetSceneUniforms(gl);
        if (glBlendFunc == null) glBlendFunc = (delegate* unmanaged<int, int, void>)gl.GetProcAddress("glBlendFunc");
        if (glUniform1i == null) glUniform1i = (delegate* unmanaged<int, int, void>)gl.GetProcAddress("glUniform1i");
        if (glUniform1i != null && highlightLocation >= 0) glUniform1i(highlightLocation, 0);
        gl.Enable(0x0B71); gl.DepthFunc(0x0203); gl.DepthMask(1);
        if (tail is { Beads.Length: > 0 })
        {
            var count = BuildBeadGeometry(tail.Beads, ref beadVertices);
            if (beadVertexArray == 0) { beadVertexArray = gl.GenVertexArray(); beadVertexBuffer = gl.GenBuffer(); beadCapacity = 0; }
            gl.BindVertexArray(beadVertexArray);
            gl.BindBuffer(0x8892, beadVertexBuffer);
            var bytes = (nint)count * SceneGeometry.Stride * sizeof(float);
            fixed (float* pointer = beadVertices)
            {
                // one dynamic buffer: reallocated only when it grows, else rewritten in place
                if (bytes > beadCapacity) { beadCapacity = (int)Math.Max(bytes, 2L * beadCapacity); gl.BufferData(0x8892, beadCapacity, 0, 0x88E8); }
                if (glBufferSubData == null) glBufferSubData = (delegate* unmanaged<int, nint, nint, void*, void>)gl.GetProcAddress("glBufferSubData");
                if (glBufferSubData != null) glBufferSubData(0x8892, 0, bytes, pointer);
                else gl.BufferData(0x8892, bytes, (nint)pointer, 0x88E8);
            }
            BindSceneLayout(gl);
            gl.DrawArrays(0x0004, 0, count);
        }
        if (state is { Dot: { } dot })
        {
            if (dotVertexArray == 0 || dotBuilt != dot)
            {
                var vertices = BuildNozzleDotGeometry(dot.Color, dot.Diameter);
                if (dotVertexArray == 0) { dotVertexArray = gl.GenVertexArray(); dotVertexBuffer = gl.GenBuffer(); }
                gl.BindVertexArray(dotVertexArray);
                gl.BindBuffer(0x8892, dotVertexBuffer);
                fixed (float* pointer = vertices) gl.BufferData(0x8892, (nint)vertices.Length * sizeof(float), (nint)pointer, 0x88E4);
                dotVertices = vertices.Length / SceneGeometry.Stride; dotBuilt = dot;
            }
            gl.BindVertexArray(dotVertexArray);
            gl.BindBuffer(0x8892, dotVertexBuffer);
            BindSceneLayout(gl);
            UniformMoveOffset(state.Nozzle);
            gl.DrawArrays(0x0004, 0, dotVertices);
            UniformMoveOffset(Vector3.Zero);
        }
        if (state is not null)
        {
            if (toolheadVertexArray == 0 || toolheadBuiltColor != state.Color)
            {
                // rebuilt when the colour changes (grey / red on a collision move): a few hundred vertices
                var vertices = BuildToolheadGeometry(state.Color);
                if (toolheadVertexArray == 0) { toolheadVertexArray = gl.GenVertexArray(); toolheadVertexBuffer = gl.GenBuffer(); }
                gl.BindVertexArray(toolheadVertexArray);
                gl.BindBuffer(0x8892, toolheadVertexBuffer);
                fixed (float* pointer = vertices) gl.BufferData(0x8892, (nint)vertices.Length * sizeof(float), (nint)pointer, 0x88E4);
                toolheadSolidVertices = vertices.Length / SceneGeometry.Stride; toolheadBuiltColor = state.Color;
            }
            gl.BindVertexArray(toolheadVertexArray);
            gl.BindBuffer(0x8892, toolheadVertexBuffer);
            BindSceneLayout(gl);
            // translucent after everything opaque, depth tested: its nearest surface only (DrawNearestSurface)
            gl.Enable(0x0BE2); if (glBlendFunc != null) glBlendFunc(0x0302, 0x0303);
            UniformMoveOffset(state.Nozzle);
            if (glUniform1f != null && alphaLocation >= 0) glUniform1f(alphaLocation, state.Alpha);
            DrawNearestSurface(gl, toolheadSolidVertices);
            UniformMoveOffset(Vector3.Zero);
            if (glUniform1f != null && alphaLocation >= 0) glUniform1f(alphaLocation, 1);
            gl.DepthMask(1);
            gl.Disable(0x0BE2);
        }
        if (disc is not null && flatProgram != 0)
        {
            // the resume marker: unlit (the flat program, as the WebGPU marker), halo, outline and dot blended in that order over everything
            // (depth test and writes off), each ring's opacity as the constant blend alpha; the rings are rebuilt as the halo breathes. Last in
            // the frame's toolhead pass: the frame unbinds the program after it.
            if (glBlendColor == null) glBlendColor = (delegate* unmanaged<float, float, float, float, void>)gl.GetProcAddress("glBlendColor");
            var rings = MarkerRings(disc.Phase);
            if (markerVertexArray == 0) { markerVertexArray = gl.GenVertexArray(); markerVertexBuffer = gl.GenBuffer(); }
            gl.BindVertexArray(markerVertexArray);
            gl.BindBuffer(0x8892, markerVertexBuffer);
            var parts = rings.Select(ring => BuildMarkerRingGeometry(ring, disc.At)).ToArray();
            var total = parts.Sum(p => p.Length);
            if (markerVertexData.Length < total) markerVertexData = new float[total];
            var offset = 0;
            foreach (var part in parts) { part.CopyTo(markerVertexData, offset); offset += part.Length; }
            fixed (float* pointer = markerVertexData) gl.BufferData(0x8892, (nint)total * sizeof(float), (nint)pointer, 0x88E8);
            gl.VertexAttribPointer(0, 3, 0x1406, 0, MarkerRingStride * sizeof(float), 0);
            gl.VertexAttribPointer(1, 3, 0x1406, 0, MarkerRingStride * sizeof(float), 3 * sizeof(float));
            gl.EnableVertexAttribArray(0); gl.EnableVertexAttribArray(1);
            gl.UseProgram(flatProgram);
            gl.UniformMatrix4fv(flatMatrixLocation, 1, false, &matrix);
            gl.Disable(0x0B71); gl.DepthMask(0);
            gl.Enable(0x0BE2);
            var first = 0;
            for (var i = 0; i < rings.Length; i++)
            {
                var count = parts[i].Length / MarkerRingStride;
                // CONSTANT_ALPHA / ONE_MINUS_CONSTANT_ALPHA: the flat program writes alpha 1
                if (glBlendColor != null && glBlendFunc != null) { glBlendColor(0, 0, 0, rings[i].Alpha); glBlendFunc(0x8003, 0x8004); }
                else if (rings[i].Alpha < 1) { first += count; continue; }
                gl.DrawArrays(0x0004, first, count);
                first += count;
            }
            if (glBlendColor != null) glBlendColor(0, 0, 0, 0);
            gl.Enable(0x0B71); gl.DepthMask(1);
            gl.Disable(0x0BE2);
        }
    }

    private unsafe delegate* unmanaged<int, nint, nint, void*, void> glBufferSubData;
    private unsafe delegate* unmanaged<float, float, float, float, void> glBlendColor;
    private unsafe delegate* unmanaged<byte, byte, byte, byte, void> glColorMask;

    /// <summary>Draws the bound triangles blended, showing only their nearest surface: a depth-only pass first, then the colour pass on
    /// Less-or-equal (the frame's depth function). Without it a translucent closed mesh drawn with no depth writes and no culling showed
    /// its far walls through the near faces, cut along their diagonals. Leaves depth writes on, with the mesh's depth written.</summary>
    private unsafe void DrawNearestSurface(GlInterface gl, int vertexCount, int first = 0)
    {
        if (glColorMask == null) glColorMask = (delegate* unmanaged<byte, byte, byte, byte, void>)gl.GetProcAddress("glColorMask");
        gl.DepthMask(1);
        if (glColorMask != null)
        {
            glColorMask(0, 0, 0, 0);
            gl.DrawArrays(0x0004, first, vertexCount);
            glColorMask(1, 1, 1, 1);
        }
        gl.DrawArrays(0x0004, first, vertexCount);
    }

    private void ReleaseToolhead(GlInterface? gl)
    {
        if (gl is not null)
        {
            if (toolheadVertexBuffer != 0) gl.DeleteBuffer(toolheadVertexBuffer);
            if (toolheadVertexArray != 0) gl.DeleteVertexArray(toolheadVertexArray);
            if (beadVertexBuffer != 0) gl.DeleteBuffer(beadVertexBuffer);
            if (beadVertexArray != 0) gl.DeleteVertexArray(beadVertexArray);
            if (markerVertexBuffer != 0) gl.DeleteBuffer(markerVertexBuffer);
            if (markerVertexArray != 0) gl.DeleteVertexArray(markerVertexArray);
            if (dotVertexBuffer != 0) gl.DeleteBuffer(dotVertexBuffer);
            if (dotVertexArray != 0) gl.DeleteVertexArray(dotVertexArray);
        }
        dotVertexArray = dotVertexBuffer = dotVertices = 0; dotBuilt = new(new(-1), -1);
        toolheadVertexArray = toolheadVertexBuffer = toolheadSolidVertices = 0;
        beadVertexArray = beadVertexBuffer = beadCapacity = 0;
        markerVertexArray = markerVertexBuffer = 0;
        toolheadBuiltColor = new(-1);
        unsafe { glBufferSubData = null; glColorMask = null; glBlendColor = null; }
    }
}
