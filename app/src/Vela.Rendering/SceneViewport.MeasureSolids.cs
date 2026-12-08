using System.Numerics;
using Avalonia.OpenGL;

namespace Vela.Rendering;

/// <summary>The measure tool's 3D features: world triangles (position, normal, colour; 9 floats per vertex) drawn lit with depth
/// test and no blending, as Bambu GLGizmoMeasure::on_render through render_glmodel (gouraud_light with an emission factor: 0.25,
/// hovered 0.5). Its own small program, so the scene shaders stay as they are (SceneShadersTests).</summary>
public sealed partial class SceneViewport
{
    private float[] measureSolidNormal = [], measureSolidHovered = [];
    private bool measureSolidDirty;
    private int measureSolidArray, measureSolidBuffer, measureSolidProgram, measureSolidViewProjection = -1, measureSolidView = -1, measureSolidEmission = -1;
    private bool measureSolidUnavailable;

    public void SetMeasureSolids(float[] normal, float[] hovered)
    {
        lock (paintGate) { measureSolidNormal = normal; measureSolidHovered = hovered; measureSolidDirty = true; }
        RequestNextFrameRendering();
    }

    public int MeasureSolidVertexCount { get { lock (paintGate) return (measureSolidNormal.Length + measureSolidHovered.Length) / 9; } }

    // Lix / Bambu gouraud_light (the scene shader's lighting): ambient 0.3, top 0.48, front 0.18, specular 0.075 ^ 20, plus the emission
    // factor on the diffuse term.
    private const string MeasureSolidVertexSource = """
        in vec3 position;
        in vec3 normal;
        in vec3 color;
        uniform mat4 viewProjection;
        uniform mat4 view;
        out vec3 eyeNormal;
        out vec3 eyePosition;
        out vec3 materialColor;
        void main() {
            eyeNormal = mat3(view) * normal;
            eyePosition = (view * vec4(position, 1.0)).xyz;
            materialColor = color;
            gl_Position = viewProjection * vec4(position, 1.0);
        }
        """;
    private const string MeasureSolidFragmentSource = """
        const vec3 LIGHT_TOP_DIR = vec3(-0.4574957, 0.4574957, 0.7624929);
        const vec3 LIGHT_FRONT_DIR = vec3(0.6985074, 0.1397015, 0.6985074);
        in vec3 eyeNormal;
        in vec3 eyePosition;
        in vec3 materialColor;
        uniform float emission;
        out vec4 fragmentColor;
        void main() {
            vec3 n = normalize(eyeNormal);
            if (!gl_FrontFacing) n = -n;
            float diffuse = 0.3 + 0.48 * max(dot(n, LIGHT_TOP_DIR), 0.0) + 0.18 * max(dot(n, LIGHT_FRONT_DIR), 0.0);
            float specular = 0.075 * pow(max(dot(-normalize(eyePosition), reflect(-LIGHT_TOP_DIR, n)), 0.0), 20.0);
            fragmentColor = vec4(vec3(specular) + materialColor * (diffuse + emission), 1.0);
        }
        """;

    private bool EnsureMeasureSolidProgram(GlInterface gl)
    {
        if (measureSolidProgram != 0) return true;
        if (measureSolidUnavailable) return false;
        var vertexShader = gl.CreateShader(0x8B31); var fragmentShader = gl.CreateShader(0x8B30);
        try
        {
            var error = gl.CompileShaderAndGetError(vertexShader, shaderPrefix + MeasureSolidVertexSource);
            if (string.IsNullOrEmpty(error)) error = gl.CompileShaderAndGetError(fragmentShader, shaderPrefix + MeasureSolidFragmentSource);
            var built = 0;
            if (string.IsNullOrEmpty(error))
            {
                built = gl.CreateProgram();
                gl.AttachShader(built, vertexShader); gl.AttachShader(built, fragmentShader);
                gl.BindAttribLocationString(built, 0, "position");
                gl.BindAttribLocationString(built, 1, "normal");
                gl.BindAttribLocationString(built, 2, "color");
                error = gl.LinkProgramAndGetError(built);
            }
            if (!string.IsNullOrEmpty(error))
            {
                if (built != 0) gl.DeleteProgram(built);
                measureSolidUnavailable = true;
                DiagnoseOnce("measure-solid-shader", () => "measure feature shader refused: " + error);
                return false;
            }
            measureSolidProgram = built;
            measureSolidViewProjection = gl.GetUniformLocationString(built, "viewProjection");
            measureSolidView = gl.GetUniformLocationString(built, "view");
            measureSolidEmission = gl.GetUniformLocationString(built, "emission");
            return true;
        }
        finally { gl.DeleteShader(vertexShader); gl.DeleteShader(fragmentShader); }
    }

    private unsafe void RenderMeasureSolids(GlInterface gl, Matrix4x4 matrix, Matrix4x4 view)
    {
        float[] normal, hovered; bool upload;
        lock (paintGate) { normal = measureSolidNormal; hovered = measureSolidHovered; upload = measureSolidDirty; measureSolidDirty = false; }
        if (normal.Length + hovered.Length == 0 && measureSolidArray == 0) return;
        if (!EnsureMeasureSolidProgram(gl)) return;
        if (measureSolidArray == 0) { measureSolidArray = gl.GenVertexArray(); measureSolidBuffer = gl.GenBuffer(); upload = true; }
        gl.BindVertexArray(measureSolidArray); gl.BindBuffer(0x8892, measureSolidBuffer);
        if (upload)
        {
            var all = new float[normal.Length + hovered.Length];
            normal.CopyTo(all, 0); hovered.CopyTo(all, normal.Length);
            fixed (float* p = all) gl.BufferData(0x8892, all.Length * sizeof(float), (nint)p, 0x88E8);
        }
        int first = normal.Length / 9, second = hovered.Length / 9;
        if (first + second == 0) return;
        gl.VertexAttribPointer(0, 3, 0x1406, 0, 36, 0); gl.VertexAttribPointer(1, 3, 0x1406, 0, 36, 12); gl.VertexAttribPointer(2, 3, 0x1406, 0, 36, 24);
        gl.EnableVertexAttribArray(0); gl.EnableVertexAttribArray(1); gl.EnableVertexAttribArray(2);
        gl.UseProgram(measureSolidProgram);
        gl.UniformMatrix4fv(measureSolidViewProjection, 1, false, &matrix);
        gl.UniformMatrix4fv(measureSolidView, 1, false, &view);
        if (glUniform1f == null) glUniform1f = (delegate* unmanaged<int, float, void>)gl.GetProcAddress("glUniform1f");
        gl.Enable(0x0B71); gl.DepthMask(1); gl.Disable(0x0BE2);
        // The measured volumes are the selected ones and are drawn lifted by SelectedLift; the solids take the same lift, so a filled plane
        // stays 0.05 mm above its facets as in Bambu instead of losing the depth test to the lifted faces.
        var lifted = glPolygonOffset != null;
        if (lifted) { gl.Enable(0x8037); glPolygonOffset(SelectedLift.Factor, SelectedLift.Units); }
        try
        {
            if (first > 0) { if (glUniform1f != null && measureSolidEmission >= 0) glUniform1f(measureSolidEmission, 0.25f); gl.DrawArrays(0x0004, 0, first); }
            if (second > 0) { if (glUniform1f != null && measureSolidEmission >= 0) glUniform1f(measureSolidEmission, 0.5f); gl.DrawArrays(0x0004, first, second); }
        }
        finally { if (lifted) { glPolygonOffset(0, 0); gl.Disable(0x8037); } }
    }

    private void ReleaseMeasureSolids(GlInterface? gl)
    {
        if (gl is not null)
        {
            if (measureSolidBuffer != 0) gl.DeleteBuffer(measureSolidBuffer);
            if (measureSolidArray != 0) gl.DeleteVertexArray(measureSolidArray);
            if (measureSolidProgram != 0) gl.DeleteProgram(measureSolidProgram);
        }
        measureSolidArray = measureSolidBuffer = measureSolidProgram = 0;
        measureSolidViewProjection = measureSolidView = measureSolidEmission = -1;
        measureSolidUnavailable = false;
        lock (paintGate) measureSolidDirty = true;
    }
}
