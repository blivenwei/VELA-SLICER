using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Pipeline.Warnings;

namespace SlicerNet.Core.ToolChange;

/// <summary>换刀警告码。W-TC-007 由 P8（阶段 80）、W-TC-009 由 P2（阶段 20）发出。</summary>
public static class TcWarnings
{
    public static readonly WarningCode WTc003 = new(TcCodes.WTc003, StageIds.ToolChange, "S-TC-001 3.6.5(4) 3.10.1(3)");

    public static readonly WarningCode WTc004 = new(TcCodes.WTc004, StageIds.ToolChange, "S-TC-001 3.10.1(4)");

    public static readonly WarningCode WTc005 = new(TcCodes.WTc005, StageIds.ToolChange, "S-TC-001 3.4.4");

    public static readonly WarningCode WTc008 = new(TcCodes.WTc008, StageIds.ToolChange, "S-TC-001 3.9.3");

    /// <summary>同时处于升温中的头多于 2 个（信息级；P8 温度解析之后跟踪）。</summary>
    public static readonly WarningCode WTc007 = new("W-TC-007", StageIds.Gcode, "S-TC-001 3.5.6(2)");

    /// <summary>换料模板没有换头行，已照原版在模板之后补写 <c>T{n}</c>：P8 每次切片发出一次。</summary>
    public static readonly WarningCode WTc024 = new("W-TC-024", StageIds.Gcode, "S-MACRO-001 3.6.2(6)");

    /// <summary><c>delta_temperature</c> ≠ 0：P2 静态判定时发出，不判不支持。</summary>
    public static readonly WarningCode WTc009 = new(TcCodes.WTc009, StageIds.SupportAndPreSliceChecks, "S-TC-001 3.5.4(5)");


    /// <summary>塔服务的耗材分属多个材料族、高宽比 ≤ 2 而被接受（信息级）。</summary>
    public static readonly WarningCode WTc012 = new(TcCodes.WTc012, StageIds.ToolChange, "S-TC-001 3.10.1(5)");

    /// <summary>用到擦拭塔而所选盘的下标越出塔位向量，照原版取第 0 个元素：P2 静态判定时发出，塔位照常过全部自检。</summary>
    public static readonly WarningCode WTc014 = new(TcCodes.WTc014, StageIds.SupportAndPreSliceChecks, "S-TC-001 3.6.6");

    /// <summary>P2 支撑占地估计可能触及擦拭塔（只提示、不拒切）：P2 发出，E-TC-001 由 P7t / P8 按实际支撑判。</summary>
    public static readonly WarningCode WTc015 = new(TcCodes.WTc015, StageIds.SupportAndPreSliceChecks, "S-TC-001 3.10.1");

    /// <summary>塔位已照原版在切片前夹回可打印区（原版日志同一行）：P2 发出，消息为原坐标、新坐标与估算尺寸。</summary>
    public static readonly WarningCode WTc016 = new(TcCodes.WTc016, StageIds.SupportAndPreSliceChecks, "D-TWC-001 3.3");

    /// <summary>擦拭塔已自动挪开：重准备后的 P2 发出，消息为原坐标与新坐标。</summary>
    public static readonly WarningCode WTc021 = new(TcCodes.WTc021, StageIds.SupportAndPreSliceChecks, "D-TWA-001 3.4");

    /// <summary>实际塔（含 brim）出可打印区，已把塔移进可打印区：重准备后的 P2 发出，消息为原坐标与新坐标。</summary>
    public static readonly WarningCode WTc022 = new(TcCodes.WTc022, StageIds.SupportAndPreSliceChecks, "D-TWC-002");

    /// <summary>
    /// 实际塔（P7t 终值外缘）与物体凸包正面积相交：照原版只警告、照常出件，每个作业一条
    /// 〔官方 2.4.1 Print.cpp；Lix 3bd21e04：<c>"Prime Tower" + " is too close to others, and collisions may be caused.\n"</c>〕。
    /// </summary>
    public static readonly WarningCode WTc023 = new(TcCodes.WTc023, StageIds.ToolChange, "D-TWC-006");

    /// <summary>本模块全部警告码（登记顺序）。</summary>
    /// <summary>`wipe_tower_filament` 越界（&lt; 0 或 &gt; 头数），照原版按 0（自动）处理。</summary>
    public static readonly WarningCode WTc017 = new(TcCodes.WTc017, StageIds.SupportAndPreSliceChecks, "D-WTF-001 2.1");

    /// <summary>擦拭塔的首层估算外形（外扩 brim）碰缠绕检测禁区（原版只告警）。</summary>
    public static readonly WarningCode WTc018 = new(TcCodes.WTc018, StageIds.SupportAndPreSliceChecks, "D-WRP-001 2");

    /// <summary>开缠绕检测而未开擦拭塔（原版只告警）。</summary>
    public static readonly WarningCode WTc019 = new(TcCodes.WTc019, StageIds.SupportAndPreSliceChecks, "D-WRP-001 2");

    /// <summary>预挤挤出与前两层的打印范围或塔重叠（只告警）〔Lix 3bd21e04：GCode.cpp，非 Marlin 时只告警〕。</summary>
    public static readonly WarningCode WTc020 = new(TcCodes.WTc020, StageIds.ToolChange, "S-TC-001 3.7.10(11)");

    /// <summary>跳过稀疏层时机头会碰物体，擦拭塔已挪开：重准备后的 P2 发出，消息为原坐标与新坐标。</summary>
    public static readonly WarningCode WTc025 = new(TcCodes.WTc025, StageIds.SupportAndPreSliceChecks, "D-TCO-005 0.4");

    /// <summary>跳过稀疏层时机头会碰物体且挪不开：P7t 按实际塔终判不过，本次改打整塔。</summary>
    public static readonly WarningCode WTc026 = new(TcCodes.WTc026, StageIds.ToolChange, "D-TCO-005 0.4");

    /// <summary>P2：跳过稀疏层时机头可能碰物体、擦拭塔挪不开；切片时由 P7t 终判（实时检查与切片同一提示）。</summary>
    public static readonly WarningCode WTc027 = new(TcCodes.WTc027, StageIds.SupportAndPreSliceChecks, "D-TCO-005 0.4");

    public static readonly WarningCode[] All = [WTc003, WTc004, WTc005, WTc007, WTc008, WTc009, WTc012, WTc014, WTc015, WTc016, WTc017, WTc018, WTc019, WTc020, WTc021, WTc022, WTc023, WTc024, WTc025, WTc026, WTc027];
}
