namespace Vela.Rendering.WebGpu;

/// <summary>WGSL sources. Lighting constants are libvgcode's (ShadersES.hpp, ORCA values) so the "same picture" mode shades like
/// the GLES viewer; tubes, grooves and flattened tops are layered on top.</summary>
internal static class Shaders
{
    public const int WorkgroupSize = 256;
    /// <summary>Tube template: two rings of <see cref="TubeSides"/> vertices plus one cap centre each (start ring, start centre, end
    /// ring, end centre); 2 × sides side triangles and 2 × sides cap triangles.</summary>
    public const int TubeSides = 12;
    public static ushort[] TubeIndices()
    {
        var indices = new List<ushort>();
        const ushort n = TubeSides, startCentre = TubeSides, endRing = TubeSides + 1, endCentre = 2 * TubeSides + 1;
        for (ushort k = 0; k < n; k++)
        {
            ushort a0 = k, a1 = (ushort)((k + 1) % n), b0 = (ushort)(endRing + k), b1 = (ushort)(endRing + (k + 1) % n);
            indices.AddRange([a0, b0, b1, a0, b1, a1]);
            indices.AddRange([startCentre, a0, a1]);
            indices.AddRange([endCentre, b1, b0]);
        }
        return indices.ToArray();
    }

    public const string Cull = """
        struct CullParams {
          first: u32, last: u32, count: u32, groupsX: u32,
          groups: u32, roleMask: u32, typeMask: u32, baseGroup: u32,
          nearIndexCount: u32, farIndexCount: u32, pxScale: f32, nearPx: f32,
          wRow: vec4<f32>,   // clip w = dot(vec4(p, 1), wRow)
          viewProj: mat4x4<f32>,
          frustumSlack: vec4<f32>,   // x: clip-space margin factor; y > 0: reversed order (latest layers first, so the
                                     // early depth test skips what they hide)
          occlusion: vec4<f32>,      // x: 0 off, 1 phase A (lines seen last frame), 2 phase B (the rest, against the Hi-Z);
                                     // yz: viewport size in pixels; w: Hi-Z tile size in pixels
          eye: vec4<f32>,            // camera position (lines are tested at their point nearest the camera)
        };
        @group(0) @binding(0) var<uniform> cp: CullParams;
        @group(0) @binding(1) var<storage, read> attrs: array<vec4<u32>>;
        @group(0) @binding(2) var<storage, read_write> groupData: array<u32>;   // [g] packed counts, [groups + 2g] offsets
        @group(0) @binding(3) var<storage, read_write> visible: array<u32>;
        @group(0) @binding(4) var<storage, read_write> indirect: array<u32>;
        @group(0) @binding(5) var<storage, read> geo: array<vec4<f32>>;
        @group(0) @binding(6) var<storage, read_write> visibleFar: array<u32>;
        @group(0) @binding(7) var<storage, read> seenBefore: array<u32>;            // bit per line: visible last frame
        @group(0) @binding(8) var hiz: texture_2d<f32>;                             // farthest depth per tile (phase A)
        @group(0) @binding(9) var<storage, read_write> seenNow: array<atomic<u32>>; // bit per line: visible this frame

        // Phase B occlusion test, conservative for the drawn geometry: r bounds every tube vertex around the centre line
        // (half the larger of width and height, flattened, slid along the line onto a mitre plane, or pushed out at an
        // end), so the tube lies in the line's bounding box grown by r. Its 8 corners give the nearest depth and the
        // screen rectangle (plus 1 px), in perspective and orthographic views alike; that rectangle is tested against the
        // farthest depth of the Hi-Z tiles it covers. Large rectangles are kept.
        fn occluded(a: vec3<f32>, b: vec3<f32>, r: f32) -> bool {
          let lo3 = min(a, b) - vec3<f32>(r);
          let extent = max(a, b) + vec3<f32>(r) - lo3;
          let base = cp.viewProj * vec4<f32>(lo3, 1.0);
          let ex = cp.viewProj[0] * extent.x;
          let ey = cp.viewProj[1] * extent.y;
          let ez = cp.viewProj[2] * extent.z;
          var nmin = vec3<f32>(1e30);
          var nmax = vec3<f32>(-1e30);
          for (var k = 0u; k < 8u; k = k + 1u) {
            let c = base + select(vec4<f32>(0.0), ex, (k & 1u) != 0u) + select(vec4<f32>(0.0), ey, (k & 2u) != 0u)
              + select(vec4<f32>(0.0), ez, (k & 4u) != 0u);
            if (c.w <= 1e-4) { return false; }
            let n = c.xyz / c.w;
            nmin = min(nmin, n);
            nmax = max(nmax, n);
          }
          let depth = 0.5 + 0.5 * nmin.z;
          let size = cp.occlusion.yz;
          let lo = max(vec2<f32>((0.5 + 0.5 * nmin.x) * size.x, (0.5 - 0.5 * nmax.y) * size.y) - vec2<f32>(1.0), vec2<f32>(0.0));
          let hi = min(vec2<f32>((0.5 + 0.5 * nmax.x) * size.x, (0.5 - 0.5 * nmin.y) * size.y) + vec2<f32>(1.0), size - vec2<f32>(1.0));
          if (hi.x < lo.x || hi.y < lo.y) { return false; }
          let t0 = vec2<i32>(lo / cp.occlusion.w);
          let t1 = vec2<i32>(hi / cp.occlusion.w);
          if ((t1.x - t0.x + 1) * (t1.y - t0.y + 1) > 16) { return false; }
          var farthest = 0.0;
          for (var y = t0.y; y <= t1.y; y = y + 1) {
            for (var x = t0.x; x <= t1.x; x = x + 1) { farthest = max(farthest, textureLoad(hiz, vec2<i32>(x, y), 0).r); }
          }
          return depth > farthest + 1e-6;
        }
        // f > 0 at both ends (outside the plane with normal n) by more than the tube's box of reach r can lower it
        fn beyond(fa: f32, fb: f32, n: vec3<f32>, r: f32) -> bool {
          let k = r * (abs(n.x) + abs(n.y) + abs(n.z));
          return fa > k && fb > k;
        }
        var<workgroup> scan: array<u32, 256>;

        // Only the workgroups covering [first, last) run (baseGroup onwards), so a short slider range culls quickly.
        // Line i -> i+1 is drawn when it lies in the enabled vertex range, is a valid libvgcode line and its move type
        // (and, for extrusions, its role) is visible. Lines whose height covers at least nearPx pixels go to the tube
        // list, the others to the libvgcode segment list: 1 = near, 65536 = far, packed so one scan counts both.
        fn classify(i: u32) -> u32 {
          if (i < cp.first || i >= cp.last || i + 1u >= cp.count) { return 0u; }
          let f = attrs[i].w;
          if ((f & 1u) == 0u) { return 0u; }
          let t = (f >> 1u) & 15u;
          if ((cp.typeMask & (1u << t)) == 0u) { return 0u; }
          if (t == 10u && (cp.roleMask & (1u << ((f >> 5u) & 31u))) == 0u) { return 0u; }
          let a = geo[i];
          let b = geo[i + 1u].xyz;
          let ha = unpack2x16float(bitcast<u32>(a.w));
          let hb = unpack2x16float(bitcast<u32>(geo[i + 1u].w));
          // half size x 2^(1/4) (flattened tops) x sqrt(1 + 1 / 0.34^2) (mitre slide) < 1.85 x the larger size
          let r = 2.0 * max(max(ha.x, ha.y), max(hb.x, hb.y)) + 0.01;
          // frustum: drop the line when both ends, widened by the tube's reach r on every axis, lie beyond the same clip
          // plane (x <= s w, -x <= s w, y <= s w, -y <= s w, w >= 0; s: 2 % margin)
          let ca = cp.viewProj * vec4<f32>(a.xyz, 1.0);
          let cb = cp.viewProj * vec4<f32>(b, 1.0);
          let m = cp.viewProj;
          let s = cp.frustumSlack.x;
          let mx = vec3<f32>(m[0].x, m[1].x, m[2].x);
          let my = vec3<f32>(m[0].y, m[1].y, m[2].y);
          let mw = vec3<f32>(m[0].w, m[1].w, m[2].w);
          if (beyond(ca.x - s * ca.w, cb.x - s * cb.w, mx - s * mw, r) || beyond(-ca.x - s * ca.w, -cb.x - s * cb.w, -mx - s * mw, r)
              || beyond(ca.y - s * ca.w, cb.y - s * cb.w, my - s * mw, r) || beyond(-ca.y - s * ca.w, -cb.y - s * cb.w, -my - s * mw, r)
              || beyond(-ca.w, -cb.w, -mw, r)) { return 0u; }
          // two-phase occlusion culling: phase A draws what was seen last frame, phase B tests the rest against the depth
          // phase A left and records what is seen now (bits are per frame: read last frame's, write this frame's)
          let mode = u32(cp.occlusion.x);
          if (mode != 0u) {
            let bit = 1u << (i & 31u);
            let before = (seenBefore[i >> 5u] & bit) != 0u;
            if (mode == 1u) {
              if (!before) { return 0u; }
            } else {
              let seen = !occluded(a.xyz, b, r);   // phase A's lines too: hidden ones drop out next frame
              if (!seen) { return 0u; }
              atomicOr(&seenNow[i >> 5u], bit);   // phase A only laid down their depth: B shades every unoccluded line
            }
          }
          let mid = 0.5 * (a.xyz + b);
          let w = max(dot(vec4<f32>(mid, 1.0), cp.wRow), 1e-3);
          let h = unpack2x16float(bitcast<u32>(a.w)).x;
          return select(65536u, 1u, h * cp.pxScale / w >= cp.nearPx);
        }
        fn inclusive_scan(lid: u32) {
          for (var off = 1u; off < 256u; off = off << 1u) {
            var v = 0u;
            if (lid >= off) { v = scan[lid - off]; }
            workgroupBarrier();
            scan[lid] = scan[lid] + v;
            workgroupBarrier();
          }
        }

        @compute @workgroup_size(256)
        fn count(@builtin(workgroup_id) wid: vec3<u32>, @builtin(local_invocation_index) lid: u32) {
          let g = wid.y * cp.groupsX + wid.x;
          if (g >= cp.groups) { return; }
          scan[lid] = classify((cp.baseGroup + g) * 256u + lid);
          workgroupBarrier();
          inclusive_scan(lid);
          if (lid == 255u) { groupData[g] = scan[255]; }
        }

        // One workgroup: exclusive prefix sums of the near and far counts and both indirect draw argument sets.
        @compute @workgroup_size(256)
        fn prefix(@builtin(local_invocation_index) lid: u32) {
          let chunk = (cp.groups + 255u) / 256u;
          let start = lid * chunk;
          var near = 0u;
          var far = 0u;
          for (var k = 0u; k < chunk; k = k + 1u) {
            let g = start + k;
            if (g < cp.groups) { let c = groupData[g]; near = near + (c & 65535u); far = far + (c >> 16u); }
          }
          scan[lid] = near;
          workgroupBarrier();
          inclusive_scan(lid);
          var runningNear = scan[lid] - near;
          let totalNear = scan[255];
          workgroupBarrier();
          scan[lid] = far;
          workgroupBarrier();
          inclusive_scan(lid);
          var runningFar = scan[lid] - far;
          let totalFar = scan[255];
          for (var k = 0u; k < chunk; k = k + 1u) {
            let g = start + k;
            if (g < cp.groups) {
              let c = groupData[g];
              groupData[cp.groups + 2u * g] = runningNear;
              groupData[cp.groups + 2u * g + 1u] = runningFar;
              runningNear = runningNear + (c & 65535u);
              runningFar = runningFar + (c >> 16u);
            }
          }
          if (lid == 255u) {
            indirect[0] = cp.nearIndexCount; indirect[1] = totalNear; indirect[2] = 0u; indirect[3] = 0u; indirect[4] = 0u;
            indirect[5] = cp.farIndexCount; indirect[6] = totalFar; indirect[7] = 0u; indirect[8] = 0u; indirect[9] = 0u;
          }
        }

        // Writes visible line indices in vertex order (stable): no frame-to-frame reordering, no z-fighting flicker.
        @compute @workgroup_size(256)
        fn scatter(@builtin(workgroup_id) wid: vec3<u32>, @builtin(local_invocation_index) lid: u32) {
          let g = wid.y * cp.groupsX + wid.x;
          if (g >= cp.groups) { return; }
          let i = (cp.baseGroup + g) * 256u + lid;
          let k = classify(i);
          scan[lid] = k;
          workgroupBarrier();
          inclusive_scan(lid);
          var nearAt = groupData[cp.groups + 2u * g] + (scan[lid] & 65535u) - 1u;
          var farAt = groupData[cp.groups + 2u * g + 1u] + (scan[lid] >> 16u) - 1u;
          if (cp.frustumSlack.y > 0.0) { nearAt = indirect[1] - 1u - nearAt; farAt = indirect[6] - 1u - farAt; }
          if (k == 1u) { visible[nearAt] = i; }
          if (k == 65536u) { visibleFar[farAt] = i; }
        }
        """;

    private const string FrameStruct = """
        struct Frame {
          viewProj: mat4x4<f32>,
          view: mat4x4<f32>,
          cameraPos: vec4<f32>,
          bedMin: vec4<f32>,
          bedMax: vec4<f32>,
          topLayer: u32,
          flags: u32,   // bit 1 grooves, 2 flattened tops, 3 tube mode (far lines: wall normal), 4 shadows, 5 ambient occlusion,
                        // 6 materials (filament sheen, silk, translucency, filmic tone), 7 shadow caster pass
          silkMask: u32,   // bit t: tool t is a silk filament
          style: u32,      // 0 layers, 1 smooth plastic, 2 clay (lines give their colour, the surface pass lights)
          lightViewProj: mat4x4<f32>,
          shadowParams: vec4<f32>,   // x strength, y texel size, z normal offset (mm), w ambient occlusion strength
          inverseProjection: mat4x4<f32>,
          // style parameters (PreviewStyleParameters): [0] smoothing mm, ambient, key, fill; [1] wrap, specular, shininess,
          // sheen; [2] sheen shininess, fresnel, saturation, lighten; [3] shadow depth, tone, own scene, -;
          // [4] material colour, its mix; [5] / [6] background top / bottom; [7] bed; [8] grid;
          // D-PREV-STYLE-002: [9] rim strength, metallic, shader (0 smooth, 1 toon), toon bands; [10] rim colour, outline
          // width px; [11] outline colour, emission; [12] emission colour (x < 0: the part's own colour)
          look: array<vec4<f32>, 13>,
        };
        @group(0) @binding(0) var<uniform> fr: Frame;
        @group(1) @binding(0) var shadowMap: texture_depth_2d;
        @group(1) @binding(1) var shadowSampler: sampler_comparison;

        const LTOP = vec3<f32>(-0.4574957, 0.4574957, 0.7624929);
        const LFRONT = vec3<f32>(0.6985074, 0.1397015, 0.6985074);
        fn to_clip(world: vec3<f32>) -> vec4<f32> {
          var c = fr.viewProj * vec4<f32>(world, 1.0);
          c.z = 0.5 * (c.z + c.w);   // GL clip depth (-w..w) -> WebGPU (0..w)
          return c;
        }
        // One layer up from a world point on screen (bedMin.w: the upload's typical layer height): xy the pixel offset
        // (y down), z its length - the layer pitch the colour filters below are scaled by.
        fn layer_step(world: vec3<f32>, size: vec2<f32>) -> vec3<f32> {
          let a = to_clip(world);
          let b = to_clip(world + vec3<f32>(0.0, 0.0, fr.bedMin.w));
          let d = (vec2<f32>(b.x / b.w, -b.y / b.w) - vec2<f32>(a.x / a.w, -a.y / a.w)) * 0.5 * size;
          return vec3<f32>(d, length(d));
        }
        // Toolpath lighting of Bambu Studio 2.9.2.62's G-code preview (resources/shaders/140/gcode.fs:3-15, 156-177),
        // eye space, lights following the camera: ambient 0.3, top diffuse 0.8 x 0.6, front diffuse 0.3 x 0.6, a white top
        // specular 0.125 x 0.6 (shininess 20) added over the colour, no emission (its advanced renderer never sets
        // emission_factor). The brightest lit point stays near 0.84 x colour + 0.075, so a saturated or white filament keeps
        // its shading instead of clipping flat (owner 12-10: a red sled's tub read as one flat red). Until 12-10 this was
        // libvgcode's ambient 0.3 + emission 0.15 with a colour-tinted specular 0.15, peaking above 1.
        const AMBIENT = 0.3;
        fn diffuse_lighting(eyeN: vec3<f32>) -> f32 {
          return 0.48 * max(dot(eyeN, LTOP), 0.0) + 0.18 * max(dot(eyeN, LFRONT), 0.0);
        }
        fn specular_lighting(eyeP: vec3<f32>, eyeN: vec3<f32>) -> f32 {
          return 0.075 * pow(max(dot(-normalize(eyeP), reflect(-LTOP, eyeN)), 0.0), 20.0);
        }
        // the light a shadow can take away: the colour's diffuse share plus the white highlight
        fn direct_light(base: vec3<f32>, eyeP: vec3<f32>, eyeN: vec3<f32>) -> vec3<f32> {
          return base * diffuse_lighting(eyeN) + vec3<f32>(specular_lighting(eyeP, eyeN));
        }
        // Fraction of the key light reaching this point: shadow map from the key light's direction, 3 x 3 hardware-filtered
        // comparison taps (smooth edges), normal offset and a slope-scaled offset toward the light (Orca's realistic view
        // scales its bias with the slope too) against acne; 1 outside the map or with shadows off. The shadow fades out where the surface turns edge-on to the key
        // light and is gone where it faces away: there the key adds nothing to shade, and a thin wall seen edge-on by the
        // light is a sliver of a texel in the map, so the lookup flickered between lit and shadowed in texel-sized blocks
        // and stripes (owner 12-01: blocky dark patches on the thin walls of a calibration part).
        fn key_light(world: vec3<f32>, n: vec3<f32>) -> f32 {
          if ((fr.flags & 16u) == 0u) { return 1.0; }
          let toLight = normalize((vec4<f32>(LTOP, 0.0) * fr.view).xyz);   // eye-space key light in world space
          let ndl = dot(n, toLight);
          let facing = smoothstep(0.0, 0.3, ndl);
          if (facing <= 0.0) { return 1.0; }
          // slope-scaled offset: the lookup moves toward the light by the depth the surface spans over the filter's
          // reach (one texel either side) at this slope, twice over - a surface lit at a slant shadowed itself in
          // the outer taps, darker inside a wall than near its edges
          let texel = fr.shadowParams.z / 1.5;
          let slope = min(sqrt(max(1.0 - ndl * ndl, 0.0)) / max(ndl, 1e-3), 10.0);   // tan of the light's incidence
          // the normal offset grows toward grazing light too: the lines of a wall lit at a slant otherwise shaded
          // each other in stripes, one per line
          let grazing = 1.0 - clamp(ndl, 0.0, 1.0);
          let lp = fr.lightViewProj * vec4<f32>(world + n * (fr.shadowParams.z * (1.0 + 3.0 * grazing)) + toLight * (texel * 2.0 * slope), 1.0);
          let ndc = lp.xyz / lp.w;
          let uv = vec2<f32>(0.5 + 0.5 * ndc.x, 0.5 - 0.5 * ndc.y);
          let depth = 0.5 + 0.5 * ndc.z;
          if (any(uv < vec2<f32>(0.0)) || any(uv > vec2<f32>(1.0)) || depth > 1.0) { return 1.0; }
          var lit = 0.0;
          for (var y = -1; y <= 1; y = y + 1) {
            for (var x = -1; x <= 1; x = x + 1) {
              lit += textureSampleCompareLevel(shadowMap, shadowSampler, uv + vec2<f32>(f32(x), f32(y)) * fr.shadowParams.y, depth - 0.0005);
            }
          }
          return mix(1.0, lit / 9.0, fr.shadowParams.x * facing);
        }
        // Segment colour: base * ambient + direct light, here per pixel. Shadows take away direct light only (as Orca's
        // realistic view), grooves (occlusion) both; ambient occlusion is a pass of its own.
        fn shade_lit(world: vec3<f32>, n: vec3<f32>, base: vec3<f32>, occlusion: f32, tangent: vec3<f32>, tool: u32) -> vec3<f32> {
          return shade_lit_at(world, world, n, base, occlusion, tangent, tool);
        }
        fn shade_lit_at(world: vec3<f32>, shadowAt: vec3<f32>, n: vec3<f32>, base: vec3<f32>, occlusion: f32, tangent: vec3<f32>, tool: u32) -> vec3<f32> {
          let eyeN = normalize((fr.view * vec4<f32>(n, 0.0)).xyz);
          let eyeP = (fr.view * vec4<f32>(world, 1.0)).xyz;
          let lit = key_light(shadowAt, n);
          let direct = direct_light(base, eyeP, eyeN) * lit;
          return finish((base * AMBIENT + direct) * occlusion, world, n, tangent, base, tool, lit * occlusion);
        }
        // Tone: a small exposure lift with a soft shoulder on the brightest channel (the hue of the filament colour is kept,
        // unlike a per-channel filmic curve that turns orange into gold), then a little saturation - Orca's realistic view
        // exposure / saturation, giving back what the extra shading takes away.
        fn tone(c: vec3<f32>) -> vec3<f32> {
          let x = c * 1.1;
          let m = max(max(x.r, x.g), x.b);
          var y = x;
          if (m > 0.8) { y = x * ((0.8 + 0.2 * (1.0 - exp(-(m - 0.8) / 0.2))) / m); }
          let l = dot(y, vec3<f32>(0.2126, 0.7152, 0.0722));
          return mix(vec3<f32>(l), y, 1.08);
        }
        // Materials (flag 6): a highlight stretched along the filament (Kajiya-Kay, the strand's tangent instead of the
        // normal) - faint for plain plastic, strong and colour-tinted for silk filaments; a soft rim glow in the
        // filament colour for its translucency. No exposure lift or tone curve here: the base lighting is the same at
        // every quality (until 12-10 ultra lifted it 1.1x into a soft shoulder, pressing the lit faces of a saturated or
        // white part into one flat colour, owner 12-10). Clamped.
        fn finish(c0: vec3<f32>, world: vec3<f32>, n: vec3<f32>, tangent: vec3<f32>, base: vec3<f32>, tool: u32, lit: f32) -> vec3<f32> {
          var c = c0;
          if ((fr.flags & 64u) != 0u) {
            let eyeP = (fr.view * vec4<f32>(world, 1.0)).xyz;
            let v = -normalize(eyeP);
            let eyeN = normalize((fr.view * vec4<f32>(n, 0.0)).xyz);
            let eyeT = normalize((fr.view * vec4<f32>(tangent, 0.0)).xyz);
            let h = normalize(LTOP + v);
            let th = dot(eyeT, h);
            let along = sqrt(max(1.0 - th * th, 0.0));
            let silk = ((fr.silkMask >> min(tool, 31u)) & 1u) != 0u;
            let strength = select(0.10, 0.5, silk);
            let sharpness = select(28.0, 96.0, silk);
            let tint = select(vec3<f32>(1.0), mix(vec3<f32>(1.0), base, 0.6), silk);
            c += tint * strength * pow(along, sharpness) * lit * smoothstep(0.0, 0.25, dot(eyeN, LTOP));
            let rim = pow(1.0 - max(dot(eyeN, v), 0.0), 3.0);
            c += base * rim * 0.18;
          }
          return clamp(c, vec3<f32>(0.0), vec3<f32>(1.0));
        }
        // Styles: smooth plastic and clay draw the unlit colour, which the surface pass lights with normals smoothed over
        // a few layers.
        fn styled(base: vec3<f32>) -> vec4<f32> { return vec4<f32>(base, 1.0); }
        // Surface class id, the main pass's second target (R8Uint, multisampled like the depth; never resolved): which
        // surface a pixel belongs to, so the surface styles' smoothing never mixes two surfaces that touch in depth - a
        // support tip 0.1-0.3 mm under the part (the Z gap), its interface, a part of another filament. 0 background and
        // bed; the model 1 + its filament (1-32); support 33; support interface 65; prime tower, skirt, brim, custom
        // and non-extrusion moves 97. Support and tower take no filament: they print with whichever tool is active, so
        // their layers alternate filaments on one surface. Mirrored by SurfaceClass (a test keeps the two in step).
        struct FOut { @location(0) color: vec4<f32>, @location(1) id: u32 };
        fn surface_id(flags: u32, tool: u32) -> u32 {
          if (((flags >> 1u) & 15u) != 10u) { return 97u; }   // move type: only extrusions are surfaces of their own
          let role = (flags >> 5u) & 31u;
          if (role == 11u || role == 18u) { return 33u; }      // support, support transition
          if (role == 12u) { return 65u; }                     // support interface
          if (role == 10u || role == 13u || role == 14u || role == 17u) { return 97u; }   // skirt, tower, custom, brim
          return 1u + (tool & 31u);
        }
        fn out_with(color: vec4<f32>, id: u32) -> FOut { var o: FOut; o.color = color; o.id = id; return o; }
        fn own_scene() -> bool { return fr.style != 0u && fr.look[3].z > 0.5; }
        fn shade(world: vec3<f32>, n: vec3<f32>, base: vec3<f32>, occlusion: f32) -> vec3<f32> {
          let eyeN = normalize((fr.view * vec4<f32>(n, 0.0)).xyz);
          let eyeP = (fr.view * vec4<f32>(world, 1.0)).xyz;
          // the renderer's own bed (not a toolpath) keeps its earlier light: ambient 0.45, diffuse, specular 0.15
          let direct = diffuse_lighting(eyeN) + 2.0 * specular_lighting(eyeP, eyeN);
          return clamp(base * ((0.45 + direct) * occlusion), vec3<f32>(0.0), vec3<f32>(1.0));
        }
        """;

    public const string Tubes = FrameStruct + """
        @group(0) @binding(1) var<storage, read> geo: array<vec4<f32>>;
        @group(0) @binding(2) var<storage, read> attrs: array<vec4<u32>>;
        @group(0) @binding(3) var<storage, read> visible: array<u32>;
        @group(0) @binding(4) var<storage, read> colors: array<u32>;

        struct VOut {
          @builtin(position) @invariant pos: vec4<f32>,   // same depth in the depth-only and shading pipelines
          @location(0) world: vec3<f32>,
          @location(1) normal: vec3<f32>,
          @location(2) color: vec3<f32>,
          @location(3) section: f32,
          @location(4) @interpolate(flat) flatTop: u32,
          @location(5) farNormal: vec3<f32>,
          @location(6) tangent: vec3<f32>,
          @location(7) @interpolate(flat) tool: u32,
          @location(8) @interpolate(flat) layer: vec2<f32>,   // x: the line's height on screen in pixels (layer pitch), y: in mm
          @location(9) @interpolate(flat) sid: u32,           // surface_id
        };

        @vertex
        fn vs(@builtin(vertex_index) vi: u32, @builtin(instance_index) ii: u32) -> VOut {
          let a = visible[ii];
          let b = a + 1u;
          let ga = geo[a];
          let gb = geo[b];
          let atA = attrs[a];
          let atB = attrs[b];
          let atEnd = vi >= 13u;    // 12 ring vertices + 1 cap centre per end (Shaders.TubeSides)
          let local = vi % 13u;
          let pa = ga.xyz;
          let pb = gb.xyz;
          var dir = pb - pa;
          let len = length(dir);
          if (len < 1e-4) { dir = vec3<f32>(1.0, 0.0, 0.0); } else { dir = dir / len; }
          var right: vec3<f32>;
          if (abs(dir.z) > 0.9) { right = normalize(cross(vec3<f32>(1.0, 0.0, 0.0), dir)); }
          else { right = normalize(cross(dir, vec3<f32>(0.0, 0.0, 1.0))); }
          let up = normalize(cross(right, dir));
          let hw = unpack2x16float(bitcast<u32>(select(ga.w, gb.w, atEnd)));   // x height, y width
          let halfH = 0.5 * hw.x;
          let halfW = 0.5 * hw.y;
          let joint = select(pa, pb, atEnd);
          // Mitred joint: when the neighbouring line continues the path (valid line, same move type) and turns by less
          // than ~140 degrees, both tubes end on the bisecting plane and share the ring, so strands read as one
          // seamless extrusion. Sharper turns (and path ends) get a perpendicular ring pushed out by up to half a width.
          // The converter starts most moves with a phantom vertex at the previous end (a zero-length, invalid line), so
          // the neighbour may sit one vertex further away.
          var neighbour = vec3<f32>(0.0);
          var hasNeighbour = false;
          let count = arrayLength(&geo);
          if (atEnd) {
            var n0 = b;
            if (n0 + 1u < count && (attrs[n0].w & 1u) == 0u && all(geo[n0 + 1u].xyz == pb) && (attrs[n0 + 1u].w & 30u) == (atA.w & 30u)) { n0 = n0 + 1u; }   // bits 1-4: move type
            if (n0 + 1u < count && (attrs[n0].w & 1u) != 0u) { neighbour = geo[n0 + 1u].xyz - pb; hasNeighbour = true; }
          } else if (a > 0u) {
            var p0 = a - 1u;
            if (p0 > 0u && (attrs[p0].w & 1u) == 0u && all(geo[p0].xyz == pa) && (attrs[p0].w & 30u) == (atA.w & 30u)) { p0 = p0 - 1u; }
            if ((attrs[p0].w & 1u) != 0u) { neighbour = pa - geo[p0].xyz; hasNeighbour = true; }
          }
          var plane = dir;
          if (hasNeighbour && length(neighbour) > 1e-4) {
            let m = normalize(dir + normalize(neighbour));
            if (dot(m, dir) > 0.34) { plane = m; } else { hasNeighbour = false; }
          } else { hasNeighbour = false; }
          let angle = bitcast<f32>(select(atA.y, atB.y, atEnd));
          let ext = select(halfW * min(1.0, abs(sin(0.5 * angle)) * 1.5), 0.0, hasNeighbour);
          let centre = joint + select(-dir, dir, atEnd) * ext;
          let role = (atA.w >> 5u) & 31u;
          let flatTop = (fr.flags & 4u) != 0u && (atA.z == fr.topLayer || role == 6u || role == 7u);
          var offs = vec3<f32>(0.0);
          var n = select(-dir, dir, atEnd);
          var section = 0.0;
          if (local < 12u) {
            let th = (f32(local) + 0.5) * 0.5235987756;   // 2 pi / 12
            var c = cos(th);
            var s = sin(th);
            if (flatTop) { c = sign(c) * sqrt(abs(c)); s = sign(s) * sqrt(abs(s)); }
            offs = right * (c * halfW) + up * (s * halfH);
            n = normalize(right * (c / max(halfW, 1e-4)) + up * (s / max(halfH, 1e-4)));
            if (flatTop && s > 0.3) { n = normalize(mix(n, up, 0.85)); }
            if (hasNeighbour) {
              offs = offs - dir * (dot(offs, plane) / dot(dir, plane));   // slide along the line onto the mitre plane
              n = normalize(n - plane * dot(n, plane));                  // both tubes agree on the joint normal
            }
            section = s;
          }
          var out: VOut;
          out.world = centre + offs;
          out.pos = to_clip(out.world);
          out.normal = n;
          // Seen from afar a stack of tubes is one wall: one normal for the whole section (tops stay as they are), so
          // sub-pixel layers do not alternate light and dark - sideways on the side facing the camera, turning up where
          // the line runs toward the camera (there its tops show, e.g. the far side of a dome seen from above). (The
          // section normal minus its up component pointed inward on the inner half of each tube: dark stripes on every
          // visible tread, moire rings on stepped slopes.)
          // The side is taken across the mitre plane, so neighbouring lines share it at the joint (no facets on small loops).
          var side = right;
          if (abs(plane.z) < 0.9) { side = normalize(cross(plane, vec3<f32>(0.0, 0.0, 1.0))); }
          let facing = clamp(2.5 * dot(side, normalize(fr.cameraPos.xyz - joint)), -1.0, 1.0);
          out.farNormal = select(n, normalize(side * facing + up * (1.0 - abs(facing))), !flatTop);
          out.color = unpack4x8unorm(colors[select(a, b, atEnd)]).xyz;
          out.section = section;
          out.flatTop = select(0u, 1u, flatTop);
          out.tangent = dir;
          out.tool = atA.x;   // logical extruder (attrs.x)
          out.sid = surface_id(atA.w, atA.x);
          // layer pitch on screen: the height in pixels at the joint, foreshortened by how much of the world z axis the
          // view shows (at most halved: a wall seen from straight above still stacks its lines in depth)
          let clip = to_clip(joint);
          let size = fr.bedMax.zw;
          let sx = to_clip(joint + vec3<f32>(fr.view[0].x, fr.view[1].x, fr.view[2].x));
          let sz = to_clip(joint + vec3<f32>(0.0, 0.0, 1.0));
          let pxPerMm = length((sx.xy / sx.w - clip.xy / clip.w) * size * 0.5);
          let zPx = length((sz.xy / sz.w - clip.xy / clip.w) * size * 0.5);
          out.layer = vec2<f32>(hw.x * max(zPx, 0.5 * pxPerMm), hw.x);
          return out;
        }

        @fragment
        fn fs(in: VOut) -> FOut {
          if (fr.style != 0u) { return out_with(styled(in.color), in.sid); }
          // Groove between stacked lines: darken toward the top/bottom of the section. Per-line detail (groove and round
          // section) fades with the layer pitch on screen, full from 3 px, gone at 1.5 px: below that the pixel grid
          // samples the lines at a drifting phase and draws concentric moire rings. (The old fade measured fwidth of the
          // section, which itself changes along the round profile and so aliased too.)
          let detail = smoothstep(1.5, 3.0, in.layer.x);
          var occlusion = 1.0;
          if ((fr.flags & 2u) != 0u && in.flatTop == 0u) {
            let groove = 1.0 - smoothstep(0.55, 1.0, abs(in.section));
            occlusion = mix(1.0, mix(0.6, 1.0, groove), detail);
          }
          var far = in.farNormal;
          if (length(far) < 1e-3) { far = in.normal; }
          let n = normalize(mix(normalize(far), normalize(in.normal), detail));
          // the shadow is looked up clear of the lines' bumps (three quarters of a line height out): from the bumps
          // themselves the lines shadow each other at a phase that drifts against the shadow map texels and the pixels -
          // rings and wavy bands (the grooves keep their own darkening above)
          let shadowAt = in.world + n * (0.75 * in.layer.y);
          return out_with(vec4<f32>(shade_lit_at(in.world, shadowAt, n, in.color, occlusion, in.tangent, in.tool), 1.0), in.sid);
        }
        """;

    /// <summary>libvgcode's own segment template (8 vertices / 8 triangles) with its vertex shader (POINTY_CAPS + FIX_TWISTING) and
    /// per-vertex lighting: the "same picture" baseline for the comparison with the GLES viewer.</summary>
    public static readonly ushort[] SegmentIndices = [0, 1, 2, 0, 2, 3, 0, 3, 4, 0, 4, 5, 0, 5, 6, 0, 6, 1, 5, 4, 7, 5, 7, 6];

    public const string Segments = FrameStruct + """
        @group(0) @binding(1) var<storage, read> geo: array<vec4<f32>>;
        @group(0) @binding(2) var<storage, read> attrs: array<vec4<u32>>;
        @group(0) @binding(3) var<storage, read> visible: array<u32>;
        @group(0) @binding(4) var<storage, read> colors: array<u32>;
        const SIGNS = array<vec2<f32>, 16>(
          vec2<f32>(1.0, 0.0), vec2<f32>(0.0, 1.0), vec2<f32>(0.0, 0.0), vec2<f32>(0.0, -1.0),
          vec2<f32>(0.0, -1.0), vec2<f32>(1.0, 0.0), vec2<f32>(0.0, 1.0), vec2<f32>(0.0, 0.0),
          vec2<f32>(0.0, 1.0), vec2<f32>(-1.0, 0.0), vec2<f32>(0.0, 0.0), vec2<f32>(1.0, 0.0),
          vec2<f32>(1.0, 0.0), vec2<f32>(0.0, 1.0), vec2<f32>(-1.0, 0.0), vec2<f32>(0.0, 0.0));
        struct SOut {
          @builtin(position) @invariant pos: vec4<f32>,   // same depth in the depth-only and shading pipelines
          @location(0) color: vec3<f32>,      // base * ambient
          @location(1) direct: vec3<f32>,     // base * diffuse + white specular
          @location(2) world: vec3<f32>,
          @location(3) normal: vec3<f32>,
          @location(4) tangent: vec3<f32>,
          @location(5) @interpolate(flat) tool: u32,
          @location(6) @interpolate(flat) sid: u32,
          @location(7) shadowAt: vec3<f32>,   // where the key light's shadow is looked up
        };
        fn hwa(id: u32) -> vec3<f32> {
          let hw = unpack2x16float(bitcast<u32>(geo[id].w));
          return vec3<f32>(hw.x, hw.y, bitcast<f32>(attrs[id].y));
        }
        @vertex
        fn vs(@builtin(vertex_index) vertexId: u32, @builtin(instance_index) ii: u32) -> SOut {
          let idA = visible[ii];
          let idB = idA + 1u;
          let posA = geo[idA].xyz;
          let posB = geo[idB].xyz;
          let line = posB - posA;
          let lineLen = length(line);
          var lineDir = vec3<f32>(1.0, 0.0, 0.0);
          if (lineLen >= 1e-4) { lineDir = line / lineLen; }
          var lineRight: vec3<f32>;
          if (abs(dot(lineDir, vec3<f32>(0.0, 0.0, 1.0))) > 0.9) { lineRight = normalize(cross(vec3<f32>(1.0, 0.0, 0.0), lineDir)); }
          else { lineRight = normalize(cross(lineDir, vec3<f32>(0.0, 0.0, 1.0))); }
          let lineUp = normalize(cross(lineRight, lineDir));
          let id = select(idB, idA, vertexId < 4u);
          let endpoint = select(posB, posA, vertexId < 4u);
          let h = hwa(id);
          let camera = fr.cameraPos.xyz;
          let closerIsA = dot(camera - posA, camera - posA) < dot(camera - posB, camera - posB);
          let closerPos = select(posB, posA, closerIsA);
          let viewDir = normalize(closerPos - camera);
          let closer = hwa(select(idB, idA, closerIsA));
          let border = normalize(closer.x * lineUp + closer.y * lineRight);
          let vertical = abs(dot(viewDir, lineUp)) / abs(dot(border, lineUp)) > abs(dot(viewDir, lineRight)) / abs(dot(border, lineRight));
          var table = SIGNS;   // naga: a const array may only be indexed by a constant
          let signs = table[vertexId + select(0u, 8u, vertical)];
          let rightSign = sign(dot(-viewDir, lineRight));
          let topSign = sign(dot(-viewDir, lineUp));
          let horizontal = 0.5 * h.y * lineRight;
          var pos = endpoint + signs.x * rightSign * horizontal + signs.y * topSign * (0.5 * h.x * lineUp);
          if (vertexId == 2u || vertexId == 7u) {
            let dirSign = select(1.0, -1.0, vertexId == 2u);
            if (h.z == 0.0) { pos += dirSign * lineDir * (0.5 * h.y); }
            else {
              pos += dirSign * lineDir * (0.5 * h.y) * sin(abs(h.z) * 0.5);
              pos += sign(h.z) * horizontal * cos(abs(h.z) * 0.5);
            }
          }
          // Shadow caster pass (flag 128): one flat ribbon per line facing the light, as wide as the line's box looks
          // from it (as Orca's realistic view casts). The two-face corner above picked its faces per line, so the lines
          // of a wall the light sees nearly edge-on cast alternately thin and wide: stripes of shadow, one per line.
          if ((fr.flags & 128u) != 0u) {
            var across = cross(lineDir, viewDir);
            if (dot(across, across) < 1e-12) { across = lineRight; }
            across = normalize(across);
            let reach = 0.5 * (h.y * abs(dot(across, lineRight)) + h.x * abs(dot(across, lineUp)));
            pos = endpoint + table[vertexId].y * reach * across;   // the corner layout: right edge -> centre line
            if (vertexId == 2u || vertexId == 7u) { pos += select(1.0, -1.0, vertexId == 2u) * lineDir * (0.5 * h.y); }
          }
          let eyeP = (fr.view * vec4<f32>(pos, 1.0)).xyz;
          var worldN = normalize(pos - endpoint);
          // Level of detail for the tube mode (flag 8): one normal per line, so sub-pixel layers do not alternate light and
          // dark (moire) the way the diamond's corner normals do. It is the tube's visible side and top weighted by the
          // area each shows the camera (side: layer height, top: line width), not one of the two: picking one flipped
          // between neighbouring lines where the view crosses the diagonal, a staircase of light and dark blocks along
          // the line ends and layers of thin walls (owner 12-01, speed calibration part).
          // The shadow is looked up as on the tube: on its visible surface (the faces' centres, weighted the same way),
          // three quarters of a layer out. From the corner faces the segment draws, neighbouring lines of a wall lit at
          // a slant came out lit and shadowed by turns, in stripes one line wide.
          var shadowAt = pos;
          if ((fr.flags & 8u) != 0u) {
            let sideN = lineRight * select(1.0, -1.0, rightSign < 0.0);
            let topN = lineUp * select(1.0, -1.0, topSign < 0.0);
            let sideArea = abs(dot(viewDir, lineRight)) * closer.x;
            let topArea = abs(dot(viewDir, lineUp)) * closer.y;
            worldN = normalize(sideN * sideArea + topN * topArea + lineUp * 1e-6);
            let surface = (sideN * (0.5 * h.y) * sideArea + topN * (0.5 * h.x) * topArea) / max(sideArea + topArea, 1e-6);
            shadowAt = endpoint + surface + worldN * (0.75 * h.x);
          }
          let eyeN = (fr.view * vec4<f32>(worldN, 0.0)).xyz;
          let base = unpack4x8unorm(colors[id]).xyz;
          var out: SOut;
          out.pos = to_clip(pos);
          out.color = base * AMBIENT;
          out.direct = direct_light(base, eyeP, eyeN);
          out.world = pos;
          out.shadowAt = shadowAt;
          out.normal = worldN;
          out.tangent = lineDir;
          out.tool = attrs[id].x;
          out.sid = surface_id(attrs[idA].w, attrs[idA].x);
          return out;
        }
        @fragment
        fn fs(in: SOut) -> FOut {
          if (fr.style != 0u) { return out_with(styled(in.color / AMBIENT), in.sid); }
          let n = normalize(in.normal);
          let lit = key_light(in.shadowAt, n);
          let c = in.color + in.direct * lit;
          return out_with(vec4<f32>(finish(c, in.world, n, in.tangent, in.color / AMBIENT, in.tool, lit), 1.0), in.sid);
        }
        """;

    /// <summary>libvgcode option markers (resolution 16: top and bottom cone, 96 vertices) with the Options_Vertex_Shader_ES lighting.</summary>
    public const int OptionVertexCount = 16 * 2 * 3;
    public const string Options = FrameStruct + """
        @group(0) @binding(1) var<storage, read> geo: array<vec4<f32>>;
        @group(0) @binding(2) var<storage, read> attrs: array<vec4<u32>>;
        @group(0) @binding(3) var<storage, read> optionIds: array<u32>;
        @group(0) @binding(4) var<storage, read> colors: array<u32>;
        struct OOut { @builtin(position) pos: vec4<f32>, @location(0) color: vec3<f32> };
        @vertex
        fn vs(@builtin(vertex_index) vi: u32, @builtin(instance_index) ii: u32) -> OOut {
          let id = optionIds[ii];
          let wedge = vi / 6u;            // one top and one bottom triangle per side
          let corner = vi % 6u;
          let step = 6.283185307 / 16.0;
          let curr = vec3<f32>(0.5 * cos(f32(wedge) * step), 0.5 * sin(f32(wedge) * step), 0.0);
          let next = vec3<f32>(0.5 * cos(f32(wedge + 1u) * step), 0.5 * sin(f32(wedge + 1u) * step), 0.0);
          var p: vec3<f32>;
          var n: vec3<f32>;
          switch corner {
            case 0u: { p = vec3<f32>(0.0, 0.0, 0.5); n = vec3<f32>(0.0, 0.0, 1.0); }
            case 1u: { p = curr; n = normalize(curr); }
            case 2u: { p = next; n = normalize(next); }
            case 3u: { p = vec3<f32>(0.0, 0.0, -0.5); n = vec3<f32>(0.0, 0.0, -1.0); }
            case 4u: { p = next; n = normalize(next); }
            default: { p = curr; n = normalize(curr); }
          }
          let g = geo[id];
          let hw = unpack2x16float(bitcast<u32>(g.w));
          let offset = g.xyz - vec3<f32>(0.0, 0.0, 0.5 * hw.x);
          let scaled = vec3<f32>(p.x * hw.y * 1.5, p.y * hw.y * 1.5, p.z * hw.x * 1.5);
          let world = scaled + offset;
          let eyeP = (fr.view * vec4<f32>(world, 1.0)).xyz;
          let eyeN = (fr.view * vec4<f32>(n, 0.0)).xyz;
          let top = 0.48 * max(dot(eyeN, LTOP), 0.0);
          let front = 0.18 * max(dot(eyeN, LFRONT), 0.0);
          let spec = 0.075 * pow(max(dot(-normalize(eyeP), reflect(-LTOP, eyeN)), 0.0), 20.0);
          var out: OOut;
          out.pos = to_clip(world);
          out.color = unpack4x8unorm(colors[id]).xyz * (0.3 + top + front + spec + 0.25);
          return out;
        }
        @fragment
        fn fs(in: OOut) -> FOut {
          return out_with(vec4<f32>(clamp(in.color, vec3<f32>(0.0), vec3<f32>(1.0)), 1.0), 0u);
        }
        """;

    /// <summary>Screen-space ambient occlusion over the finished frame: reads the smoothed depth (DepthSmooth), compares 16
    /// neighbours in a disc of fixed world radius (2 mm) in eye space, and multiplies the resolved colour (blend: dst * src) by
    /// 1 - strength x occlusion; the strength (shadowParams.w) is the style's ao_strength.</summary>
    public const string AmbientOcclusion = """
        struct Frame {
          viewProj: mat4x4<f32>, view: mat4x4<f32>, cameraPos: vec4<f32>, bedMin: vec4<f32>, bedMax: vec4<f32>,
          topLayer: u32, flags: u32, pad0: u32, pad1: u32,
          lightViewProj: mat4x4<f32>, shadowParams: vec4<f32>, inverseProjection: mat4x4<f32>,
        };
        @group(0) @binding(0) var<uniform> fr: Frame;
        // the depth with the layer steps filtered out (DepthSmooth): occlusion of the shape, not of every groove, which
        // at a small layer pitch on screen aliases into rings
        @group(0) @binding(1) var depthMap: texture_2d<f32>;
        struct QOut { @builtin(position) pos: vec4<f32> };
        @vertex
        fn vs(@builtin(vertex_index) vi: u32) -> QOut {
          var corners = array<vec2<f32>, 3>(vec2<f32>(-1.0, -1.0), vec2<f32>(3.0, -1.0), vec2<f32>(-1.0, 3.0));
          var out: QOut;
          out.pos = vec4<f32>(corners[vi], 0.0, 1.0);
          return out;
        }
        fn eye_at(pixel: vec2<i32>, size: vec2<f32>) -> vec4<f32> {
          let d = textureLoad(depthMap, pixel, 0).r;
          let ndc = vec3<f32>((f32(pixel.x) + 0.5) / size.x * 2.0 - 1.0, 1.0 - (f32(pixel.y) + 0.5) / size.y * 2.0, d * 2.0 - 1.0);
          let e = fr.inverseProjection * vec4<f32>(ndc, 1.0);
          return vec4<f32>(e.xyz / e.w, d);
        }
        @fragment
        fn fs(in: QOut) -> @location(0) vec4<f32> {
          let size = vec2<f32>(textureDimensions(depthMap));
          let pixel = vec2<i32>(in.pos.xy);
          let centre = eye_at(pixel, size);
          if (centre.w >= 1.0) { return vec4<f32>(1.0); }
          // 2 mm in world units projected to pixels at this depth (perspective: divide by the eye distance)
          let radiusMm = 2.0;
          let probe = fr.inverseProjection * vec4<f32>(0.0, 0.0, centre.w * 2.0 - 1.0, 1.0);
          let pxPerMm = size.y * 0.5 / max(length((fr.inverseProjection * vec4<f32>(0.0, 1.0, centre.w * 2.0 - 1.0, 1.0)).xyz
              / (fr.inverseProjection * vec4<f32>(0.0, 1.0, centre.w * 2.0 - 1.0, 1.0)).w - probe.xyz / probe.w), 1e-4);
          let radiusPx = clamp(radiusMm * pxPerMm, 2.0, 48.0);
          // surface normal from the neighbouring depths: samples count only above the tangent plane (no self-occlusion
          // of the curved tube surface), weighted by how far above it they rise
          let right = eye_at(clamp(pixel + vec2<i32>(1, 0), vec2<i32>(0), vec2<i32>(size) - vec2<i32>(1)), size).xyz;
          let up = eye_at(clamp(pixel + vec2<i32>(0, -1), vec2<i32>(0), vec2<i32>(size) - vec2<i32>(1)), size).xyz;
          var normal = normalize(cross(right - centre.xyz, up - centre.xyz));
          if (dot(normal, -centre.xyz) < 0.0) { normal = -normal; }
          var occluded = 0.0;
          for (var k = 0u; k < 16u; k = k + 1u) {
            let a = f32(k) * 2.399963 + f32((pixel.x & 3) * 4 + (pixel.y & 3)) * 0.3927;   // golden-angle spiral, 4 x 4 rotation tile
            let r = radiusPx * sqrt((f32(k) + 0.5) / 16.0);
            let q = clamp(pixel + vec2<i32>(i32(cos(a) * r), i32(sin(a) * r)), vec2<i32>(0), vec2<i32>(size) - vec2<i32>(1));
            let sample = eye_at(q, size);
            if (sample.w >= 1.0) { continue; }
            let v = sample.xyz - centre.xyz;
            let distance = length(v);
            if (distance < 1e-4 || distance > radiusMm * 2.0) { continue; }
            let rise = dot(v, normal) / distance;
            occluded += max(rise - 0.25, 0.0) / 0.75 * (1.0 - distance / (radiusMm * 2.0));
          }
          let ao = max(1.0 - fr.shadowParams.w * occluded / 16.0, 0.0);
          return vec4<f32>(ao, ao, ao, 1.0);
        }
        """;

    /// <summary>Layers style, after the main pass: lines of alternating filaments beat against the pixel grid as zebra stripes and
    /// moire once two layers span less than ~4 pixels. There the colour is replaced by its box average over one layer either side
    /// along the screen direction of the layer stack (full below 1.2 px per layer, faded out by 2.2 px). Edge-aware: a partly covered
    /// pixel is left alone, and each tap only uses fully covered texels on the same surface (eye depth within four layers).</summary>
    public const string LayerColour = FrameStruct + """
        @group(0) @binding(1) var depthMap: texture_depth_multisampled_2d;
        @group(0) @binding(2) var colorMap: texture_2d<f32>;
        struct QOut { @builtin(position) pos: vec4<f32> };
        @vertex
        fn vs(@builtin(vertex_index) vi: u32) -> QOut {
          var corners = array<vec2<f32>, 3>(vec2<f32>(-1.0, -1.0), vec2<f32>(3.0, -1.0), vec2<f32>(-1.0, 3.0));
          var out: QOut;
          out.pos = vec4<f32>(corners[vi], 0.0, 1.0);
          return out;
        }
        fn eye_at(q: vec2<i32>, size: vec2<f32>) -> vec4<f32> {
          let d = textureLoad(depthMap, q, 0);
          let ndc = vec3<f32>((f32(q.x) + 0.5) / size.x * 2.0 - 1.0, 1.0 - (f32(q.y) + 0.5) / size.y * 2.0, d * 2.0 - 1.0);
          let e = fr.inverseProjection * vec4<f32>(ndc, 1.0);
          return vec4<f32>(e.xyz / e.w, d);
        }
        // bilinear sample at `at` (pixel coordinates) from the texels that are fully covered and on the centre's surface;
        // w = 0 when none qualifies
        fn same_surface(at: vec2<f32>, size: vec2<f32>, z: f32, limit: f32) -> vec4<f32> {
          let base = floor(at - 0.5);
          let f = at - 0.5 - base;
          var sum = vec4<f32>(0.0);
          var weight = 0.0;
          for (var i = 0; i < 4; i = i + 1) {
            let o = vec2<i32>(i & 1, i >> 1);
            let q = vec2<i32>(base) + o;
            if (any(q < vec2<i32>(0)) || any(q >= vec2<i32>(size))) { continue; }
            let w = select(1.0 - f.x, f.x, o.x == 1) * select(1.0 - f.y, f.y, o.y == 1);
            let colour = textureLoad(colorMap, q, 0);
            if (w <= 0.0 || colour.a < 0.99) { continue; }
            let p = eye_at(q, size);
            if (p.w >= 1.0 || abs(p.z - z) > limit) { continue; }
            sum += vec4<f32>(colour.rgb * w, 0.0);
            weight += w;
          }
          return vec4<f32>(sum.rgb, weight);
        }
        @fragment
        fn fs(in: QOut) -> @location(0) vec4<f32> {
          let size = vec2<f32>(textureDimensions(colorMap));
          let pixel = vec2<i32>(in.pos.xy);
          let centre = textureLoad(colorMap, pixel, 0);
          if (centre.a < 0.99 || fr.bedMin.w <= 0.0) { return centre; }
          let c = eye_at(pixel, size);
          if (c.w >= 1.0) { return centre; }
          let rotation = mat3x3<f32>(fr.view[0].xyz, fr.view[1].xyz, fr.view[2].xyz);
          let world = transpose(rotation) * (c.xyz - fr.view[3].xyz);
          // The next layer lies up the surface, not straight up: on a slanted wall (a flared tower) it is also offset
          // sideways, and the plain z step misjudges pitch and direction there - a box that no longer spans exactly two
          // layers leaves herringbone moire. Surface normal from the depth 3 px around (planar at this scale), the line
          // runs level across it, the stack climbs the surface across the line by one layer height in z.
          var step = layer_step(world, size);
          let top = vec2<i32>(size) - vec2<i32>(1);
          let px = eye_at(clamp(pixel + vec2<i32>(3, 0), vec2<i32>(0), top), size);
          let nx = eye_at(clamp(pixel - vec2<i32>(3, 0), vec2<i32>(0), top), size);
          let py = eye_at(clamp(pixel - vec2<i32>(0, 3), vec2<i32>(0), top), size);
          let ny = eye_at(clamp(pixel + vec2<i32>(0, 3), vec2<i32>(0), top), size);
          let flat = 4.0 * fr.bedMin.w + 3.0;
          if (max(max(px.w, nx.w), max(py.w, ny.w)) < 1.0 && abs(px.z - nx.z) < flat && abs(py.z - ny.z) < flat) {
            let n = transpose(rotation) * normalize(cross(px.xyz - nx.xyz, py.xyz - ny.xyz));
            let level = cross(vec3<f32>(0.0, 0.0, 1.0), n);
            if (dot(level, level) > 1e-4) {
              var climb = normalize(cross(n, normalize(level)));
              if (climb.z < 0.0) { climb = -climb; }
              if (climb.z > 0.15) {
                let a = to_clip(world);
                let b = to_clip(world + climb * (fr.bedMin.w / climb.z));
                let d = (vec2<f32>(b.x / b.w, -b.y / b.w) - vec2<f32>(a.x / a.w, -a.y / a.w)) * 0.5 * size;
                step = vec3<f32>(d, length(d));
              }
            }
          }
          let amount = 1.0 - smoothstep(0.8, 1.3, step.z);
          if (amount < 0.01) { return centre; }
          let reach = max(step.z, 1.5);
          let dir = select(vec2<f32>(0.0, -1.0), step.xy / step.z, step.z > 1e-4);
          let limit = 4.0 * fr.bedMin.w;
          var sum = centre.rgb;
          var weights = 1.0;
          for (var k = 1; k <= 4; k = k + 1) {
            for (var s = -1.0; s <= 1.0; s = s + 2.0) {
              let tap = same_surface(in.pos.xy + dir * (reach * f32(k) / 4.0) * s, size, c.z, limit);
              if (tap.w > 0.5) { sum += tap.rgb / tap.w; weights += 1.0; }
            }
          }
          return vec4<f32>(mix(centre.rgb, sum / weights, amount), centre.a);
        }
        """;

    /// <summary>The depth with the layer steps filtered out, for the normals of the surface styles and the ambient occlusion: a
    /// separable tent filter (fs_h: multisampled depth and surface id, sample 0 -> RG32F, fs_v: RG32F -> RG32F; r the depth, g the
    /// surface id) over half the smoothing distance on each side, so layer bumps average away instead of forming moire rings. NDC
    /// depth is affine in screen space on a plane, so planes come out exact. Edge-aware: each side stops at a depth jump
    /// (SurfaceEdges) or at a tap of another surface_id (a support tip 0.1-0.3 mm under the part cannot be told from layer bumps by
    /// depth); the bed and background are left out; fs_h closes one- or two-pixel cracks between stacked lines.</summary>
    public const string DepthSmooth = FrameStruct + SurfaceEdges + """
        @group(0) @binding(1) var depthMap: texture_depth_multisampled_2d;
        @group(0) @binding(2) var partial: texture_2d<f32>;   // r: depth, g: surface id (fs_h's output)
        @group(0) @binding(3) var idMap: texture_multisampled_2d<u32>;   // surface_id per sample: sample 0, as the depth
        struct QOut { @builtin(position) pos: vec4<f32> };
        @vertex
        fn vs(@builtin(vertex_index) vi: u32) -> QOut {
          var corners = array<vec2<f32>, 3>(vec2<f32>(-1.0, -1.0), vec2<f32>(3.0, -1.0), vec2<f32>(-1.0, 3.0));
          var out: QOut;
          out.pos = vec4<f32>(corners[vi], 0.0, 1.0);
          return out;
        }
        fn eye_depth(d: f32) -> f32 {
          let z = d * 2.0 - 1.0;
          let ip = fr.inverseProjection;
          return (ip[2].z * z + ip[3].z) / (ip[2].w * z + ip[3].w);
        }
        // depth (x) and surface id (y) of a pixel: sample 0 of the multisampled targets in fs_h, the partial result in fs_v
        fn read(q: vec2<i32>, first: bool) -> vec2<f32> {
          if (first) { return vec2<f32>(textureLoad(depthMap, q, 0), f32(textureLoad(idMap, q, 0).r)); }
          return textureLoad(partial, q, 0).rg;
        }
        // A crack: one or two pixels (along y or x) farther than both sides, which agree with each other in depth and
        // surface -> their mean depth and their surface (sample 0 saw past them to whatever lies behind). Farther by a
        // quarter of the smoothing distance, or by anything when the pixel shows another surface: between the lines of a
        // support interface sample 0 sees the part 0.2 mm behind it, which would leave specks of the part in the interface.
        fn closed(pixel: vec2<i32>, s: vec2<f32>, top: vec2<i32>, limit: f32) -> vec2<f32> {
          let z = eye_depth(s.x);
          for (var axis = 0; axis < 2; axis = axis + 1) {
            let dir = select(vec2<i32>(0, 1), vec2<i32>(1, 0), axis == 1);
            for (var w = 0; w < 3; w = w + 1) {   // sides at -1 / +1, -1 / +2, -2 / +1
              let a = read(clamp(pixel - dir * select(1, 2, w == 2), vec2<i32>(0), top), true);
              let b = read(clamp(pixel + dir * select(1, 2, w == 1), vec2<i32>(0), top), true);
              let za = eye_depth(a.x); let zb = eye_depth(b.x);
              // eye z is negative in front of the camera: nearer is larger
              let behind = min(za, zb) - z;
              if (a.x < 1.0 && b.x < 1.0 && a.y == b.y && abs(za - zb) < 0.25 * limit
                  && (behind > 0.25 * limit || (s.y != a.y && behind > 0.0))) {
                return vec2<f32>(0.5 * (a.x + b.x), a.y);
              }
            }
          }
          return s;
        }
        fn smooth_along(pixel: vec2<i32>, dir: vec2<i32>, first: bool) -> vec2<f32> {
          let size = vec2<f32>(textureDimensions(depthMap));
          let top = vec2<i32>(size) - vec2<i32>(1);
          let limit = fr.look[0].x;
          var centre = read(pixel, first);
          if (first) { centre = closed(pixel, centre, top, limit); }
          let d = centre.x;
          let id = centre.y;
          if (d >= 1.0) { return vec2<f32>(1.0, 0.0); }
          if (on_bed(pixel, d, size)) { return centre; }   // the bed keeps its own depth: it is not lit as the surface
          let probe = fr.inverseProjection * vec4<f32>(0.0, 1.0, d * 2.0 - 1.0, 1.0);
          let origin = fr.inverseProjection * vec4<f32>(0.0, 0.0, d * 2.0 - 1.0, 1.0);
          let pxPerMm = size.y * 0.5 / max(length(probe.xyz / probe.w - origin.xyz / origin.w), 1e-4);
          // at least 4 px: zoomed out the lines are a pixel apart and the depth samples alias at pixel scale themselves
          let radius = clamp(0.5 * limit * pxPerMm, 4.0, 48.0);
          let zc = eye_depth(d);
          var sum = d;
          var weights = 1.0;
          for (var s = -1; s <= 1; s = s + 2) {
            var previous = zc;
            var lastOffset = 0;
            var misses = 0;
            for (var k = 1; k <= 12; k = k + 1) {
              let offset = i32(round(f32(k) * radius / 12.0));
              let q = pixel + dir * (offset * s);
              if (any(q < vec2<i32>(0)) || any(q > top)) { break; }
              let sq = read(q, first);
              let dq = sq.x;
              if (dq >= 1.0 || on_bed(q, dq, size)) { break; }
              let zq = eye_depth(dq);
              let w = 1.0 - f32(k) / 13.0;
              // up to two taps past a step (a groove between layers seen at a grazing angle) may still land on the
              // same surface; a third in a row is a silhouette. The slope allowance counts one tap's sideways distance
              // only, so skipping does not widen it onto a surface just behind. A tap of another surface (surface_id:
              // the support under the part, however close in depth) is a step as well.
              let sideways = f32(offset - lastOffset) / pxPerMm;
              lastOffset = offset;
              if (sq.y != id || !same_surface(abs(zq - previous), sideways, limit)) {
                misses = misses + 1;
                if (misses > 2) { break; }
                continue;
              }
              misses = 0;
              sum += dq * w; weights += w;
              previous = zq;
            }
          }
          return vec2<f32>(sum / weights, id);
        }
        // RG32F: r the smoothed depth, g the pixel's surface id (cracks: the surface around them)
        @fragment
        fn fs_h(in: QOut) -> @location(0) vec4<f32> { return vec4<f32>(smooth_along(vec2<i32>(in.pos.xy), vec2<i32>(1, 0), true), 0.0, 1.0); }
        @fragment
        fn fs_v(in: QOut) -> @location(0) vec4<f32> { return vec4<f32>(smooth_along(vec2<i32>(in.pos.xy), vec2<i32>(0, 1), false), 0.0, 1.0); }
        """;

    /// <summary>Edge test shared by the depth smoothing and the surface pass. Two neighbouring samples lie on one surface when the
    /// depth step stays under a floor (0.6 x the smoothing distance) plus 4 x their sideways distance (a surface up to about 76
    /// degrees from the eye); larger steps are a silhouette. On the smoothed depth the test is tighter: 0.4 x plus 2 x sideways (about
    /// 63 degrees). The bed (world z below -0.015; drawn at -0.02) is never part of the surface. Mirrored on the CPU by
    /// <see cref="SurfaceEdge"/> (keep the two in step; a test compares them).</summary>
    private const string SurfaceEdges = """
        const EDGE_SLOPE = 4.0;
        const EDGE_FLOOR = 0.6;
        const SMOOTH_EDGE_SLOPE = 2.0;
        const SMOOTH_EDGE_FLOOR = 0.4;
        fn same_surface(jumpMm: f32, sidewaysMm: f32, smoothingMm: f32) -> bool {
          return jumpMm <= EDGE_FLOOR * smoothingMm + EDGE_SLOPE * sidewaysMm;
        }
        // the same on the smoothed depth, which has no layer bumps left: a tighter floor and slope
        fn same_smoothed_surface(jumpMm: f32, sidewaysMm: f32, smoothingMm: f32) -> bool {
          return jumpMm <= SMOOTH_EDGE_FLOOR * smoothingMm + SMOOTH_EDGE_SLOPE * sidewaysMm;
        }
        fn on_bed(pixel: vec2<i32>, d: f32, size: vec2<f32>) -> bool {
          let ndc = vec3<f32>((f32(pixel.x) + 0.5) / size.x * 2.0 - 1.0, 1.0 - (f32(pixel.y) + 0.5) / size.y * 2.0, d * 2.0 - 1.0);
          let e = fr.inverseProjection * vec4<f32>(ndc, 1.0);
          // world z of the eye point: transpose(view rotation) x (eye - view translation), its third row
          return dot(fr.view[2].xyz, e.xyz / e.w - fr.view[3].xyz) < -0.015;
        }
        """;

    /// <summary>Surface pass of the surface styles: lights the resolved line colour with a normal fitted to the depth over a world
    /// distance of a few layers, so the layer steps vanish; shadows from the shadow map. The bed (below the lowest line) and the
    /// background pass through, or, for a style with its own scene, go over its background gradient.</summary>
    public const string Surface = FrameStruct + SurfaceEdges + """
        @group(0) @binding(1) var depthMap: texture_depth_multisampled_2d;
        @group(0) @binding(2) var colorMap: texture_2d<f32>;
        @group(0) @binding(3) var smoothDepth: texture_2d<f32>;   // DepthSmooth: the layer steps filtered out
        // PreviewEnvironment: the studio prefiltered by roughness (mip = roughness x 4) and its diffuse irradiance (mean 1)
        @group(0) @binding(4) var envSpecular: texture_cube<f32>;
        @group(0) @binding(5) var envDiffuse: texture_cube<f32>;
        @group(0) @binding(6) var envSampler: sampler;
        @group(0) @binding(7) var idMap: texture_multisampled_2d<u32>;   // surface_id per sample (sample 0, as the depth)
        fn highlight_shoulder(c: vec3<f32>) -> vec3<f32> {
          let m = max(max(c.r, c.g), c.b);
          if (m <= 0.85) { return c; }
          return c * ((0.85 + 0.2 * (1.0 - exp(-(m - 0.85) / 0.2))) / m);
        }
        // split-sum environment BRDF, analytic fit (Karis, "Physically based shading on mobile"): scale and bias of F0
        fn env_brdf(roughness: f32, nv: f32) -> vec2<f32> {
          let r = roughness * vec4<f32>(-1.0, -0.0275, -0.572, 0.022) + vec4<f32>(1.0, 0.0425, 1.04, -0.04);
          let a004 = min(r.x * r.x, exp2(-9.28 * nv)) * r.x + r.y;
          return vec2<f32>(-1.04, 1.04) * a004 + r.zw;
        }
        struct QOut { @builtin(position) pos: vec4<f32> };
        @vertex
        fn vs(@builtin(vertex_index) vi: u32) -> QOut {
          var corners = array<vec2<f32>, 3>(vec2<f32>(-1.0, -1.0), vec2<f32>(3.0, -1.0), vec2<f32>(-1.0, 3.0));
          var out: QOut;
          out.pos = vec4<f32>(corners[vi], 0.0, 1.0);
          return out;
        }
        fn eye_at(pixel: vec2<i32>, size: vec2<f32>) -> vec4<f32> {
          let q = clamp(pixel, vec2<i32>(0), vec2<i32>(size) - vec2<i32>(1));
          let d = textureLoad(depthMap, q, 0);
          let ndc = vec3<f32>((f32(q.x) + 0.5) / size.x * 2.0 - 1.0, 1.0 - (f32(q.y) + 0.5) / size.y * 2.0, d * 2.0 - 1.0);
          let e = fr.inverseProjection * vec4<f32>(ndc, 1.0);
          return vec4<f32>(e.xyz / e.w, d);
        }
        fn smooth_at(pixel: vec2<i32>, size: vec2<f32>) -> vec4<f32> {
          let q = clamp(pixel, vec2<i32>(0), vec2<i32>(size) - vec2<i32>(1));
          let d = textureLoad(smoothDepth, q, 0).r;
          let ndc = vec3<f32>((f32(q.x) + 0.5) / size.x * 2.0 - 1.0, 1.0 - (f32(q.y) + 0.5) / size.y * 2.0, d * 2.0 - 1.0);
          let e = fr.inverseProjection * vec4<f32>(ndc, 1.0);
          return vec4<f32>(e.xyz / e.w, d);
        }
        // the pixel's surface (surface_id) as DepthSmooth settled it: a crack takes the surface around it
        fn id_at(pixel: vec2<i32>, size: vec2<f32>) -> u32 {
          return u32(textureLoad(smoothDepth, clamp(pixel, vec2<i32>(0), vec2<i32>(size) - vec2<i32>(1)), 0).g + 0.5);
        }
        // The colour filter's surfaces: the surface ids with the model's filaments as one. Two filaments of the model meet
        // only where they are printed fused, layer on layer (a Z gap is the support's alone): there the filter is the
        // antialiasing of the colour border's layer steps it is for. The support, its interface, the tower stay apart.
        fn colour_class(id: u32) -> u32 { return select(id, 1u, id >= 1u && id <= 32u); }
        // bilinear colour at `at` (pixel coordinates) from the texels of colour class `key` within the smoothing distance
        // of eye depth z: rgb premultiplied plus coverage, w the weight found (0: none qualifies)
        struct Tap { colour: vec4<f32>, weight: f32 };
        fn colour_of_surface(at: vec2<f32>, size: vec2<f32>, key: u32, z: f32) -> Tap {
          let base = floor(at - 0.5);
          let f = at - 0.5 - base;
          var t: Tap;
          t.colour = vec4<f32>(0.0); t.weight = 0.0;
          for (var i = 0; i < 4; i = i + 1) {
            let o = vec2<i32>(i & 1, i >> 1);
            let q = vec2<i32>(base) + o;
            if (any(q < vec2<i32>(0)) || any(q >= vec2<i32>(size))) { continue; }
            let w = select(1.0 - f.x, f.x, o.x == 1) * select(1.0 - f.y, f.y, o.y == 1);
            if (w <= 0.0 || colour_class(id_at(q, size)) != key) { continue; }
            let p = smooth_at(q, size);
            if (!on_surface(q, p, size) || abs(p.z - z) >= fr.look[0].x) { continue; }
            t.colour += textureLoad(colorMap, q, 0) * w; t.weight += w;
          }
          return t;
        }
        // Colour borders between filaments jump from layer to layer, while the surface styles smooth the layer steps
        // away: the jumps read as saw teeth. The unlit colour is averaged along the screen direction of the layer stack
        // over about half a layer either side (1 to 2 pixels: a pixel-scale antialiasing of the steps, no
        // wider than the layers themselves when zoomed in), over the same surface only (colour_class, and smoothed depth
        // within the smoothing distance): never from the support, its interface or the tower into the part or back.
        // It mixes neighbouring colours only, so no colour region appears that is not there. A crack pixel (sample 0
        // saw past the surface to another one behind: its resolved colour is partly or wholly that one's) does not count
        // its own colour; it takes its surface's around it.
        fn layer_filtered_albedo(pixel: vec2<i32>, size: vec2<f32>) -> vec4<f32> {
          let centre = textureLoad(colorMap, pixel, 0);
          let c = smooth_at(pixel, size);
          if (c.w >= 1.0 || !on_surface(pixel, c, size)) { return centre; }
          let id = id_at(pixel, size);
          let own = textureLoad(idMap, pixel, 0).r == id;
          var sum = select(vec4<f32>(0.0), centre, own);
          var weights = select(0.0, 1.0, own);
          if (fr.bedMin.w > 0.0) {
            let rotation = mat3x3<f32>(fr.view[0].xyz, fr.view[1].xyz, fr.view[2].xyz);
            let step = layer_step(transpose(rotation) * (c.xyz - fr.view[3].xyz), size);
            let reach = clamp(0.6 * step.z, 1.0, 2.0);
            let dir = select(vec2<f32>(0.0, -1.0), step.xy / step.z, step.z > 1e-4);
            for (var k = 1; k <= 3; k = k + 1) {
              let w = 1.0 - f32(k) / 4.0;
              for (var s = -1.0; s <= 1.0; s = s + 2.0) {
                let tap = colour_of_surface(vec2<f32>(pixel) + 0.5 + dir * (reach * f32(k) / 3.0) * s, size, colour_class(id), c.z);
                if (tap.weight > 0.0) { sum += tap.colour / tap.weight * w; weights += w; }
              }
            }
          }
          if (weights <= 0.0) {
            // a crack with no tap on its surface: its 8 neighbours of that surface
            for (var k = 0; k < 9; k = k + 1) {
              let q = pixel + vec2<i32>(k % 3 - 1, k / 3 - 1);
              let tap = colour_of_surface(vec2<f32>(q) + 0.5, size, colour_class(id), c.z);
              if (k != 4 && tap.weight > 0.0) { sum += tap.colour / tap.weight; weights += 1.0; }
            }
          }
          if (weights <= 0.0) { return centre; }
          return sum / weights;
        }
        // a sample of the surface: not background, not the bed
        fn on_surface(pixel: vec2<i32>, p: vec4<f32>, size: vec2<f32>) -> bool {
          return p.w < 1.0 && !on_bed(clamp(pixel, vec2<i32>(0), vec2<i32>(size) - vec2<i32>(1)), p.w, size);
        }
        // the step from a to b (eye space, smoothed depth) crosses no silhouette: SurfaceEdges on its depth and
        // sideways parts
        fn continues(a: vec3<f32>, b: vec3<f32>, smoothingMm: f32) -> bool {
          let ray = normalize(a);
          let step = b - a;
          let along = dot(step, ray);
          return same_smoothed_surface(abs(along), length(step - along * ray), smoothingMm);
        }
        // Area-weighted normals of two fans through 8 rays around the centre, out to r and to r / 2 pixels (a plane fit
        // over the disc): across a terrace of layer steps they give the slope, not the treads. Each ray is walked out in
        // quarters of r and ends before the first silhouette (SurfaceEdges) or at the background or bed, so a thin trunk
        // fits its own surface, not the trunk or part beside or behind it; rays that end at the centre break the fan.
        // A pixel of another surface (surface_id) ends a ray too, however close in depth: the part's underside does not
        // fit the support tip 0.2 mm under it. Returns outer + 4 x inner.
        fn fan_normal(pixel: vec2<i32>, size: vec2<f32>, c: vec4<f32>, r: f32, smoothingMm: f32, id: u32) -> vec3<f32> {
          var outer = vec3<f32>(0.0); var inner = vec3<f32>(0.0);
          var previousOuter = vec3<f32>(0.0); var previousInner = vec3<f32>(0.0);
          var haveOuter = false; var haveInner = false;
          for (var k = 0u; k <= 8u; k = k + 1u) {
            let a = f32(k % 8u) * 0.7853982 + 0.3926991;
            let direction = vec2<f32>(cos(a), -sin(a));
            var last = c.xyz;
            var reachedInner = vec3<f32>(0.0); var okInner = false;
            var reachedOuter = vec3<f32>(0.0); var okOuter = false;
            for (var j = 1; j <= 4; j = j + 1) {
              let q = pixel + vec2<i32>(round(direction * (r * f32(j) * 0.25)));
              let p = smooth_at(q, size);
              if (!on_surface(q, p, size) || id_at(q, size) != id || !continues(last, p.xyz, smoothingMm)) { break; }
              last = p.xyz;
              reachedOuter = p.xyz - c.xyz; okOuter = true;
              if (j <= 2) { reachedInner = reachedOuter; okInner = true; }
            }
            if (okOuter && haveOuter) { outer += cross(previousOuter, reachedOuter); }
            if (okInner && haveInner) { inner += cross(previousInner, reachedInner); }
            haveOuter = okOuter; previousOuter = reachedOuter;
            haveInner = okInner; previousInner = reachedInner;
          }
          return outer + inner * 4.0;
        }
        @fragment
        fn fs(in: QOut) -> @location(0) vec4<f32> {
          let size = vec2<f32>(textureDimensions(colorMap));
          let pixel = vec2<i32>(in.pos.xy);
          let albedo = layer_filtered_albedo(pixel, size);
          var lit = shade_surface(pixel, size, albedo);
          let outline = fr.look[10].w;
          if (outline > 0.0 && lit.a > 0.0) { lit = vec4<f32>(mix(lit.rgb, fr.look[11].rgb * lit.a, outline_amount(pixel, size, outline)), lit.a); }
          if (!own_scene()) { return lit; }
          // own scene: everything (premultiplied, also the MSAA edges) over the vertical background gradient
          let background = mix(fr.look[5].rgb, fr.look[6].rgb, in.pos.y / size.y);
          return vec4<f32>(lit.rgb + background * (1.0 - lit.a), 1.0);
        }
        // D-PREV-STYLE-002 outline: a pixel of the surface is on the contour when, width pixels away in one of 8
        // directions, there is background, the bed, or a farther surface across a silhouette (SurfaceEdges, the looser
        // test, on the smoothed depth) - and still is 2 and 4 pixels further, so the cracks and holes up to about four pixels
        // wide of a sparse support pattern are not hatched over. One pixel further counts half: a soft outer pixel. Drawn on the
        // near side only, so the outer edge stays the MSAA silhouette; folds within one surface are not outlined (no
        // neighbour normals here).
        fn beyond_contour(c: vec4<f32>, pixel: vec2<i32>, size: vec2<f32>) -> bool {
          let p = smooth_at(pixel, size);
          if (!on_surface(pixel, p, size)) { return true; }
          // eye z is negative in front of the camera: farther is smaller. The looser test of the raw depth (about 76
          // degrees): the smoothed one (63) also fires on a surface turning away at a grazing angle (dark smears).
          if (p.z >= c.z) { return false; }
          let ray = normalize(c.xyz);
          let step = p.xyz - c.xyz;
          let along = dot(step, ray);
          return !same_surface(abs(along), length(step - along * ray), fr.look[0].x);
        }
        fn outline_amount(pixel: vec2<i32>, size: vec2<f32>, width: f32) -> f32 {
          let c = smooth_at(pixel, size);
          if (!on_surface(pixel, c, size)) { return 0.0; }
          var amount = 0.0;
          for (var k = 0u; k < 8u; k = k + 1u) {
            let direction = vec2<f32>(cos(f32(k) * 0.7853982), sin(f32(k) * 0.7853982));
            for (var ring = 0; ring < 2; ring = ring + 1) {
              let r = max(width, 1.0) + f32(ring);
              if (beyond_contour(c, pixel + vec2<i32>(round(direction * r)), size)
                  && beyond_contour(c, pixel + vec2<i32>(round(direction * (r + 2.0))), size)
                  && beyond_contour(c, pixel + vec2<i32>(round(direction * (r + 4.0))), size)) {
                amount = max(amount, select(1.0, 0.5, ring == 1));
                break;
              }
            }
          }
          return amount;
        }
        // the option markers, resolved into the colour texture after the surface pass, over the output (premultiplied)
        @fragment
        fn fs_over(in: QOut) -> @location(0) vec4<f32> { return textureLoad(colorMap, vec2<i32>(in.pos.xy), 0); }
        fn grain_hash(p: vec3<i32>) -> f32 {
          var h = (u32(p.x) * 73856093u) ^ (u32(p.y) * 19349663u) ^ (u32(p.z) * 83492791u);
          h = (h ^ (h >> 13u)) * 1274126177u;
          h = h ^ (h >> 16u);
          return f32(h & 0xffffu) / 32767.5 - 1.0;
        }
        // analytic gradient of 3D value noise (values -1..1 on integer lattice points, quintic blend) at p in cells
        fn grain_gradient(p: vec3<f32>) -> vec3<f32> {
          let i = vec3<i32>(floor(p));
          let f = fract(p);
          let u = f * f * f * (f * (f * 6.0 - 15.0) + 10.0);
          let du = 30.0 * f * f * (f * (f - 2.0) + 1.0);
          let a = grain_hash(i); let b = grain_hash(i + vec3<i32>(1, 0, 0));
          let c = grain_hash(i + vec3<i32>(0, 1, 0)); let d = grain_hash(i + vec3<i32>(1, 1, 0));
          let e = grain_hash(i + vec3<i32>(0, 0, 1)); let g = grain_hash(i + vec3<i32>(1, 0, 1));
          let h = grain_hash(i + vec3<i32>(0, 1, 1)); let k = grain_hash(i + vec3<i32>(1, 1, 1));
          let k1 = b - a; let k2 = c - a; let k3 = e - a; let k4 = a - b - c + d;
          let k5 = a - c - e + h; let k6 = a - b - e + g; let k7 = -a + b + c - d + e - g - h + k;
          return du * vec3<f32>(k1 + k4 * u.y + k6 * u.z + k7 * u.y * u.z, k2 + k5 * u.z + k4 * u.x + k7 * u.z * u.x,
                                k3 + k6 * u.x + k5 * u.y + k7 * u.x * u.y);
        }
        // Grain: the slope of a bump of height grain x cell (two octaves) across the normal (eye space), each octave faded
        // in from 3 to 6 pixels per cell (finer reads as sand); world space, so it stays on the part when the camera moves. Zero when off.
        fn grain_tilt(n: vec3<f32>, world: vec3<f32>, rotation: mat3x3<f32>, pxPerMm: f32) -> vec3<f32> {
          let amount = fr.look[3].w; let cell = fr.look[5].w;
          let cellPx = cell * pxPerMm;
          if (amount <= 0.0 || cellPx < 3.0) { return vec3<f32>(0.0); }
          let p = world / cell;
          let slope = grain_gradient(p) * smoothstep(3.0, 6.0, cellPx)
            + grain_gradient(p * 2.03 + vec3<f32>(17.3, 5.1, 9.7)) * 0.5 * smoothstep(3.0, 6.0, cellPx * 0.5);
          let tilt = rotation * slope;
          return amount * (tilt - dot(tilt, n) * n);
        }
        fn shade_surface(pixel: vec2<i32>, size: vec2<f32>, albedo: vec4<f32>) -> vec4<f32> {
          // the smoothed depth: DepthSmooth closed the cracks between stacked lines, where sample 0 sees past them
          let c = smooth_at(pixel, size);
          if (c.w >= 1.0) { return albedo; }
          let rotation = mat3x3<f32>(fr.view[0].xyz, fr.view[1].xyz, fr.view[2].xyz);
          let world = transpose(rotation) * (c.xyz - fr.view[3].xyz);
          if (world.z < -0.015) { return albedo; }   // the bed (z = -0.02) keeps its own shading
          let p0 = fr.look[0]; let p1 = fr.look[1]; let p2 = fr.look[2]; let p3 = fr.look[3]; let p4 = fr.look[4];
          // fans of half and the full smoothing distance (default 1.2 mm, six 0.2 mm layers) in pixels at this depth: wide
          // enough for the terraces of shallow slopes, where a layer steps far sideways
          let probe = fr.inverseProjection * vec4<f32>(0.0, 1.0, c.w * 2.0 - 1.0, 1.0);
          let origin = fr.inverseProjection * vec4<f32>(0.0, 0.0, c.w * 2.0 - 1.0, 1.0);
          let pxPerMm = size.y * 0.5 / max(length(probe.xyz / probe.w - origin.xyz / origin.w), 1e-4);
          let r = clamp(p0.x * pxPerMm, 2.0, 40.0);
          // fans over the smoothed depth (DepthSmooth): the stacked lines' bumps are filtered out before the plane fit
          let cs = c;
          let id = id_at(pixel, size);
          var sum = fan_normal(pixel, size, cs, r, p0.x, id);
          if (dot(sum, sum) < 1e-12) {
            // no fan (a feature a pixel or two wide): per axis the one-sided neighbour on the same surface (surface_id),
            // the nearer in depth when both or neither are
            let right = smooth_at(pixel + vec2<i32>(1, 0), size).xyz - cs.xyz; let left = cs.xyz - smooth_at(pixel - vec2<i32>(1, 0), size).xyz;
            let up = smooth_at(pixel - vec2<i32>(0, 1), size).xyz - cs.xyz; let down = cs.xyz - smooth_at(pixel + vec2<i32>(0, 1), size).xyz;
            let ray = normalize(cs.xyz);
            let rightOwn = id_at(pixel + vec2<i32>(1, 0), size) == id; let leftOwn = id_at(pixel - vec2<i32>(1, 0), size) == id;
            let upOwn = id_at(pixel - vec2<i32>(0, 1), size) == id; let downOwn = id_at(pixel + vec2<i32>(0, 1), size) == id;
            let useRight = select(rightOwn, abs(dot(right, ray)) <= abs(dot(left, ray)), rightOwn == leftOwn);
            let useUp = select(upOwn, abs(dot(up, ray)) <= abs(dot(down, ray)), upOwn == downOwn);
            sum = cross(select(left, right, useRight), select(down, up, useUp));
          }
          var n = normalize(sum);
          if (dot(n, -c.xyz) < 0.0) { n = -n; }
          let worldN = transpose(rotation) * n;   // the smooth normal: shadow lookup (grain only shades)
          // shadow lookup on the smoothed surface, lifted clear of the stacked lines' bumps: from the line surface itself
          // the steps shadow each other (dark rings at every layer under a grazing key light)
          let shadowAt = transpose(rotation) * (cs.xyz - fr.view[3].xyz) + worldN * 0.2;
          // grain: full on the highlights, 40 % on the diffuse light (the colour stays even, the sheen breaks up)
          let tilt = grain_tilt(n, world, rotation, pxPerMm);
          var nd = n;
          if (dot(tilt, tilt) > 0.0) { nd = normalize(n - 0.4 * tilt); n = normalize(n - tilt); }
          let v = -normalize(c.xyz);
          let lit = mix(1.0, key_light(shadowAt, worldN), p3.x);   // shadow depth
          let a = albedo.a;
          // colour: the line colour or a material colour, saturation, lightening toward white
          var base = mix(albedo.rgb, p4.rgb * a, p4.w);
          base = mix(vec3<f32>(dot(base, vec3<f32>(0.2126, 0.7152, 0.0722))), base, p2.z);
          base = base * (1.0 - p2.w) + vec3<f32>(p2.w) * a;
          // light: ambient (following the studio's irradiance by the environment light amount), wrapped key light, fill;
          // then highlight, sheen, Fresnel and the studio's reflection on top
          let envLight = fr.look[8].w;
          var ambient = p0.y;
          if (envLight > 0.0) {
            let irradiance = textureSampleLevel(envDiffuse, envSampler, nd, 0.0).rgb;
            ambient = p0.y * mix(1.0, dot(irradiance, vec3<f32>(0.2126, 0.7152, 0.0722)), envLight);
          }
          let key = clamp((dot(nd, LTOP) + p1.x) / (1.0 + p1.x), 0.0, 1.0);
          let nh = max(dot(n, normalize(LTOP + v)), 0.0);
          // D-PREV-STYLE-002 metallic: highlights and reflection take the base colour (premultiplied: white is a), the
          // diffuse goes down to a quarter (a full metal in the dark studio is black where it reflects the floor: the shape
          // would not read); 0 is the plastic formula
          let metallic = fr.look[9].y;
          let tint = mix(vec3<f32>(a), base, metallic);
          var color: vec3<f32>;
          if (fr.look[9].z > 0.5) {
            // toon: the key and fill light's share quantized into bands (the lowest is the flat ambient), a hard
            // highlight, no studio reflection, sheen or Fresnel; metallic only tints the highlight
            let steps = fr.look[9].w;
            let direct = p0.z + p0.w;
            var share = 0.0;
            if (direct > 0.0) { share = (p0.z * key * lit + p0.w * max(dot(nd, LFRONT), 0.0)) / direct; }
            let band = min(floor(share * steps), steps - 1.0) / (steps - 1.0);
            color = base * (p0.y + direct * band);
            if (p3.y > 0.5) { color = tone(color); }
            if (pow(nh, max(p1.z, 1.0)) * lit > 0.5) { color += tint * min(1.0, 2.0 * p1.y); }
          } else {
            color = base * ((ambient + p0.z * key * lit + p0.w * max(dot(nd, LFRONT), 0.0)) * (1.0 - 0.75 * metallic));
            if (p3.y > 0.5) { color = tone(color); }
            let spec = (p1.y * pow(nh, max(p1.z, 1.0)) + p1.w * pow(nh, max(p2.x, 1.0))) * lit;
            let fresnel = p2.y * pow(1.0 - max(dot(n, v), 0.0), 5.0);
            color += spec * tint + vec3<f32>(fresnel * a);
            // a metal without a reflection is black: metallic raises the reflection to at least its own value
            let reflection = max(fr.look[6].w, metallic);
            if (reflection > 0.0) {
              // dielectric plastic (F0 0.04): faint face-on, strong at grazing angles; metal: F0 the base colour; the
              // key's shadow dims it partly
              let roughness = fr.look[7].w;
              let nv = max(dot(n, v), 0.0);
              let studio = textureSampleLevel(envSpecular, envSampler, reflect(-v, n), roughness * 4.0).rgb;
              let ab = env_brdf(roughness, nv);
              let f0 = mix(vec3<f32>(0.04 * a), base, metallic);
              color += studio * ((f0 * ab.x + vec3<f32>(ab.y * a)) * (reflection * mix(1.0, lit, 0.6)));
            }
          }
          // soft shoulder above 0.85 on the brightest channel (hue kept, reaching 1 near 1.3): white filament keeps its shading instead of
          // clipping to flat white; darker and mid tones pass unchanged (the tone option has its own curve)
          if (p3.y <= 0.5 && a > 0.0) { color = highlight_shoulder(color / a) * a; }
          // rim light (a broad coloured edge, independent of the lights) and emission (independent of all lighting), on
          // top of the shoulder so they read on bright parts too
          let rim = fr.look[9].x;
          if (rim > 0.0) { color += fr.look[10].rgb * (rim * pow(1.0 - max(dot(n, v), 0.0), 2.0) * a); }
          let emission = fr.look[11].w;
          if (emission > 0.0) { color += select(fr.look[12].rgb * a, base, fr.look[12].x < 0.0) * emission; }
          return vec4<f32>(min(clamp(color, vec3<f32>(0.0), vec3<f32>(1.0)), vec3<f32>(a)), a);
        }
        """;

    /// <summary>Hi-Z for occlusion culling: the farthest depth of every 8 x 8 pixel tile over all samples of the multisampled depth
    /// phase A left.</summary>
    public const int HizTile = 8;
    public const string Hiz = """
        @group(0) @binding(0) var depthMap: texture_depth_multisampled_2d;
        @group(0) @binding(1) var hizOut: texture_storage_2d<r32float, write>;
        @compute @workgroup_size(8, 8)
        fn build(@builtin(global_invocation_id) id: vec3<u32>) {
          let size = textureDimensions(hizOut);
          if (id.x >= size.x || id.y >= size.y) { return; }
          let dsize = textureDimensions(depthMap);
          let samples = textureNumSamples(depthMap);
          var farthest = 0.0;
          for (var y = 0u; y < 8u; y = y + 1u) {
            for (var x = 0u; x < 8u; x = x + 1u) {
              let p = id.xy * 8u + vec2<u32>(x, y);
              if (p.x >= dsize.x || p.y >= dsize.y) { continue; }
              for (var s = 0u; s < samples; s = s + 1u) { farthest = max(farthest, textureLoad(depthMap, vec2<i32>(p), i32(s))); }
            }
          }
          textureStore(hizOut, vec2<i32>(id.xy), vec4<f32>(farthest, 0.0, 0.0, 1.0));
        }
        """;

    public const string Bed = FrameStruct + """
        struct BOut { @builtin(position) pos: vec4<f32>, @location(0) world: vec3<f32> };
        @vertex
        fn vs(@builtin(vertex_index) vi: u32) -> BOut {
          var corners = array<vec2<f32>, 6>(vec2<f32>(0.0, 0.0), vec2<f32>(1.0, 0.0), vec2<f32>(1.0, 1.0),
                                            vec2<f32>(0.0, 0.0), vec2<f32>(1.0, 1.0), vec2<f32>(0.0, 1.0));
          let t = corners[vi];
          let world = vec3<f32>(mix(fr.bedMin.x, fr.bedMax.x, t.x), mix(fr.bedMin.y, fr.bedMax.y, t.y), -0.02);
          var out: BOut;
          out.world = world;
          out.pos = to_clip(world);
          return out;
        }
        fn grid_line(world: vec2<f32>, spacing: f32, thickness: f32) -> f32 {
          let cell = world / spacing;
          let width = fwidth(cell) * thickness;
          let line = min(abs(fract(cell - 0.5) - 0.5) / max(width, vec2<f32>(1e-4)), vec2<f32>(1.0));
          return 1.0 - min(line.x, line.y);
        }
        @fragment
        fn fs(in: BOut) -> FOut { return out_with(bed_colour(in), 0u); }
        fn bed_colour(in: BOut) -> vec4<f32> {
          if (own_scene()) {
            // a style's own bed: dark plate, faint 10 mm and brighter 50 mm lines, catching the key light's shadows
            let grid = max(grid_line(in.world.xy, 10.0, 1.0) * 0.35, grid_line(in.world.xy, 50.0, 1.6));
            let base = mix(fr.look[7].rgb, fr.look[8].rgb, grid);
            let up = vec3<f32>(0.0, 0.0, 1.0);
            let facing = max(dot(normalize((fr.view * vec4<f32>(up, 0.0)).xyz), LTOP), 0.0);
            let lit = mix(1.0, key_light(in.world, up), 0.8 * facing);
            return vec4<f32>(base * (0.8 + 0.2 * facing) * lit, 1.0);
          }
          // 10 mm grid, anti-aliased by its screen footprint.
          let grid = grid_line(in.world.xy, 10.0, 1.2);
          let base = mix(vec3<f32>(0.78, 0.78, 0.80), vec3<f32>(0.62, 0.62, 0.65), grid);
          return vec4<f32>(shade(in.world, vec3<f32>(0.0, 0.0, 1.0), base, 1.0), 1.0);
        }
        // Shadow catcher for a bed drawn elsewhere (the desktop's GL bed under the transparent layer): black with the
        // shadow's darkness as premultiplied alpha, so compositing darkens the bed where toolpaths block the key light.
        @fragment
        fn fs_shadow(in: BOut) -> FOut {
          let up = vec3<f32>(0.0, 0.0, 1.0);
          let eyeN = normalize((fr.view * vec4<f32>(up, 0.0)).xyz);
          let facing = max(dot(eyeN, LTOP), 0.0);           // only where the key light reaches the bed at all
          let darkness = (1.0 - key_light(in.world, up)) * facing * 0.55;
          return out_with(vec4<f32>(0.0, 0.0, 0.0, darkness), 0u);
        }
        """;
}
