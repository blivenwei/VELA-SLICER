using System;
using System.Runtime.InteropServices;
using C2 = Clipper2Lib;

namespace SlicerNet.Core.Geo.Region.Clipper;

/// <summary>
/// 原生 Clipper2（PolyClipping）：精确管线（<see cref="ClipperAdapter"/>）与库直调后端（<see cref="LibraryBackend"/>）的全部 Clipper2 运算由原生垫片 <c>snclipper</c> 执行
/// （布尔到平面路径、布尔到孔洞树、偏置到孔洞树、开放主体裁剪），前后处理（原点平移、短边抽稀、平坦化、面积过滤、孔洞树转换）仍在托管侧。
/// 开关：缺省原生。AppContext <c>SlicerNet.Geo.Native=false</c> 或环境变量 <c>SLICERNET_GEO_NATIVE=0</c> 显式改用托管 C#（third_party/Clipper2-4be4655/csharp，“留着以防万一”），
/// 两个后端同时生效；进程内首次使用时读一次。
/// 缺省原生而原生库载不进、缺导出、架构不符或版本不是 <see cref="ExpectedVersion"/> 时报错（<see cref="GeoErrorCode.NativeUnavailable"/>，前置条件，CLI 退出码 5），不退回托管。
/// 数据格式见 <c>native/snclipper/snclipper.cpp</c> 文件头。
/// </summary>
internal static partial class NativeClipper
{
    public const string SwitchName = "SlicerNet.Geo.Native";

    public const string EnvironmentVariable = "SLICERNET_GEO_NATIVE";

    private const string Library = "snclipper";

    private static readonly bool s_requested = ReadRequested();

    private static readonly string? s_failure = s_requested ? Probe() : null;

    private static readonly bool s_available = s_requested && s_failure is null;

    /// <summary>本次运算是否走原生：显式托管（或测试覆盖 <see cref="TestForceManaged"/>）时为假；缺省原生且可用时为真；缺省原生而不可用时抛 <see
    /// cref="GeoErrorCode.NativeUnavailable"/>（不退回托管）。</summary>
    internal static bool Enabled
    {
        get
        {
            if (!s_requested || TestForceManaged.Value)
            {
                return false;
            }

            if (!s_available)
            {
                throw Unavailable(s_failure!);
            }

            return true;
        }
    }

    /// <summary>缺省原生且原生库可用（不计测试覆盖，不抛）。</summary>
    internal static bool Available => s_available;

    internal static bool ManagedSelected => !s_requested;

    /// <summary>缺省原生而原生库不可用的原因（dll_not_found、entry_point、bad_image、version:串）；可用或显式托管时为 null。</summary>
    internal static string? Failure => s_failure;

    /// <summary>测试用：本执行流内改走托管 Clipper2。生产代码不设。</summary>
    internal static readonly System.Threading.AsyncLocal<bool> TestForceManaged = new();

    /// <summary>缺省原生而原生库不可用（CLI 在读入输入之前据此报错）。</summary>
    internal static bool LoadFailed => s_requested && !s_available;

    internal static GeoException Unavailable(string reason) => new(GeoErrorCode.NativeUnavailable,
        GeoErrorCode.NativeUnavailable + ": native Clipper2 library snclipper is unavailable (" + reason + "); expected version " + ExpectedVersion
        + ". Rebuild it with scripts/build-native-clipper.ps1, or select the managed implementation explicitly with " + EnvironmentVariable + "=0.");

    private static bool ReadRequested()
    {
        if (AppContext.TryGetSwitch(SwitchName, out bool on))
        {
            return on;
        }

        // 缺省原生：只有显式写 0 才改用托管。
        return !string.Equals(Environment.GetEnvironmentVariable(EnvironmentVariable), "0", StringComparison.Ordinal);
    }

    /// <summary>垫片 <c>sn_version()</c> 须返回的版本串：PolyClipping 884ba82 的 <c>CLIPPER2_VERSION</c> 为 "2.0.1"，与 tag 2.0.1 分不出，垫片另加提交标记。与三处
    /// ABI 印记（build-native-clipper.ps1 / .sh、SlicerNet.Cli.csproj 的 SnClipperAbi）一起改。</summary>
    internal const string ExpectedVersion = "2.0.1+pc884ba82";

    /// <summary>版本核对：只接受 <see cref="ExpectedVersion"/>；旧库（"1.5.4"、"2.0.1+4be4655"）、tag 2.0.1 的库（"2.0.1"）一律拒用并报错。</summary>
    internal static bool AcceptsVersion(string? version) => string.Equals(version, ExpectedVersion, StringComparison.Ordinal);

    /// <summary>探测原生库：可用返回 null，否则返回原因。</summary>
    private static string? Probe()
    {
        try
        {
            string? v = Marshal.PtrToStringAnsi(sn_version());
            return AcceptsVersion(v) ? null : "version:" + (v ?? "(null)");
        }
        catch (DllNotFoundException)
        {
            return "dll_not_found";
        }
        catch (EntryPointNotFoundException)
        {
            return "entry_point";
        }
        catch (BadImageFormatException)
        {
            return "bad_image";
        }
    }

    [LibraryImport(Library)]
    private static unsafe partial int sn_boolean_tree(int clipType, int fillRule, long* subject, long* clip, out IntPtr result);

    [LibraryImport(Library)]
    private static unsafe partial int sn_boolean_paths(int clipType, int fillRule, int preserveCollinear, long* subject, long* clip, out IntPtr result);

    [LibraryImport(Library)]
    private static unsafe partial int sn_offset_tree(int joinType, int endType, double delta, double miterLimit, double arcTolerance, long* subject, out IntPtr result);

    [LibraryImport(Library)]
    private static unsafe partial int sn_clip_open(int clipType, int fillRule, long* openSubject, long* clip, out IntPtr result);

    [LibraryImport(Library)]
    private static partial void sn_free(IntPtr buffer);

    [LibraryImport(Library)]
    private static partial IntPtr sn_version();

    internal static unsafe bool BooleanTree(C2.ClipType type, C2.FillRule fill, C2.Paths64 subject, C2.Paths64? clip, C2.PolyTree64 tree, NativeBuffers buf)
    {
        long[] s = buf.Encode(0, subject);
        long[]? c = clip is null ? null : buf.Encode(1, clip);
        int rc;
        IntPtr result;
        fixed (long* ps = s)
        fixed (long* pc = c)
        {
            rc = sn_boolean_tree((int)type, (int)fill, ps, pc, out result);
        }

        return Finish(rc, result, tree);
    }

    /// <summary>布尔到平面闭合路径（精确管线 <see cref="ClipperAdapter.Boolean"/>）；<paramref name="clip"/> 为 null 时不加裁剪体。成功时结果写入 <paramref
    /// name="output"/>（先清空），次序与方向照库。垫片缺这个导出（旧库）按加载失败报错。</summary>
    internal static unsafe bool BooleanPaths(C2.ClipType type, C2.FillRule fill, bool preserveCollinear, C2.Paths64 subject, C2.Paths64? clip, C2.Paths64 output, NativeBuffers buf)
    {
        long[] s = buf.Encode(0, subject);
        long[]? c = clip is null ? null : buf.Encode(1, clip);
        int rc;
        IntPtr result;
        try
        {
            fixed (long* ps = s)
            fixed (long* pc = c)
            {
                rc = sn_boolean_paths((int)type, (int)fill, preserveCollinear ? 1 : 0, ps, pc, out result);
            }
        }
        catch (EntryPointNotFoundException)
        {
            throw Unavailable("entry_point:sn_boolean_paths");
        }

        return FinishPaths(rc, result, output);
    }

    /// <summary>偏置到孔洞树（闭合 EndType.Polygon 与开放折线共用）。</summary>
    internal static unsafe bool OffsetTree(C2.JoinType join, C2.EndType end, double delta, double miterLimit, double arcTolerance, C2.Paths64 subject, C2.PolyTree64 tree, NativeBuffers buf)
    {
        long[] s = buf.Encode(0, subject);
        int rc;
        IntPtr result;
        fixed (long* ps = s)
        {
            rc = sn_offset_tree(Join(join), (int)end, delta, miterLimit, arcTolerance, ps, out result);
        }

        return Finish(rc, result, tree);
    }

    /// <summary>开放主体裁剪；成功时开放结果写入 <paramref name="open"/>（先清空）。</summary>
    internal static unsafe bool ClipOpen(C2.ClipType type, C2.FillRule fill, C2.Paths64 openSubject, C2.Paths64 clip, C2.Paths64 open, NativeBuffers buf)
    {
        long[] s = buf.Encode(0, openSubject);
        long[] c = buf.Encode(1, clip);
        int rc;
        IntPtr result;
        fixed (long* ps = s)
        fixed (long* pc = c)
        {
            rc = sn_clip_open((int)type, (int)fill, ps, pc, out result);
        }

        return FinishPaths(rc, result, open);
    }

    private static unsafe bool FinishPaths(int rc, IntPtr result, C2.Paths64 paths)
    {
        paths.Clear();
        if (rc != 0)
        {
            Free(result);
            return false;
        }

        try
        {
            long* a = (long*)result;
            long count = a[1];
            long k = 2;
            for (long i = 0; i < count; i++)
            {
                long n = a[k++];
                var path = new C2.Path64((int)n);
                for (long j = 0; j < n; j++)
                {
                    path.Add(new C2.Point64(a[k], a[k + 1]));
                    k += 2;
                }

                paths.Add(path);
            }
        }
        finally
        {
            Free(result);
        }

        return true;
    }

    private static unsafe bool Finish(int rc, IntPtr result, C2.PolyTree64 tree)
    {
        tree.Clear();
        if (rc != 0)
        {
            Free(result);
            return false;
        }

        try
        {
            // 前序节点：深度 d 的节点挂在最近一个深度 d − 1 的节点下（顶层挂在根上）。
            long* a = (long*)result;
            long count = a[1];
            long k = 2;
            var parents = new System.Collections.Generic.List<C2.PolyPathBase> { tree };
            for (long i = 0; i < count; i++)
            {
                int depth = (int)a[k++];
                long n = a[k++];
                var path = new C2.Path64((int)n);
                for (long j = 0; j < n; j++)
                {
                    path.Add(new C2.Point64(a[k], a[k + 1]));
                    k += 2;
                }

                C2.PolyPathBase child = parents[depth].AddChild(path);
                if (parents.Count > depth + 1)
                {
                    parents[depth + 1] = child;
                }
                else
                {
                    parents.Add(child);
                }
            }
        }
        finally
        {
            Free(result);
        }

        return true;
    }

    private static void Free(IntPtr p)
    {
        if (p != IntPtr.Zero)
        {
            sn_free(p);
        }
    }

    private static int Join(C2.JoinType j) => j switch
    {
        C2.JoinType.Square => 0,
        C2.JoinType.Bevel => 1,
        C2.JoinType.Round => 2,
        _ => 3,
    };
}

internal sealed class NativeBuffers
{
    private readonly long[][] _buf = [[], []];

    internal long[] Encode(int slot, C2.Paths64 paths)
    {
        long need = 1;
        foreach (C2.Path64 p in paths)
        {
            need += 1 + (2L * p.Count);
        }

        long[] b = _buf[slot];
        if (b.Length < need)
        {
            b = new long[Math.Max(need, b.Length * 2)];
            _buf[slot] = b;
        }

        b[0] = paths.Count;
        long k = 1;
        foreach (C2.Path64 p in paths)
        {
            b[k++] = p.Count;
            foreach (C2.Point64 q in p)
            {
                b[k++] = q.X;
                b[k++] = q.Y;
            }
        }

        return b;
    }
}
