using System;

namespace SlicerNet.Core.Pipeline.Warnings;

/// <summary>
/// 命令序号 → 输出文件物理行号的映射，由 P9 写出阶段在写出时给出。
/// 下标为命令序号（从 0 起），值为该命令所在的物理行号（从 1 起，严格递增）。
/// </summary>
public sealed class LineMap
{
    private readonly long[] _lines;

    /// <summary>复制 <paramref name="lines"/> 构造。行号不 ≥ 1 或不严格递增时抛出 <see cref="ArgumentException"/>。</summary>
    public LineMap(ReadOnlySpan<long> lines)
    {
        for (int i = 0; i < lines.Length; i++)
        {
            if (lines[i] < 1 || (i > 0 && lines[i] <= lines[i - 1]))
            {
                throw new ArgumentException("line numbers must be >= 1 and strictly increasing", nameof(lines));
            }
        }

        _lines = lines.ToArray();
    }

    /// <summary>
    /// 带未写出行的映射：<paramref name="unwritten"/> 为真的命令没有写进文件（风扇重排挪走的行、螺旋花瓶后处理删去的行），
    /// 其行号取它之前最近写出的那一行（之前没有时为 1），只要求 ≥ 1 且不减；写出的命令之间照旧严格递增。不满足时抛出 <see cref="ArgumentException"/>。
    /// </summary>
    public LineMap(ReadOnlySpan<long> lines, ReadOnlySpan<bool> unwritten)
    {
        if (unwritten.Length != lines.Length)
        {
            throw new ArgumentException("one unwritten flag per command", nameof(unwritten));
        }

        long lastWritten = 0;
        for (int i = 0; i < lines.Length; i++)
        {
            bool ok = unwritten[i]
                ? lines[i] >= 1 && lines[i] >= lastWritten && (i == 0 || lines[i] >= lines[i - 1])
                : lines[i] >= 1 && lines[i] > lastWritten && (i == 0 || lines[i] > lines[i - 1]);
            if (!ok)
            {
                throw new ArgumentException("line numbers must be >= 1 and strictly increasing over written commands", nameof(lines));
            }

            if (!unwritten[i])
            {
                lastWritten = lines[i];
            }
        }

        _lines = lines.ToArray();
    }

    /// <summary>命令数。</summary>
    public int Count => _lines.Length;

    /// <summary>
    /// 命令序号 <paramref name="streamPosition"/> 的物理行号。越界说明发出方给了不存在的命令序号（实现缺陷），
    /// 抛出 <see cref="InvalidOperationException"/>（按"内部错误"处理）。
    /// </summary>
    public long LineOf(long streamPosition)
    {
        if (streamPosition < 0 || streamPosition >= _lines.Length)
        {
            throw new InvalidOperationException("warning stream position outside the command stream");
        }

        return _lines[streamPosition];
    }
}
