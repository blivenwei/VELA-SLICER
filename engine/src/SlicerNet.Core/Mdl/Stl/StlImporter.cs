using System;
using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Mdl.Amf;
using SlicerNet.Core.Mdl.Drc;
using SlicerNet.Core.Mdl.Svg;
using SlicerNet.Core.Mdl.Wavefront;
using SlicerNet.Core.Mdl.ThreeMf;
using SlicerNet.Core.Mdl.Zip;
using SlicerNet.Core.Mesh;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Mdl.Stl;

/// <summary>模型导入入口：按内容识别。zip 按中央目录分为 3MF 或压缩 AMF；XML 交 AMF / SVG，DRC 交 Draco，OBJ 交 OBJ，STL 在此组装场景。导入要么完整成功，要么失败；错误一律为导入错误（退出码 4）。</summary>
public static class ModelImporter
{
    public static Scene? TryImport(IPackageSource source, string displayName, out ImportError? error, ImportOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(displayName);
        ImportOptions opt = options ?? ImportOptions.Default;
        string ext = StlFormat.Extension(displayName);
        try
        {
            StlDetection detection = StlFormat.Detect(source, displayName, opt);
            Scene scene;
            string expected;
            switch (detection.Kind)
            {
                case StlKind.NotStl:
                    {
                        // 有 _rels/.rels 为 3MF；否则中央目录序第一个以 .amf 结尾的非目录条目为压缩 AMF〔Lix：AMF.cpp〕。
                        ZipDirectory dir = ZipDirectory.Read(source, opt.MaxEntries);
                        ZipEntry? amf = null;
                        bool opc = false;
                        foreach (ZipEntry e in dir.Entries)
                        {
                            if (e.IsDirectory)
                            {
                                continue;
                            }

                            string folded = PartNames.FoldAscii(e.Name);
                            opc |= folded == "_rels/.rels";
                            if (amf is null && folded.EndsWith(".amf", StringComparison.Ordinal))
                            {
                                amf = e;
                            }
                        }

                        if (opc || amf is null)
                        {
                            Scene? threeMf = ThreeMfImporter.TryImport(source, out error, opt, displayName);
                            if (threeMf is not null && ext is ".stl" or ".obj" or ".amf" or ".drc" or ".svg")
                            {
                                threeMf.Report.Warn(MdlCodes.WarnFmtExtMismatch, string.Empty);
                            }

                            return threeMf;
                        }

                        scene = AmfImporter.ImportZip(source, dir, amf, opt);
                        expected = ".amf";
                        break;
                    }

                case StlKind.Xml:
                    scene = AmfImporter.ImportPlain(source, opt);
                    expected = ".amf";
                    break;
                case StlKind.Obj:
                    scene = ObjImporter.Import(source, displayName, opt);
                    expected = ".obj";
                    break;
                case StlKind.Svg:
                    scene = SvgImporter.Import(source, displayName, opt);
                    expected = ".svg";
                    break;
                case StlKind.Drc:
                    scene = DrcImporter.Import(source, displayName, opt);
                    expected = ".drc";
                    break;
                default:
                    scene = StlImporter.Import(source, displayName, detection, opt);
                    expected = ".stl";
                    break;
            }

            if (ext is ".stl" or ".3mf" or ".obj" or ".amf" or ".drc" or ".svg" && ext != expected)
            {
                scene.Report.Warn(MdlCodes.WarnFmtExtMismatch, string.Empty);
            }

            error = null;
            return scene;
        }
        catch (ImportException e)
        {
            error = e.Error;
            return null;
        }
    }
}

/// <summary>STL 场景组装：1 物体、1 可打印零件、1 单位变换实例、1 盘；K = 10^6；坐标保存 binary32 原值。顶点按局部量化值（与放置量化同一函数）合并，按角点遍历顺序首次遇到时编号。</summary>
internal static class StlImporter
{
    private const long NmPerUnit = 1_000_000;

    public static Scene Import(IPackageSource source, string displayName, StlDetection detection, ImportOptions options)
    {
        var report = new ImportReport();
        float[] corners;
        long cornerCount;
        SourceFormat format;
        if (detection.Kind == StlKind.Binary)
        {
            corners = StlBinaryReader.Read(source, detection.TriangleCount, options.MaxTriangles, out long badNormals);
            cornerCount = corners.Length;
            Warn(report, MdlCodes.WarnStlNormal, badNormals);
            if (detection.Trailing)
            {
                report.Warn(MdlCodes.WarnStlTrailing, string.Empty);
            }

            format = SourceFormat.StlBinary;
        }
        else
        {
            StlAsciiReader scan = detection.Ascii ?? throw new InvalidOperationException("ASCII detection without a scan");
            if (scan.Facets == 0)
            {
                throw new ImportException(MdlCodes.FmtEmpty, "ASCII STL has no facet");
            }

            if (scan.TriangleLimitExceeded)
            {
                throw new ImportException(MdlCodes.LimitExpandTriangles, string.Create(CultureInfo.InvariantCulture, $"triangle count limit {options.MaxTriangles} exceeded: ASCII STL has {scan.Facets} facets"));
            }

            if (scan.FirstNumberError is StlNumberError ne)
            {
                string where = string.Create(CultureInfo.InvariantCulture, $"line {ne.Line}, column {ne.Column} (triangle {ne.Triangle}, corner {ne.Corner})");
                throw ne.Status == StlNumberStatus.Syntax
                    ? new ImportException(MdlCodes.NumSyntax, "ASCII STL vertex coordinate is not a number at " + where, position: ne.Offset)
                    : new ImportException(MdlCodes.NumNonFinite, "ASCII STL vertex coordinate overflows binary32 at " + where, position: ne.Offset);
            }

            corners = scan.Coordinates;
            cornerCount = scan.CoordinateCount;
            Warn(report, MdlCodes.WarnStlNormal, scan.BadNormals);
            if (scan.MissingFinalEndsolid)
            {
                report.Warn(MdlCodes.WarnStlNoEndsolid, string.Empty);
            }

            format = SourceFormat.StlAscii;
        }

        (double[] coordinates, int[] triangles) = Merge(corners, cornerCount, report);
        var mesh = new MeshSource(coordinates, triangles, NmPerUnit, string.Empty, "1", SourcePrecision.Binary32);
        var part = new Part("1", displayName, PartKind.Printable, string.Empty, mesh, TriangleSubset.All, null, []);
        var instance = new Instance(0, AffineRaw.Identity, true);
        var obj = new ModelObject("1", displayName, [part], [instance], []);
        var plateSettings = new Dictionary<int, IReadOnlyList<KeyValuePair<string, string>>> { [1] = [] };
        var features = new ModelFeatures(false, false, false, false, false, false, false, false, false, false, [], stlInput: true);
        return new Scene(ProjectStyle.Core, [obj], [new Plate(1, [(0, 0)]) { Synthesized = true }], report, features, plateSettings, sourceFormat: format);
    }

    /// <summary>
    /// 顶点合并：三分量局部量化值完全相等即同一顶点；编号按首次遇到的角点（最小原始序号 3·t + c）；保存该角点的原值。
    /// 量化值相等而原值不同计 <c>W-STL-MERGE-INEXACT</c>。非有限角点 → <c>E-NUM-NONFINITE</c>（附三角形序号与角点序号）。字典只作查找，不遍历定序。
    /// </summary>
    internal static (double[] Coordinates, int[] Triangles) Merge(float[] corners, long cornerCount, ImportReport report)
    {
        long triangleCount = cornerCount / 9;
        var index = new Dictionary<VertexKey, int>();
        var coords = new List<double>();
        var triangles = new int[3 * triangleCount];
        long inexact = 0;
        for (long t = 0; t < triangleCount; t++)
        {
            for (int c = 0; c < 3; c++)
            {
                long at = (9 * t) + (3 * c);
                float x = corners[at], y = corners[at + 1], z = corners[at + 2];
                if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
                {
                    throw new ImportException(MdlCodes.NumNonFinite, string.Create(CultureInfo.InvariantCulture, $"STL vertex is not finite (triangle {t}, corner {c})"));
                }

                var key = new VertexKey(Quantize(x), Quantize(y), Quantize(z));
                if (index.TryGetValue(key, out int v))
                {
                    // 原值按数值比较（-0 与 +0 相等）。
                    if (coords[3 * v] != x || coords[(3 * v) + 1] != y || coords[(3 * v) + 2] != z)
                    {
                        inexact++;
                    }
                }
                else
                {
                    v = coords.Count / 3;
                    index.Add(key, v);
                    coords.Add(x);
                    coords.Add(y);
                    coords.Add(z);
                }

                triangles[(3 * t) + c] = v;
            }
        }

        Warn(report, MdlCodes.WarnStlMergeInexact, inexact);
        return (coords.ToArray(), triangles);
    }

    // 局部量化值 r(精确值(v) × K)（与放置量化同一函数 LengthConversion.FromUnits）。
    // |结果| ≥ 2^63 时不可表示：改以原值的位模式为键（只与位模式相同的角点合并；放置时报 E-MESH-PLACEMENT-RANGE）。
    private static Component Quantize(float v)
    {
        ConversionResult r = LengthConversion.FromUnits(v, NmPerUnit);
        return r.IsOk ? new Component(r.Value, false) : new Component(BitConverter.SingleToInt32Bits(v), true);
    }

    private static void Warn(ImportReport report, string code, long count) => report.Warn(code, string.Empty, checked((int)count));

    private readonly record struct Component(long Value, bool Raw);

    private readonly record struct VertexKey(Component X, Component Y, Component Z);
}
