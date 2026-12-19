using System;
using System.Runtime;
using System.Threading;
using SlicerNet.Core.Session;

namespace SlicerNet.Core;

/// <summary>
/// 内存不够时的处理（负责人 2026-12-18 选甲：撤掉三角形上限后，内存分配失败不得崩溃或卡死，要成为看得懂的错误，文档不变、可撤销）。
/// 大块分配前用 <see cref="MemoryFailPoint"/> 先查可用内存，不够即抛 <see cref="InsufficientMemoryException"/>，不等分配到一半再失败；
/// 抛出的 <see cref="OutOfMemoryException"/>（含其子类 <see cref="InsufficientMemoryException"/>）在读入与各编辑命令的边界变成
/// "Unsupported" + <see cref="Message"/>，应用按这段文字给出中文说明。编辑都在不可变状态上建新状态，失败时会话状态不变。
/// 原版没有这一层：内存不够时 C++ 抛 std::bad_alloc，界面报错或退出。
/// </summary>
public static class MemoryCheck
{
    /// <summary>错误消息的开头，应用按它识别（OperationFailureText）。</summary>
    public const string Message = "Not enough memory";

    /// <summary>不查的小分配：64 MiB 以下。</summary>
    private const long CheckFromBytes = 64L << 20;

    private static readonly AsyncLocal<long?> Injected = new();

    /// <summary>测试用：本异步流里所需字节超过此值即当作内存不够（null：不注入）。</summary>
    internal static long? InjectedLimitBytes
    {
        get => Injected.Value;
        set => Injected.Value = value;
    }

    /// <summary>要分配约 <paramref name="bytes"/> 字节之前调用：不够时抛 <see cref="InsufficientMemoryException"/>。</summary>
    public static void Reserve(long bytes)
    {
        if (Injected.Value is { } limit && bytes > limit)
        {
            throw new InsufficientMemoryException(Message);
        }

        if (bytes < CheckFromBytes)
        {
            return;
        }

        using var point = new MemoryFailPoint((int)Math.Min(int.MaxValue, (bytes + (1L << 20) - 1) >> 20));
    }

    /// <summary>是不是内存不够（<see cref="InsufficientMemoryException"/> 是 <see cref="OutOfMemoryException"/> 的子类）。</summary>
    public static bool IsMemory(Exception e) => e is OutOfMemoryException;

    /// <summary>命令边界的错误码：内存不够为 "Unsupported"，否则为 <paramref name="otherwise"/>。</summary>
    public static string Code(Exception e, string otherwise) => IsMemory(e) ? "Unsupported" : otherwise;

    /// <summary>命令边界的消息：内存不够为 <see cref="Message"/> 句，否则为 <paramref name="otherwise"/>。</summary>
    public static string Text(Exception e, string otherwise) => IsMemory(e) ? Message + " to finish the operation." : otherwise;

    /// <summary>失败消息是否出自内存不够（保存核对把读回的失败消息接在自己的文字后面，按此改回 "Unsupported"）。</summary>
    public static bool IsMemoryText(string? message) => message is not null && message.Contains(Message, StringComparison.Ordinal);

    /// <summary>读入或编辑在会话层的失败结果。</summary>
    internal static SessionOutcome Fail(string what) => SessionOutcome.Fail("Unsupported", Message + " " + what);
}
