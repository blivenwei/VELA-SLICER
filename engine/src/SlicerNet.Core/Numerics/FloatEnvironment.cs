using System;
using System.Runtime.CompilerServices;

namespace SlicerNet.Core.Numerics;

/// <summary>
/// 浮点环境检查：引擎启动时断言 IEEE 默认环境（非"冲零"模式）。
/// 操作数取自非内联方法，避免被编译期折叠。
/// </summary>
public static class FloatEnvironment
{
    /// <summary>非冲零时返回 true。</summary>
    public static bool IsIeeeDefault()
    {
        double tiny = SmallestSubnormal();
        double one = One();
        return tiny * one != 0.0 && tiny + tiny == tiny * 2.0 && (tiny + tiny) > tiny;
    }

    /// <summary>不满足时抛出 <see cref="InvalidOperationException"/>。</summary>
    public static void AssertIeeeDefault()
    {
        if (!IsIeeeDefault())
        {
            throw new InvalidOperationException("floating-point environment is not IEEE default (flush-to-zero or denormals-are-zero detected)");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double SmallestSubnormal() => double.Epsilon;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double One() => 1.0;
}
