using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Mesh;
using SlicerNet.Core.Text;

namespace SlicerNet.Core.Session;

/// <summary>派生器的一个输出零件：名称、类型、网格（已按读入规则预先归一）、零件变换、Seq（按角色编码）、初始配置（只在（Key, Seq）首次出现时使用）。</summary>
internal sealed record DerivedVolume(string Name, DocumentVolumeType Type, DocumentMesh Mesh, Affine34 Transform, int Seq, ImmutableSortedDictionary<string, string> InitialConfig);

/// <summary>派生失败（贴花参数不合、拉伸得不到封闭实体）；消息为给用户看的英文原因。</summary>
internal sealed class DecalDeriveException(string message, Guid? decal = null) : Exception(message)
{
    /// <summary>失败贴花的 Key（投影着色给出；null 时为正在派生的贴花）。</summary>
    public Guid? Decal { get; } = decal;
}

/// <summary>
/// 最小派生器：独立对象、凸起、直边。唯一颜色组的二维多边形照现有平面文字拉伸（同 <c>TextShape.Extrude</c>〔Lix Emboss.cpp polygons2model〕）。
/// 输出按读入归一化预先归一：只留三角形用到的顶点、按首次使用重编号，网格绕包围盒中心居中、零件变换为单位阵，零件名非空。
/// </summary>
internal static class DecalDeriver
{
    /// <summary>派生器版本：进输入哈希，升级即重派生。</summary>
    public const int Version = 1;

    /// <summary>高度上下限（mm）：0.05–100，与原文字工具的深度界限相同。</summary>
    public const double MinHeight = 0.05, MaxHeight = 100;

    /// <summary>派生一个贴花；失败抛 <see cref="DecalDeriveException"/>。</summary>
    public static List<DerivedVolume> Derive(DocumentDecal decal)
    {
        if (decal.Placement.Kind != DecalPlacementKind.Standalone)
        {
            throw new DecalDeriveException("Only standalone decals are available in this engine yet");
        }

        if (decal.Groups.IsDefaultOrEmpty || decal.Groups.Length != 1)
        {
            throw new DecalDeriveException("Multi-colour decals are not available in this engine yet");
        }

        DecalGroup group = decal.Groups[0];
        if (group.Effect != "raise")
        {
            throw new DecalDeriveException("Decal effect '" + group.Effect + "' is not available in this engine yet");
        }

        if (!decal.Params.TryGetValue("height", out string? text)
            || !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double height)
            || !double.IsFinite(height) || height < MinHeight || height > MaxHeight)
        {
            throw new DecalDeriveException("Decal height must be between 0.05 and 100 mm");
        }

        if (!double.IsFinite(group.Scale) || group.Scale <= 0 || group.Polygons.IsDefaultOrEmpty)
        {
            throw new DecalDeriveException("Decal has no printable outline");
        }

        var shapes = new List<ExPolygon>(group.Polygons.Length);
        foreach (DecalPolygon p in group.Polygons)
        {
            var holes = new List<List<Point2>>(p.Holes.IsDefault ? 0 : p.Holes.Length);
            foreach (ImmutableArray<Point2> h in p.Holes.IsDefault ? [] : p.Holes)
            {
                holes.Add([.. h]);
            }

            shapes.Add(new ExPolygon([.. p.Contour], holes));
        }

        double scale = group.Scale;
        var projection = new ProjectTransform(new ProjectZ(height / scale), new Affine34(scale, 0, 0, 0, 0, scale, 0, 0, 0, 0, scale, 0));
        EmbossMesh built = EmbossModel.Polygons2Model(shapes, projection);
        if (built.Triangles.Length == 0 || built.Triangles.Length / 3 > 2000000 || MeshSplit.OpenEdges(built.Vertices.Length / 3, built.Triangles) != 0)
        {
            throw new DecalDeriveException("Decal extrusion did not produce a bounded closed solid");
        }

        foreach (float f in built.Vertices)
        {
            if (!float.IsFinite(f))
            {
                throw new DecalDeriveException("Decal extrusion produced invalid geometry");
            }
        }

        string name = decal.Source.Kind == DecalSourceKind.Text && decal.Source.Content.Length > 0 ? decal.Source.Content : "Decal";
        return [new DerivedVolume(name, DocumentVolumeType.ModelPart, Normalized(built), Affine34.Identity, 0,
            DecalGuards.EmptyMap.Add("extruder", group.Filament.ToString(CultureInfo.InvariantCulture)))];
    }

    /// <summary>
    /// 预先归一：与普通零件归一到读入不动点同一份代码（<see cref="DocumentImport.NormalizeToFixedPoint"/>）——顶点按三角形首次使用重编号，再按每轴 (min + max) / 2 平移；
    /// 读入时 CenterVolumeGeometry 求出的中心恰为零，不再改动网格。平移量不进零件变换（新建独立对象时由 decal-edit 放进实例变换）。
    /// </summary>
    private static DocumentMesh Normalized(EmbossMesh built)
    {
        double[] coords = new double[built.Vertices.Length];
        for (int i = 0; i < coords.Length; i++)
        {
            coords[i] = built.Vertices[i];
        }

        return DocumentImport.NormalizeToFixedPoint(coords, built.Triangles).Mesh;
    }
}
