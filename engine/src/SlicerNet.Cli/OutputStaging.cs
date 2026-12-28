using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SlicerNet.Cli;

/// <summary>输出目录的暂存与原子移入：全部文件先写入 <c>.slicernet-staging/</c>，结束时逐个移入，G-code 文件最后移入；以 70 / 130 结束时调用 <see cref="Discard"/>，输出目录中不留本次运行的任何文件。</summary>
internal sealed class OutputStaging
{
    public const string StagingName = ".slicernet-staging";
    public const string Gcode = "output.gcode";

    /// <summary>
    /// 校验未通过（退出码 6）时 G-code 的文件名（红线类）：内容与本应写出的 <c>output.gcode</c> 逐字节相同。
    /// 扩展名不以 <c>.gcode</c> 结尾，U1 的 Moonraker 不会把它列为可打印文件。只由 CLI 改名得到，后端不能直接交来。
    /// </summary>
    public const string GcodeRejected = "output.gcode.rejected";
    public const string Preview = "preview.orcapreview";
    public const string Estimate = "estimate.json";
    public const string Validation = "validation.json";
    public const string Warnings = "warnings.json";
    public const string Report = "report.json";
    public const string BuildInfo = "build_info.json";
    public const string TcoLaneInput = "tco_lane_input.json";
    public const string TcoLanePlan = "tco_lane_plan.json";

    /// <summary>机头碰撞报告：与 <c>slicecore collide</c> 同一格式 <c>tco.collision/1</c>，成功切片总写（读不出 G-code 时没有）。</summary>
    public const string TcoCollision = "tco_collision.json";

    /// <summary>运行输出文件名（对外接口）。</summary>
    public static readonly IReadOnlyList<string> RunOutputNames = [Gcode, Preview, Estimate, Validation, Warnings, Report, BuildInfo];

    /// <summary>作业数据文件名。<c>tco_heater_plan.json</c>、<c>tco_purge_plan.json</c>、<c>tco_region_exposure.json</c> 不再写出（S-TCO-001 3.6.1），留在名单里让覆盖时清掉旧版本写的。</summary>
    public static readonly IReadOnlyList<string> TcoNames =
    [
        "tco_print_summary.json", "tco_toolchange_events.json", "tco_time_breakdown.json", "tco_heater_plan.json",
        "tco_purge_plan.json", "tco_region_exposure.json", TcoLaneInput, TcoLanePlan, TcoCollision,
    ];

    /// <summary>产品文件集（白名单，不含暂存目录）：预检、覆盖删除只针对这些名字，按文件名逐字匹配；两个 G-code 名排在最前，删除时最先删。</summary>
    public static readonly IReadOnlyList<string> ProductFileSet = [Gcode, GcodeRejected, .. RunOutputNames.Where(n => n != Gcode), .. TcoNames];

    /// <summary>后端可以交来的产品文件名：写盘时只用这里的常量，不拼接后端给的名字。</summary>
    public static readonly IReadOnlyList<string> BackendProductNames = [Gcode, Preview, Estimate, Warnings, .. TcoNames];

    private readonly string _outDir;
    private readonly string _stagingDir;
    private readonly List<string> _staged = [];

    private OutputStaging(string outDir)
    {
        _outDir = outDir;
        _stagingDir = Path.Combine(outDir, StagingName);
    }

    /// <summary>只读预检（不改动任何文件）：输出目录中已有任一运行输出文件且未给 <c>--overwrite</c> 时返回错误文本（用法错误）。</summary>
    public static string? CheckExisting(string outDir, bool overwrite)
    {
        if (overwrite || !Directory.Exists(outDir))
        {
            return null;
        }

        foreach (string name in ProductFileSet)
        {
            if (File.Exists(Path.Combine(outDir, name)))
            {
                return "output directory already contains '" + name + "'; use --overwrite to replace run outputs.";
            }
        }

        return null;
    }

    /// <summary>覆盖运行的先删：删除产品文件集内的全部已有文件与残留暂存目录，不碰其他文件。在读入任何输入之前调用，之后以任何方式结束都不会留下上一次的 G-code。
    /// 删除失败照常抛出（走顶层 70）：宁可报内部错误，也不能静默留下旧 G-code。</summary>
    public static void DeleteProducts(string outDir)
    {
        string full = Path.GetFullPath(outDir);
        if (!Directory.Exists(full))
        {
            return;
        }

        // output.gcode 最先删（其次 output.gcode.rejected）：调用方以它的存在判断"完整输出集已就位"。
        foreach (string name in ProductFileSet)
        {
            string target = Path.Combine(full, name);
            if (File.Exists(target))
            {
                File.Delete(target);
            }
        }

        string staging = Path.Combine(full, StagingName);
        if (Directory.Exists(staging))
        {
            Directory.Delete(staging, recursive: true);
        }
    }

    /// <summary>创建输出目录（含父目录），删除上次被强杀留下的暂存目录，建立新的暂存目录。</summary>
    public static OutputStaging Begin(string outDir)
    {
        string full = Path.GetFullPath(outDir);
        Directory.CreateDirectory(full);
        var staging = new OutputStaging(full);
        if (Directory.Exists(staging._stagingDir))
        {
            Directory.Delete(staging._stagingDir, recursive: true);
        }

        Directory.CreateDirectory(staging._stagingDir);
        return staging;
    }

    /// <summary>把一个文件写入暂存目录（落盘后才算写出）。</summary>
    public void Write(string name, ReadOnlySpan<byte> content)
    {
        string path = Path.Combine(_stagingDir, name);
        using (var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            fs.Write(content);
            fs.Flush(flushToDisk: true);
        }

        _staged.Add(name);
    }

    /// <summary>提交：<paramref name="overwrite"/> 时先删除目标中产品文件集内的已有文件，再逐个移入，G-code 文件最后；最后删除暂存目录。</summary>
    public void Commit(bool overwrite)
    {
        if (overwrite)
        {
            foreach (string name in ProductFileSet)
            {
                string target = Path.Combine(_outDir, name);
                if (File.Exists(target))
                {
                    File.Delete(target);
                }
            }
        }

        // 两个 G-code 名不得同时暂存；在任何移入之前判出，抛出走 70。
        if (_staged.Contains(Gcode) && _staged.Contains(GcodeRejected))
        {
            throw new InvalidOperationException("both output.gcode and output.gcode.rejected staged");
        }

        string? gcodeName = null;
        var moved = new List<string>(_staged.Count);
        try
        {
            foreach (string name in _staged)
            {
                if (string.Equals(name, Gcode, StringComparison.Ordinal) || string.Equals(name, GcodeRejected, StringComparison.Ordinal))
                {
                    gcodeName = name;
                    continue;
                }

                string target = Path.Combine(_outDir, name);
                File.Move(Path.Combine(_stagingDir, name), target);
                moved.Add(target);
            }

            if (gcodeName is not null)
            {
                string gcode = Path.Combine(_outDir, gcodeName);
                File.Move(Path.Combine(_stagingDir, gcodeName), gcode);
                moved.Add(gcode);
            }

            DeleteStagingDirectory(_stagingDir);
        }
        catch
        {
            // 移入或删除暂存目录失败时本次以 70 结束：撤回本次已移入的全部文件（G-code 文件先撤）。逐个删除、各自吞掉失败，原异常照原样抛出。
            Withdraw(moved);
            throw;
        }
    }

    private static void Withdraw(List<string> moved)
    {
        for (int i = moved.Count - 1; i >= 0; i--)
        {
            try
            {
                File.Delete(moved[i]);
            }
#pragma warning disable CA1031 // 撤回路径上的清理失败只能忽略：退出码已定为 70，原异常照抛
            catch (Exception)
#pragma warning restore CA1031
            {
            }
        }
    }

    /// <summary>删除暂存目录；测试可替换以模拟删除失败。</summary>
    internal Action<string> DeleteStagingDirectory { get; set; } = static dir => Directory.Delete(dir, recursive: true);

    /// <summary>放弃本次运行：删除暂存目录（70 / 130）。自身失败不再抛出。</summary>
    public void Discard()
    {
        try
        {
            if (Directory.Exists(_stagingDir))
            {
                Directory.Delete(_stagingDir, recursive: true);
            }
        }
#pragma warning disable CA1031 // 放弃路径上清理失败只能忽略：退出码已经确定，下一次运行会先删除残留暂存目录（3.6.1）
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }
}
