using System;
using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Mdl.ThreeMf;
using SlicerNet.Core.Mdl.Wavefront;
using SlicerNet.Core.Mdl.Zip;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Mdl.Drc;

/// <summary>DRC（Draco）导入〔Lix 3bd21e04：Format/DRC.cpp <c>load_drc</c>〕。顶点以 binary32 原值保存、不合并，有向体积为负时交换每个三角形的角点 1、2（同 OBJ）。场景同 OBJ。</summary>
internal static class DrcImporter
{
    private const long NmPerUnit = 1_000_000;

    public static Scene Import(IPackageSource source, string displayName, ImportOptions options)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(displayName);
        ArgumentNullException.ThrowIfNull(options);
        if (!NativeDraco.Available)
        {
            throw new ImportException(MdlCodes.DrcNative, "the native Draco decoder (sndraco, DEP-020) is not available in this build");
        }

        // 原版整文件映射后解码；本库先判模型大小上限再整份读入（同 AMF）。
        if (source.Length > options.Zip.ModelPartBytes || source.Length > Array.MaxLength)
        {
            throw new ImportException(MdlCodes.LimitModelSize, string.Create(CultureInfo.InvariantCulture, $"DRC file size limit {Math.Min(options.Zip.ModelPartBytes, Array.MaxLength)} bytes exceeded: the file has {source.Length} bytes"));
        }

        var data = new byte[source.Length];
        source.ReadExactly(0, data);
        int rc = NativeDraco.Decode(data, options.MaxTriangles, out float[] xyz, out int[] triangles, out long faceCount);
        switch (rc)
        {
            case NativeDraco.Ok:
                break;
            case NativeDraco.LimitExceeded:
                throw new ImportException(MdlCodes.LimitExpandTriangles, string.Create(CultureInfo.InvariantCulture, $"triangle count limit {options.MaxTriangles} exceeded: DRC has {faceCount} faces"));
            default:
                throw new ImportException(MdlCodes.DrcDecode, Detail(rc));
        }

        if (triangles.Length == 0)
        {
            throw new ImportException(MdlCodes.FmtEmpty, "DRC has no face");
        }

        var coordinates = new double[xyz.Length];
        for (int i = 0; i < xyz.Length; i++)
        {
            if (!float.IsFinite(xyz[i]))
            {
                throw new ImportException(MdlCodes.NumNonFinite, string.Create(CultureInfo.InvariantCulture, $"DRC vertex is not finite (vertex {i / 3})"));
            }

            coordinates[i] = xyz[i];
        }

        ObjImporter.OrientPositive(coordinates, triangles);
        var report = new ImportReport();
        var mesh = new MeshSource(coordinates, triangles, NmPerUnit, string.Empty, "1", SourcePrecision.Binary32);
        var part = new Part("1", displayName, PartKind.Printable, string.Empty, mesh, TriangleSubset.All, null, []);
        var instance = new Instance(0, AffineRaw.Identity, true);
        var obj = new ModelObject("1", displayName, [part], [instance], []);
        var plateSettings = new Dictionary<int, IReadOnlyList<KeyValuePair<string, string>>> { [1] = [] };
        var features = new ModelFeatures(false, false, false, false, false, false, false, false, false, false, [], meshFileInput: true);
        return new Scene(ProjectStyle.Core, [obj], [new Plate(1, [(0, 0)]) { Synthesized = true }], report, features, plateSettings, sourceFormat: SourceFormat.Drc);
    }

    private static string Detail(int rc) => rc switch
    {
        NativeDraco.NotMesh => "not a triangular mesh",
        NativeDraco.NoPosition => "no POSITION attribute",
        NativeDraco.BadPosition => "invalid vertex position",
        NativeDraco.BadIndex => "invalid vertex index",
        _ => "decoding failed",
    };
}
