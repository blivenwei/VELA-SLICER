using System;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using SlicerNet.Core.Geometry;
using SlicerNet.Core.Mdl.ThreeMf;

namespace SlicerNet.Core.Session;

/// <summary>
/// <c>primitive-model</c>：把一个基本体写成只含一个对象的 3MF，应用再用 <c>append-model</c> / <c>project-append</c>
/// 把它作为新对象加进场景。照官方 Snapmaker Orca 2.4.1 的 Add Primitive（<c>load_shape_object</c> → <c>load_mesh_object</c>）：
/// <list type="bullet">
/// <item>网格同 Add part 的基本体（<see cref="Primitives.Create"/>，边长 0.1 × 床包围盒长边，由调用方给出）。</item>
/// <item>对象名与零件名都是基本体的显示名（原版 <c>_(type_name)</c>，即翻译后的名字，由调用方给出）。</item>
/// <item>网格绕自身包围盒中心居中；实例在 z 上抬半高，底面落在床上（<c>ensure_on_bed</c>）。
/// XY 位置由追加的摆放决定（原版取离床中心最近的空格，已知差异）。</item>
/// </list>
/// 无状态：不读也不改会话。
/// </summary>
public static class PrimitiveModel
{
    public const string Command = "primitive-model";

    public const string ShapeMessage =
        "primitive-model takes shape (Cube|Cylinder|Sphere|Cone|Disc|Torus), side (0 < side <= 10000 mm), name (1..256 characters) and output (a new absolute .3mf path).";

    /// <summary>边长上限（mm）：远大于任何床的 0.1 倍长边，只挡住荒谬的值。</summary>
    public const double MaxSide = 10000;

    public const int MaxName = 256;

    private static readonly string[] Fields = ["shape", "side", "name", "output"];

    /// <summary>载荷 <c>{shape, side, name, output}</c>：字段恰好这些；<c>output</c> 为新的绝对 .3mf 路径、父目录存在。不合时返回 null 并给出原因。</summary>
    public static (string Shape, double Side, string Name, string Output)? Parse(JsonElement payload, out string? error)
    {
        error = ShapeMessage;
        if (payload.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        int seen = 0;
        foreach (JsonProperty p in payload.EnumerateObject())
        {
            if (Array.IndexOf(Fields, p.Name) < 0)
            {
                return null;
            }

            seen++;
        }

        if (seen != Fields.Length
            || payload.GetProperty("shape") is not { ValueKind: JsonValueKind.String } shapeValue || !Primitives.Shapes.Contains(shapeValue.GetString()!, StringComparer.Ordinal)
            || payload.GetProperty("side") is not { ValueKind: JsonValueKind.Number } sideValue || !sideValue.TryGetDouble(out double side)
            || !double.IsFinite(side) || side <= 0 || side > MaxSide
            || payload.GetProperty("name") is not { ValueKind: JsonValueKind.String } nameValue
            || payload.GetProperty("output") is not { ValueKind: JsonValueKind.String } outputValue)
        {
            return null;
        }

        string name = nameValue.GetString()!;
        if (name.Trim().Length == 0 || name.Length > MaxName || name.Any(char.IsControl))
        {
            return null;
        }

        string output = outputValue.GetString()!;
        if (string.IsNullOrWhiteSpace(output) || output.Length > 32768 || output.Contains('\0', StringComparison.Ordinal) || !Path.IsPathFullyQualified(output)
            || InstanceTransformEdit.CheckOwnedPath(output, out string? full) is not null)
        {
            error = "primitive-model output must be a new absolute .3mf path in an existing directory.";
            return null;
        }

        error = null;
        return (shapeValue.GetString()!, side, name, full!);
    }

    /// <summary>写出 3MF（先写到同目录的临时文件再改名，写失败时不留下文件）。名称不认识时抛 <see cref="ArgumentException"/>。</summary>
    public static void Write(string shape, double side, string name, string output)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(output);
        PrimitiveMesh its = Primitives.Create(shape, side) ?? throw new ArgumentException("Unknown primitive shape", nameof(shape));
        (DocumentMesh mesh, _) = VolumeEdit.Centre(its.Vertices, its.Triangles);
        double minZ = double.PositiveInfinity;
        for (int k = 2; k < mesh.CoordinatesMm.Length; k += 3)
        {
            minZ = Math.Min(minZ, mesh.CoordinatesMm[k]);
        }

        WritePackage(ModelXml(mesh, name, -minZ), output);
    }

    /// <summary>把一份 <c>3D/3dmodel.model</c> 写成核心规范 3MF 包（先写到同目录的临时文件再改名，写失败时不留下文件；修复模型的临时文件也用它）。</summary>
    internal static void WritePackage(byte[] model, string output)
    {
        string temp = output + ".part";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                using var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true);
                Entry(zip, "[Content_Types].xml", Encoding.UTF8.GetBytes(ContentTypes));
                Entry(zip, "_rels/.rels", Encoding.UTF8.GetBytes(Rels));
                Entry(zip, "3D/3dmodel.model", model);
            }

            File.Move(temp, output);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }

    private const string ContentTypes =
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">\n"
        + " <Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>\n"
        + " <Default Extension=\"model\" ContentType=\"application/vnd.ms-package.3dmanufacturing-3dmodel+xml\"/>\n</Types>\n";

    private const string Rels =
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">\n"
        + " <Relationship Target=\"/3D/3dmodel.model\" Id=\"rel-1\" Type=\"http://schemas.microsoft.com/3dmanufacturing/2013/01/3dmodel\"/>\n</Relationships>\n";

    private static void Entry(ZipArchive zip, string name, byte[] bytes)
    {
        ZipArchiveEntry e = zip.CreateEntry(name, CompressionLevel.Optimal);
        e.LastWriteTime = ThreeMfWriter.EntryTime;
        e.ExternalAttributes = 0;
        using Stream s = e.Open();
        s.Write(bytes);
    }

    // 核心规范 3MF：一个 model 对象（网格居中），一个 build 项把它抬到床上。
    internal static byte[] ModelXml(DocumentMesh mesh, string name, double lift)
    {
        var sb = new StringBuilder(64 + (mesh.CoordinatesMm.Length * 12));
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<model unit=\"millimeter\" xml:lang=\"en-US\" xmlns=\"http://schemas.microsoft.com/3dmanufacturing/core/2015/02\">\n");
        sb.Append(" <resources>\n  <object id=\"1\" type=\"model\" name=\"").Append(Escape(name)).Append("\">\n   <mesh>\n    <vertices>\n");
        double[] c = mesh.CoordinatesMm;
        for (int k = 0; k + 2 < c.Length; k += 3)
        {
            sb.Append("     <vertex x=\"").Append(F(c[k])).Append("\" y=\"").Append(F(c[k + 1])).Append("\" z=\"").Append(F(c[k + 2])).Append("\"/>\n");
        }

        sb.Append("    </vertices>\n    <triangles>\n");
        int[] t = mesh.Triangles;
        for (int k = 0; k + 2 < t.Length; k += 3)
        {
            sb.Append("     <triangle v1=\"").Append(t[k].ToString(CultureInfo.InvariantCulture)).Append("\" v2=\"").Append(t[k + 1].ToString(CultureInfo.InvariantCulture))
                .Append("\" v3=\"").Append(t[k + 2].ToString(CultureInfo.InvariantCulture)).Append("\"/>\n");
        }

        sb.Append("    </triangles>\n   </mesh>\n  </object>\n </resources>\n <build>\n  <item objectid=\"1\" transform=\"1 0 0 0 1 0 0 0 1 0 0 ")
            .Append(F(lift)).Append("\"/>\n </build>\n</model>\n");
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    private static string F(double v) => SlicerNet.Core.Mdl.ThreeMf.Write.XmlText.Number(v);

    private static string Escape(string s) => s.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal)
        .Replace(">", "&gt;", StringComparison.Ordinal).Replace("\"", "&quot;", StringComparison.Ordinal);
}
