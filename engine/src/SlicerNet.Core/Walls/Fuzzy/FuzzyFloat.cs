using System;

namespace SlicerNet.Core.Walls.Fuzzy;

/// <summary>
/// 绒毛皮与 libnoise 移植的乘加口径。原版源码中凡"乘积紧接加减"的表达式，在 C/C++ 默认 <c>-ffp-contract=on</c> 下由 clang 前端生成
/// <c>llvm.fmuladd</c>，在 arm64 上落为单次舍入的 <c>fmadd</c>（已对照参照构建的 arm64 反汇编逐处核对）。
/// x86-64（MSVC / 未开 FMA 的 GCC、clang）构建的原版不融合。两种原版的末位可能不同。
/// <para>
/// 本移植把每个这样的位置写成 <see cref="MulAdd"/>(a, b, c) = a·b + c，按 clang 的取法（加号左侧是乘积则融合左侧，否则融合右侧；
/// 减法 c − a·b 写成 MulAdd(−a, b, c)，a·b − c 写成 MulAdd(a, b, −c)，取负是精确运算）。<see cref="ClangArm64Contraction"/> 缺省为假：
/// 先乘后加两次舍入，与 x86-64 原版逐位相同；置真则用 <see cref="Math.FusedMultiplyAdd"/>，与 macOS arm64 原版逐位相同。
/// 进程内在首次使用绒毛皮之前设定，之后不改。
/// </para>
/// </summary>
internal static class FuzzyFloat
{
    /// <summary>真：按 macOS arm64 clang 原版融合乘加；假（缺省）：按 x86-64 原版分开舍入。</summary>
    internal static bool ClangArm64Contraction { get; set; }

    /// <summary>原版 <c>llvm.fmuladd(a, b, c)</c> 的位置：a·b + c。</summary>
    internal static double MulAdd(double a, double b, double c) =>
        ClangArm64Contraction ? Math.FusedMultiplyAdd(a, b, c) : (a * b) + c;
}
