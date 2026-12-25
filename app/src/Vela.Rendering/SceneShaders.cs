using System.Text;

namespace Vela.Rendering;

/// <summary>The scene program's GLSL (without the #version prefix). The decal preview is compiled only with
/// <see cref="DecalPreviewDefine"/>: without it both stages are, character for character, the earlier shaders (the vertex stage
/// with the normal matrix as the cofactor), so a driver that refuses the preview part still draws the scene.</summary>
internal static class SceneShaders
{
    internal const string DecalPreviewDefine = "#define DECAL_PREVIEW 1\n";

    // As Lix gouraud.vs / gouraud.fs: face normal from the geometry, lights fixed in eye space - top light 0.8 x 0.6 diffuse,
    // 0.125 x 0.6 specular (shininess 20), front light 0.3 x 0.6 diffuse, ambient 0.3; colour = specular + base x diffuse. Lix culls
    // back faces of closed volumes; this view also shows open shells, so a back face is lit with its normal turned toward the viewer.
    internal const string Vertex = """
        in vec3 position;
        in vec3 normal;
        in vec3 color;
        uniform mat4 viewProjection;
        uniform mat4 view;
        uniform mat4 transformPreview;
        uniform int highlight;
        uniform vec3 moveOffset;
        uniform int recolor;
        uniform vec3 recolorColor;
        out vec3 eyeNormal;
        out vec3 eyePosition;
        out vec3 materialColor;
        out vec3 worldPosition;
        #ifdef DECAL_PREVIEW
        // Decal preview (D-DCL-007 3.3): world -> card coordinates of the projected mask; affine, so interpolated exactly.
        uniform mat4 decalWorldToCard;
        uniform mat4 decalNormalToCard;
        out vec3 cardPosition;
        out vec3 cardNormal;
        #endif
        #ifdef DECAL_PREVIEW
        // D-UI-017 8.3: the world normal for the support painting's overhang highlight.
        out vec3 worldNormal;
        #endif
        // Lix GLVolume::brighten_color (3DScene.cpp:199): HSL lightness + 0.25 for a selected volume.
        float hueToRgb(float p, float q, float t) {
            if (t < 0.0) t += 1.0;
            if (t > 1.0) t -= 1.0;
            if (t < 1.0 / 6.0) return p + (q - p) * 6.0 * t;
            if (t < 0.5) return q;
            if (t < 2.0 / 3.0) return p + (q - p) * (2.0 / 3.0 - t) * 6.0;
            return p;
        }
        vec3 brighten(vec3 c) {
            float mx = max(c.r, max(c.g, c.b)), mn = min(c.r, min(c.g, c.b));
            float l = (mx + mn) / 2.0, h = 0.0, s = 0.0;
            if (mx != mn) {
                float d = mx - mn;
                s = l > 0.5 ? d / (2.0 - mx - mn) : d / (mx + mn);
                if (mx == c.r) h = (c.g - c.b) / d + (c.g < c.b ? 6.0 : 0.0);
                else if (mx == c.g) h = (c.b - c.r) / d + 2.0;
                else h = (c.r - c.g) / d + 4.0;
                h /= 6.0;
            }
            l = min(l + 0.25, 1.0);
            if (s == 0.0) return vec3(l);
            float q = l < 0.5 ? l * (1.0 + s) : l + s - l * s, p = 2.0 * l - q;
            return vec3(hueToRgb(p, q, h + 1.0 / 3.0), hueToRgb(p, q, h), hueToRgb(p, q, h - 1.0 / 3.0));
        }
        // The normal matrix of m as its cofactor matrix (det(m) times the inverse transpose): the face normal of a triangle
        // through m by its winding, as SceneGeometry.FaceNormal of the transformed triangle - a mirroring matrix turns the
        // normal with the winding, as a rebuilt buffer would (BakedTransforms). No per-vertex inverse.
        mat3 cofactor(mat3 m) {
            return mat3(cross(m[1], m[2]), cross(m[2], m[0]), cross(m[0], m[1]));
        }
        void main() {
            // A selection being dragged is drawn displaced (GLVolume offsets while dragging, before do_move).
            vec3 world = (transformPreview * vec4(position, 1.0)).xyz + moveOffset;
            worldPosition = world;
            mat3 normalMatrix = cofactor(mat3(transformPreview));
            eyeNormal = mat3(view) * (normalMatrix * normal);
        #ifdef DECAL_PREVIEW
            cardPosition = (decalWorldToCard * vec4(world, 1.0)).xyz;
            cardNormal = mat3(decalNormalToCard) * (normalMatrix * normal);
        #endif
        #ifdef DECAL_PREVIEW
            worldNormal = normalMatrix * normal;
        #endif
            eyePosition = (view * vec4(world, 1.0)).xyz;
            // ScenePalette: a draw range recoloured without touching the vertex buffer.
            vec3 base = recolor == 1 ? recolorColor : color;
            materialColor = highlight == 1 ? brighten(base) : base;
            gl_Position = viewProjection * vec4(world, 1.0);
        }
        """;

    internal const string Fragment = """
        const vec3 LIGHT_TOP_DIR = vec3(-0.4574957, 0.4574957, 0.7624929);
        const vec3 LIGHT_FRONT_DIR = vec3(0.6985074, 0.1397015, 0.6985074);
        in vec3 eyeNormal;
        in vec3 eyePosition;
        in vec3 materialColor;
        in vec3 worldPosition;
        #ifdef DECAL_PREVIEW
        in vec3 cardPosition;
        in vec3 cardNormal;
        uniform int decalMode;
        uniform float decalEye;
        uniform vec4 decalInverseLinear;
        uniform vec2 decalOffset;
        uniform vec4 decalMaskBox;
        uniform vec3 decalColor;
        uniform sampler2D decalMask;
        // D-DCL-007 4.4: the mask is 8-bit coverage (kind 0, 0.5 threshold) or a signed distance field (kind 1, mm, inside
        // positive; g the plate); relief 0 flat colour, 1 raised, 2 engraved, shaded with the profile (0 straight, 1 chamfer,
        // 2 round) over its width; occlusion 0 none, 1 parallel, 2 perspective depth map of the instance's host.
        uniform int decalMaskKind;
        uniform float decalTexel;
        uniform int decalRelief;
        uniform int decalProfile;
        uniform float decalWidth;
        uniform float decalHeight;
        uniform int decalPlate;
        uniform vec3 decalPlateColor;
        uniform int decalOcclusion;
        uniform mat4 decalOcclusionMatrix;
        uniform vec4 decalOcclusionParams;
        uniform sampler2D decalOcclusionDepth;
        // The relief's height at distance d (mm) inside the edge: straight ramps over two texels (an edge line), chamfer
        // linearly and round as a quarter circle over the profile width (D-DCL-003 截面 e = c(min(d / w, 1))).
        float decalReliefHeight(float d) {
            float w = decalProfile == 0 ? max(2.0 * decalTexel, 0.001) : max(decalWidth, 0.001);
            float t = clamp(d / w, 0.0, 1.0);
            if (decalProfile == 2) { float u = 1.0 - t; return decalHeight * sqrt(max(0.0, 1.0 - u * u)); }
            return decalHeight * t;
        }
        #endif
        #ifdef DECAL_PREVIEW
        // D-UI-017 8.2 / 8.3: the painting tool's section view (ObjectClipper: points with n.p > d are not drawn) and the support
        // painting's overhang highlight (Bambu gouraud.fs 108-118: below -cos(angle) half red, at the bed light blue).
        in vec3 worldNormal;
        uniform int paintClipOn;
        uniform vec4 paintClip;
        uniform int paintOverhangOn;
        uniform float paintOverhangZ;
        #endif
        #ifdef DECAL_PREVIEW
        // D-CUT-002: the cut tool colours the selected object by side of the plane (Bambu set_color_clip_plane: points with
        // n.p > d cyan, the others magenta), lit as the scene.
        uniform int cutColorOn;
        uniform vec4 cutColorPlane;
        // D-CUT-002 section 7: in Dovetail mode (cutColorOn == 2) by the groove instead, on the point p in the groove's frame
        // (cutDovetailMatrix). The four planes are the ones the cut parts the model by (CutGrooveSides: the upper plane, then the
        // lower plane and the two wings where their tolerance cuts leave them), each (normal, offset) in that frame. Upper: above
        // the upper plane, or in the tongue. Bambu's is_upper_dovetail_part (gouraud.fs 68-89) shears the groove by the groove
        // angle where its cut turns the wings; this one shows what the cut does (D-CUT-002 7.4 item 2).
        uniform mat4 cutDovetailMatrix;
        uniform vec4 cutDovetailUpperPlane;
        uniform vec4 cutDovetailLowerPlane;
        uniform vec4 cutDovetailWing1;
        uniform vec4 cutDovetailWing2;
        bool cutDovetailUpper(vec3 p)
        {
            if (dot(cutDovetailUpperPlane.xyz, p) > cutDovetailUpperPlane.w) return true;
            return dot(cutDovetailLowerPlane.xyz, p) >= cutDovetailLowerPlane.w
                && dot(cutDovetailWing1.xyz, p) <= cutDovetailWing1.w && dot(cutDovetailWing2.xyz, p) <= cutDovetailWing2.w;
        }
        #endif
        uniform int outsideCheck;
        uniform vec4 printBox;
        uniform vec2 printZ;
        uniform float alpha;
        out vec4 fragmentColor;
        void main() {
        #ifdef DECAL_PREVIEW
            if (paintClipOn == 1 && dot(paintClip.xyz, worldPosition) > paintClip.w) discard;
        #endif
            vec3 n = normalize(eyeNormal);
            if (!gl_FrontFacing) n = -n;
            float diffuse = 0.3 + 0.48 * max(dot(n, LIGHT_TOP_DIR), 0.0) + 0.18 * max(dot(n, LIGHT_FRONT_DIR), 0.0);
            float specular = 0.075 * pow(max(dot(-normalize(eyePosition), reflect(-LIGHT_TOP_DIR, n)), 0.0), 20.0);
            vec3 c = vec3(specular) + materialColor * diffuse;
        #ifdef DECAL_PREVIEW
            if (cutColorOn == 1) c = vec3(specular) + (dot(cutColorPlane.xyz, worldPosition) > cutColorPlane.w ? vec3(0.0, 1.0, 1.0) : vec3(1.0, 0.0, 1.0)) * diffuse;
            if (cutColorOn == 2) c = vec3(specular) + (cutDovetailUpper((cutDovetailMatrix * vec4(worldPosition, 1.0)).xyz) ? vec3(0.0, 1.0, 1.0) : vec3(1.0, 0.0, 1.0)) * diffuse;
        #endif
        #ifdef DECAL_PREVIEW
            // D-DCL-007 3.3, 4.4: the text mask projected like the engine's derivation (parallel along Dir, or from the eye at
            // (0, 0, eyeDistance) in card space, exact per fragment), on surfaces facing the card and, with a depth map, only
            // on the first surface along -Dir (4.4.3); mixed 0.8 toward the filament colour, lit with the relief's bumped
            // normal (4.4.4), the plate tinted, a one-pixel dark outline. A uniform branch: the texture reads and the
            // derivatives stay in uniform control flow.
            if (decalMode != 0) {
                vec3 p = cardPosition;
                vec2 uv = p.xy;
                bool facing = cardNormal.z > 0.0;
                if (decalMode == 2) {
                    float depth = decalEye - p.z;
                    uv = p.xy * (decalEye / max(depth, 1e-6));
                    facing = depth > 0.0 && dot(cardNormal, vec3(0.0, 0.0, decalEye) - p) > 0.0;
                }
                vec2 q = uv - decalOffset;
                vec2 g = vec2(decalInverseLinear.x * q.x + decalInverseLinear.y * q.y, decalInverseLinear.z * q.x + decalInverseLinear.w * q.y);
                vec2 st = vec2((g.x - decalMaskBox.x) / (decalMaskBox.z - decalMaskBox.x), (decalMaskBox.w - g.y) / (decalMaskBox.w - decalMaskBox.y));
                vec4 m = texture(decalMask, clamp(st, 0.0, 1.0));
                float d = decalMaskKind == 1 ? m.r : (m.r - 0.5) * decalTexel;
                float plate = decalMaskKind == 1 && decalPlate == 1 ? m.g : -1.0;
                float w = fwidth(d);
                float h = decalRelief == 0 ? 0.0 : (decalRelief == 2 ? -1.0 : 1.0) * decalReliefHeight(d);
                vec3 dpx = dFdx(eyePosition);
                vec3 dpy = dFdy(eyePosition);
                float dhx = dFdx(h);
                float dhy = dFdy(h);
                bool visible = true;
                if (decalOcclusion != 0) {
                    vec4 oc = decalOcclusionMatrix * vec4(p, 1.0);
                    vec3 o = oc.xyz / oc.w * 0.5 + 0.5;
                    float stored = texture(decalOcclusionDepth, clamp(o.xy, 0.0, 1.0)).r;
                    float own = decalOcclusion == 2 ? decalOcclusionParams.w - p.z : decalOcclusionParams.x - p.z;
                    float first = decalOcclusion == 2 ? decalOcclusionParams.y / (2.0 * stored - 1.0 - decalOcclusionParams.x) : stored * decalOcclusionParams.y;
                    bool inMap = oc.w > 0.0 && o.x >= 0.0 && o.y >= 0.0 && o.x <= 1.0 && o.y <= 1.0;
                    visible = !inMap || own <= first + decalOcclusionParams.z;
                }
                bool inside = facing && visible && st.x >= 0.0 && st.y >= 0.0 && st.x <= 1.0 && st.y <= 1.0;
                if (inside && plate > 0.0 && d < 0.0) c = mix(c, vec3(specular) + decalPlateColor * diffuse, 0.5);
                if (inside && d >= 0.0) {
                    vec3 nb = n;
                    if (decalRelief != 0) {
                        vec3 r1 = cross(dpy, n);
                        vec3 r2 = cross(n, dpx);
                        float det = dot(dpx, r1);
                        nb = normalize(abs(det) * n - sign(det) * (dhx * r1 + dhy * r2));
                    }
                    float bd = 0.3 + 0.48 * max(dot(nb, LIGHT_TOP_DIR), 0.0) + 0.18 * max(dot(nb, LIGHT_FRONT_DIR), 0.0);
                    float bs = 0.075 * pow(max(dot(-normalize(eyePosition), reflect(-LIGHT_TOP_DIR, nb)), 0.0), 20.0);
                    c = mix(c, vec3(bs) + decalColor * bd, 0.8);
                }
                if (inside && w > 0.0 && abs(d) <= 0.5 * w) c = vec3(0.12);
            }
        #endif
        #ifdef DECAL_PREVIEW
            if (paintOverhangOn == 1) {
                if (worldPosition.z < 0.1 && worldPosition.z > -0.1) c = vec3(0.73, 1.0, 1.0);
                else if (normalize(worldNormal).z < paintOverhangZ - 0.0001) c = c * 0.5 + vec3(0.78, 0.0, 0.0) * 0.5;
            }
        #endif
            // Lix gouraud.fs (140) :249-263: a volume partly inside the print volume has its fragments outside it
            // mixed a third toward black.
            if (outsideCheck == 1) {
                vec3 low = worldPosition - vec3(printBox.x, printBox.y, printZ.x);
                vec3 high = worldPosition - vec3(printBox.z, printBox.w, printZ.y);
                if (any(lessThan(low, vec3(0.0))) || any(greaterThan(high, vec3(0.0)))) c = mix(c, vec3(0.0), 0.3333);
            }
            fragmentColor = vec4(c, alpha);
        }
        """;

    /// <summary>The source as the GLSL preprocessor sees it without DECAL_PREVIEW: every #ifdef DECAL_PREVIEW ... #endif block removed
    /// (blocks are not nested).</summary>
    internal static string WithoutDecalPreview(string source)
    {
        var kept = new StringBuilder(source.Length);
        var skipping = false;
        var first = true;
        foreach (var line in source.Split('\n'))
        {
            var trimmed = line.Trim();
            if (!skipping && trimmed == "#ifdef DECAL_PREVIEW") { skipping = true; continue; }
            if (skipping) { if (trimmed == "#endif") skipping = false; continue; }
            if (!first) kept.Append('\n');
            kept.Append(line);
            first = false;
        }
        return kept.ToString();
    }
}
