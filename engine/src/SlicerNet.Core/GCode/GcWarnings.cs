using System;
using SlicerNet.Core.Pipeline.Warnings;

namespace SlicerNet.Core.GCode;

/// <summary>
/// G-code 写出（P7t、P8）与阶段 90 装配的兜底警告码静态登记表。与 S-GC-000 附录 B 兜底点登记表一一对应，测试断言二者一致；登记表以外的码一律按内部错误处理。
/// 各项为 <see cref="WarningCode"/> 实例，由 <see cref="WarningRegistry"/> 拼接（发出时按引用比对）。
/// </summary>
internal static class GcWarnings
{
    public const int ToolChangeStageId = 75;

    public const int WriterStageId = 80;

    /// <summary>估算与装配阶段。</summary>
    public const int AssemblyStageId = 90;

    /// <summary>对象名含白名单 [A-Za-z0-9_.-] 与空格之外的字符，替换为 `_`（每个对象一次）。</summary>
    public static readonly WarningCode ObjectNameReplaced = new("W-GC-001", WriterStageId, "S-GC-000 3.3.9");

    /// <summary>配置要求缩略图（<c>thumbnails</c> 非空）而本引擎不写缩略图块，只留插入点（每个作业一次）。</summary>
    public static readonly WarningCode ThumbnailsNotWritten = new("W-GC-007", WriterStageId, "S-GC-000 3.3.4");

    /// <summary>读取方未识别生成信息行时元数据缺失。</summary>
    public static readonly WarningCode GeneratorNotRecognized = new("W-GC-015", WriterStageId, "S-GC-000 3.3.2(2) GC-P12");

    /// <summary>
    /// 估算阶段没有产出总时间：首末 M73 照写、中间省略、预计时间写 0s。
    /// **B 期起不可达**：阶段 90 已是 P9，总能给出总时间；登记保留，只由仅供测试的过渡实现发出。
    /// </summary>
    public static readonly WarningCode NoEstimatedTime = new("W-GC-030", AssemblyStageId, "S-GC-000 3.3.10(5)");

    /// <summary>模板中带挤出的运动 Z 不可确定，H_max 取文本上界或 10 mm。</summary>
    public static readonly WarningCode TemplateExtrusionZUnknown = new("W-GC-016", WriterStageId, "S-TC-001 3.10.4(3)");

    /// <summary>换刀前补写了安全 Z 与 Y（G1 Y245），原版没有这一行；只在 Y 行实际写出时发。</summary>
    public static readonly WarningCode SafetyYWritten = new("W-GC-017", WriterStageId, "S-TC-001 3.3.3(3), 3.4.7");

    /// <summary>
    /// 逐层区出现非 ASCII：<c>; material :</c> 行中 <c>filament_type</c> 的非 ASCII 字符替换为 <c>_</c>，或逐层区的模板原文含非 ASCII（照写）；
    /// 每个耗材 / 插入点一次。
    /// </summary>
    public static readonly WarningCode NonAsciiInLayers = new("W-GC-035", WriterStageId, "S-GC-000 2, 3.3.7");

    /// <summary>螺旋抬升会越出 printable_area，本次改为竖直抬升。</summary>
    public static readonly WarningCode SpiralLiftAtEdge = new("W-GC-036", WriterStageId, "S-GC-001 3.4.5");

    /// <summary>写 <c>SM_PRINT_PREEXTRUDE_FILAMENT</c> 时生效映射不是恒等（某个用到的逻辑号 ≠ 物理头号）；<c>INDEX</c> 写逻辑号；每个作业一次。</summary>
    public static readonly WarningCode PreextrudeNonIdentityMap = new("W-GC-006", WriterStageId, "S-GC-000 3.6.3");

    /// <summary>生效映射（盘级）与工程级 <c>filament_map</c> 在用到的耗材上不同：工程级映射未被采用；每个作业一次。</summary>
    public static readonly WarningCode EffectiveMapDiffersFromProject = new("W-GC-034", WriterStageId, "S-GC-000 3.3.3(3a)");

    /// <summary>某次写出的 <c>ACCEL</c> 被封顶：按角色求得的值高于 A_cfg 或 K_a；每个作业一次，消息给出首个被封顶的角色、原值与封顶值。</summary>
    public static readonly WarningCode AccelCapped = new("W-GC-038", WriterStageId, "S-GC-001 3.3.1a(5)");

    /// <summary>
    /// 逐件打印（by object）且无塔时逐层自定义 G-code 照原版不写（原版此时不分配条目）；有条目时每个作业一次，列出丢掉的条目
    /// （不拒切、加不阻断的警告，登记为优于原版）。
    /// </summary>
    public static readonly WarningCode CustomGcodeNotWritten = new("W-GC-039", WriterStageId, "S-GC-001 3.3.5b");

    /// <summary>模板里只给 S 的 <c>G4 S{n}</c> 已改写成 <c>G4 P{n×1000}</c>（U1 的 G4 只读 P）；每个插入点一次。</summary>
    public static readonly WarningCode G4SecondsRewritten = new("W-GC-040", WriterStageId, "S-MACRO-001 3.6.3");

    /// <summary>负的卸料压力提前已夹到 0（固件拒收负值、打印中途停）；每个作业一次。</summary>
    public static readonly WarningCode RammingPressureAdvanceClamped = new("W-GC-041", WriterStageId, "S-GC-001 3.3.8");

    /// <summary>结束模板没有 <c>PRINT_END</c>，已在其后补写一行；每个作业一次。</summary>
    public static readonly WarningCode PrintEndAdded = new("W-GC-042", WriterStageId, "S-GC-000 3.3.1");

    /// <summary>开打模板展开后为空白（只有注释与空白）：照原版出文件（Klipper 下原版不另写加热），本条为红色、拦打印；每个作业一次。</summary>
    public static readonly WarningCode StartTemplateEmpty = new("W-GC-043", WriterStageId, "S-SLC-001 3.9");

    public static readonly WarningCode[] All = [ObjectNameReplaced, ThumbnailsNotWritten, GeneratorNotRecognized, TemplateExtrusionZUnknown, SafetyYWritten, NoEstimatedTime, NonAsciiInLayers, SpiralLiftAtEdge, PreextrudeNonIdentityMap, EffectiveMapDiffersFromProject, AccelCapped, CustomGcodeNotWritten,
        G4SecondsRewritten, RammingPressureAdvanceClamped, PrintEndAdded, StartTemplateEmpty];

    public static WarningCode Get(string code)
    {
        foreach (WarningCode c in All)
        {
            if (string.Equals(c.Code, code, StringComparison.Ordinal))
            {
                return c;
            }
        }

        throw new InvalidOperationException("unregistered warning code: " + code);
    }
}
