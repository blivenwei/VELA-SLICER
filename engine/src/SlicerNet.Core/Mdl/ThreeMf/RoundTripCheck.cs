using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using SlicerNet.Core.Mdl.Xml;
using SlicerNet.Core.Mdl.Zip;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Mdl.ThreeMf;

public sealed record RoundTripDifference(string Check, string Entry, string Field);

/// <summary>
/// V-RT 往返模型等价判定：工程配置段照原版回写后比；逐字节由调用方比较两次写出。
/// 数值比较原始值（binary64 按位相等，−0 = +0）；未识别内容按结构等价。
/// </summary>
public static class RoundTripCheck
{
    public static IReadOnlyList<RoundTripDifference> Compare(Scene s1, Scene s2)
    {
        ArgumentNullException.ThrowIfNull(s1);
        ArgumentNullException.ThrowIfNull(s2);
        var d = new List<RoundTripDifference>();
        CompareScene(s1, s2, d);
        ComparePackages(s1.Package, s2.Package, d);
        return d;
    }

    private static void Diff(List<RoundTripDifference> d, string check, string entry, string field) => d.Add(new RoundTripDifference(check, entry, field));

    // (a)(b)(c)(d)：物体 / 零件 / 实例 / 盘、几何原始值、变换、类型与设置。
    private static void CompareScene(Scene a, Scene b, List<RoundTripDifference> d)
    {
        if (a.Style != b.Style)
        {
            Diff(d, "a", "-", "style");
        }

        if (a.Objects.Count != b.Objects.Count)
        {
            Diff(d, "a", "-", "object count");
            return;
        }

        for (int i = 0; i < a.Objects.Count; i++)
        {
            ModelObject oa = a.Objects[i], ob = b.Objects[i];
            string where = "object[" + i.ToString(System.Globalization.CultureInfo.InvariantCulture) + "]";
            if (oa.Id != ob.Id || oa.Name != ob.Name)
            {
                Diff(d, "a", where, "id/name");
            }

            if (!SameSettings(oa.Settings, ob.Settings))
            {
                Diff(d, "d", where, "object settings");
            }

            if (oa.Instances.Count != ob.Instances.Count)
            {
                Diff(d, "a", where, "instance count");
            }
            else
            {
                for (int k = 0; k < oa.Instances.Count; k++)
                {
                    if (oa.Instances[k].Printable != ob.Instances[k].Printable)
                    {
                        Diff(d, "d", where, "printable");
                    }

                    if (!SameAffine(oa.Instances[k].Transform, ob.Instances[k].Transform))
                    {
                        Diff(d, "c", where, "item transform");
                    }
                }
            }

            if (oa.Parts.Count != ob.Parts.Count)
            {
                Diff(d, "a", where, "part count");
                continue;
            }

            for (int p = 0; p < oa.Parts.Count; p++)
            {
                Part pa = oa.Parts[p], pb = ob.Parts[p];
                string pw = where + ".part[" + p.ToString(System.Globalization.CultureInfo.InvariantCulture) + "]";
                if (pa.Id != pb.Id || pa.Name != pb.Name || pa.Kind != pb.Kind || pa.KindText != pb.KindText)
                {
                    Diff(d, "d", pw, "id/name/type");
                }

                if (!SameSettings(pa.Settings, pb.Settings))
                {
                    Diff(d, "d", pw, "part settings");
                }

                if (pa.Mesh.NmPerUnit != pb.Mesh.NmPerUnit)
                {
                    Diff(d, "c", pw, "unit");
                }

                if (!SameDoubles(pa.Mesh.Coordinates, pb.Mesh.Coordinates))
                {
                    Diff(d, "b", pw, "vertices");
                }

                if (!pa.Mesh.Triangles.AsSpan().SequenceEqual(pb.Mesh.Triangles))
                {
                    Diff(d, "b", pw, "triangles");
                }

                AffineRaw[] ca = pa.ComponentChain(), cb = pb.ComponentChain();
                bool same = ca.Length == cb.Length;
                for (int k = 0; same && k < ca.Length; k++)
                {
                    same = SameAffine(ca[k], cb[k]);
                }

                if (!same)
                {
                    Diff(d, "c", pw, "component transforms");
                }
            }
        }

        if (a.Plates.Count != b.Plates.Count)
        {
            Diff(d, "a", "-", "plate count");
            return;
        }

        for (int i = 0; i < a.Plates.Count; i++)
        {
            if (a.Plates[i].Number != b.Plates[i].Number || !SameMembers(a.Plates[i].Members, b.Plates[i].Members))
            {
                Diff(d, "a", "-", "plate " + a.Plates[i].Number.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
        }
    }

    private static void ComparePackages(PackageLayout? a, PackageLayout? b, List<RoundTripDifference> d)
    {
        if (a is null || b is null)
        {
            Diff(d, "f", "-", "package layout missing");
            return;
        }

        foreach ((ZipEntry ea, XElem? ma, long beforeA) in a.Entries)
        {
            (ZipEntry Entry, XElem? Model, long TotalBefore)? match = null;
            foreach ((ZipEntry, XElem?, long) x in b.Entries)
            {
                if (x.Item1.Name == ea.Name)
                {
                    match = x;
                    break;
                }
            }

            if (match is null)
            {
                Diff(d, "f", ea.Name, "missing in round-trip package");
                continue;
            }

            if (ma is not null)
            {
                if (match.Value.Model is null)
                {
                    Diff(d, "g", ea.Name, "model part not parsed");
                    continue;
                }

                // 独立的 XML 比较：F 与 F′ 的部件各自重新解压、通用解析，不经读取器建的树。
                using var sa = new ZipEntryStream(a.Source, ea, a.Limits, beforeA, true);
                using var sb = new ZipEntryStream(b.Source, match.Value.Entry, b.Limits, match.Value.TotalBefore, true);
                XmlEquivalence.Compare(sa, sb, ea.Name, d);
                continue;
            }

            // 工程配置段照原版回写：F 的内容经同一回写后再比。
            byte[] ha = ea.Name == ThreeMfWriter.ProjectSettingsEntry
                ? SHA256.HashData(Write.ProjectSettingsWriteback.Apply(ReadAll(a, ea, beforeA)))
                : Sha256(a, ea, beforeA);
            byte[] hb = Sha256(b, match.Value.Entry, match.Value.TotalBefore);
            if (!ha.AsSpan().SequenceEqual(hb))
            {
                Diff(d, "f", ea.Name, "content");
            }
        }
    }

    private static byte[] ReadAll(PackageLayout p, ZipEntry e, long before)
    {
        using var s = new ZipEntryStream(p.Source, e, p.Limits, before, ThreeMfImporter.IsModel(e.Name));
        using var ms = new System.IO.MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    private static byte[] Sha256(PackageLayout p, ZipEntry e, long before)
    {
        using var s = new ZipEntryStream(p.Source, e, p.Limits, before, ThreeMfImporter.IsModel(e.Name));
        return SHA256.HashData(s);
    }

    private static void CompareTree(XElem a, XElem b, string entry, string path, List<RoundTripDifference> d)
    {
        string check = path.Contains("/metadata", StringComparison.Ordinal) && !path.Contains("/resources", StringComparison.Ordinal) ? "e" : "g";
        if (a.LocalName != b.LocalName || a.Ns != b.Ns)
        {
            Diff(d, check, entry, path + " element name");
            return;
        }

        if (!SameAttributes(a, b))
        {
            Diff(d, check, entry, path + " attributes");
        }

        if (a.Children.Count != b.Children.Count)
        {
            Diff(d, check, entry, path + " child count");
            return;
        }

        for (int i = 0; i < a.Children.Count; i++)
        {
            object ca = a.Children[i], cb = b.Children[i];
            switch (ca)
            {
                case string sa when cb is string sb:
                    if (sa != sb)
                    {
                        Diff(d, check, entry, path + " text");
                    }

                    break;
                case XElem xa when cb is XElem xb:
                    CompareTree(xa, xb, entry, path + "/" + xa.QualifiedName, d);
                    break;
                case XVertices va when cb is XVertices vb:
                    if (!SameDoubles(va.Coordinates, vb.Coordinates) || !SameSparse(va.Extras, vb.Extras))
                    {
                        Diff(d, "b", entry, path + " vertices");
                    }

                    break;
                case XTriangles ta when cb is XTriangles tb:
                    if (!ta.Indices.AsSpan().SequenceEqual(tb.Indices) || !SameSparse(ta.Known, tb.Known) || !SameSparse(ta.Extras, tb.Extras))
                    {
                        Diff(d, "b", entry, path + " triangles");
                    }

                    break;
                default:
                    Diff(d, check, entry, path + " node kind");
                    break;
            }
        }
    }

    private static bool SameAttributes(XElem a, XElem b)
    {
        if (a.Attributes.Count != b.Attributes.Count)
        {
            return false;
        }

        foreach (XAttr x in a.Attributes)
        {
            XAttr? y = null;
            foreach (XAttr z in b.Attributes)
            {
                if (z.LocalName == x.LocalName && z.Ns == x.Ns && z.Prefix == x.Prefix)
                {
                    y = z;
                    break;
                }
            }

            if (y is null)
            {
                return false;
            }

            bool transform = x.LocalName == "transform" && x.Ns.Length == 0 && a.Ns == ModelPart.CoreNs && (a.LocalName == "component" || a.LocalName == "item");
            if (transform ? !SameAffine(ModelPartReader.Transform(a, string.Empty), ModelPartReader.Transform(b, string.Empty)) : x.Value != y.Value)
            {
                return false;
            }
        }

        return true;
    }

    private static bool SameSparse(SparseAttributes a, SparseAttributes b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        for (int i = 0; i < a.Count; i++)
        {
            using IEnumerator<XAttr> ea = a.Of(i).GetEnumerator();
            using IEnumerator<XAttr> eb = b.Of(i).GetEnumerator();
            while (true)
            {
                bool na = ea.MoveNext(), nb = eb.MoveNext();
                if (na != nb)
                {
                    return false;
                }

                if (!na)
                {
                    break;
                }

                if (ea.Current != eb.Current)
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool Same(double x, double y) => BitConverter.DoubleToInt64Bits(x) == BitConverter.DoubleToInt64Bits(y) || (x == 0 && y == 0);

    private static bool SameDoubles(double[] a, double[] b)
    {
        if (a.Length != b.Length)
        {
            return false;
        }

        for (int i = 0; i < a.Length; i++)
        {
            if (!Same(a[i], b[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool SameAffine(AffineRaw a, AffineRaw b) =>
        Same(a.M00, b.M00) && Same(a.M01, b.M01) && Same(a.M02, b.M02) && Same(a.M10, b.M10) && Same(a.M11, b.M11) && Same(a.M12, b.M12)
        && Same(a.M20, b.M20) && Same(a.M21, b.M21) && Same(a.M22, b.M22) && Same(a.M30, b.M30) && Same(a.M31, b.M31) && Same(a.M32, b.M32);

    private static bool SameSettings(IReadOnlyList<KeyValuePair<string, string>> a, IReadOnlyList<KeyValuePair<string, string>> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        for (int i = 0; i < a.Count; i++)
        {
            if (a[i].Key != b[i].Key || a[i].Value != b[i].Value)
            {
                return false;
            }
        }

        return true;
    }

    private static bool SameMembers(IReadOnlyList<(int, int)> a, IReadOnlyList<(int, int)> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        for (int i = 0; i < a.Count; i++)
        {
            if (a[i] != b[i])
            {
                return false;
            }
        }

        return true;
    }
}
