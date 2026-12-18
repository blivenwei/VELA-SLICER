using System;
using System.Buffers;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SlicerNet.Core.Mdl.ThreeMf.Write;

/// <summary>
/// 分块并行生成、按序写出的文本（D-PERF-010 第 5 期，子模型冷写）：第 i 块由 <c>render(i, block)</c> 生成 UTF-8 字节，块与块互不依赖，
/// 在线程池上提前生成至多一个窗口的块，调用线程按 0, 1, 2, … 的次序写出（<see cref="WriterChunks"/>）。写出的字节与依次生成、依次写出的完全相同（每块各自是整行，
/// 不切开代理对；压缩、摘要、CRC 都在调用线程上按原次序做）。
/// </summary>
internal static class OrderedTextBlocks
{
    /// <summary>同时生成的块数上限（每块约 1 MB 文本）。</summary>
#pragma warning disable RS0030 // 只决定同时生成几块（调度），写出的字节不随它变化（ADR-004 豁免，同 ThreeMfImporter.Workers 的口径）。
    private static readonly int Window = Math.Clamp(Environment.ProcessorCount * 2, 2, 64);
#pragma warning restore RS0030

    public static void Write(WriterChunks s, int count, Action<int, Utf8Block> render, CancellationToken cancel)
    {
        if (count <= 0)
        {
            return;
        }

        if (count == 1)
        {
            cancel.ThrowIfCancellationRequested();
            using var only = new Utf8Block();
            render(0, only);
            only.WriteTo(s);
            return;
        }

        var tasks = new Task<Utf8Block>?[count];
        int started = 0;
        int next = 0;
        void Start(int i) => tasks[i] = Task.Run(() =>
        {
            cancel.ThrowIfCancellationRequested();
            var block = new Utf8Block();
            try
            {
                render(i, block);
                return block;
            }
            catch
            {
                block.Dispose();
                throw;
            }
        }, CancellationToken.None);

        try
        {
            for (int end = Math.Min(count, Window); started < end; started++)
            {
                Start(started);
            }

            for (; next < count; next++)
            {
                cancel.ThrowIfCancellationRequested();
                Task<Utf8Block> current = tasks[next]!;
                tasks[next] = null; // 已取走：下面写出或失败都由这里归还
                using (Utf8Block block = current.GetAwaiter().GetResult())
                {
                    block.WriteTo(s);
                }

                if (started < count)
                {
                    Start(started++);
                }
            }
        }
        finally
        {
            // 失败（取消、生成或写出出错）时：已开始、未写出的块生成完即归还缓冲，不等。
            for (int i = next; i < started; i++)
            {
                _ = tasks[i]?.ContinueWith(static t =>
                {
                    if (t.Status == TaskStatus.RanToCompletion)
                    {
                        t.Result.Dispose();
                    }
                    else
                    {
                        _ = t.Exception; // 失败的块不再有人等：标记为已观察
                    }
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
    }

    /// <summary>一块文本的 UTF-8 字节（缓冲取自共享池，用完归还）。</summary>
    internal sealed class Utf8Block : IDisposable
    {
        private byte[] buffer = ArrayPool<byte>.Shared.Rent(1 << 16);
        private int length;

        public void Write(string text)
        {
            Ensure(Encoding.UTF8.GetMaxByteCount(text.Length));
            length += Encoding.UTF8.GetBytes(text, buffer.AsSpan(length));
        }

        public void Write(char c)
        {
            if (c < 0x80)
            {
                Ensure(1);
                buffer[length++] = (byte)c;
            }
            else
            {
                Write(c.ToString());
            }
        }

        public void WriteTo(WriterChunks s) => s.Write(buffer.AsSpan(0, length));

        /// <summary>清空已写的字节（缓冲留用）。</summary>
        public void Clear() => length = 0;

        private void Ensure(int more)
        {
            if (length + more <= buffer.Length)
            {
                return;
            }

            byte[] grown = ArrayPool<byte>.Shared.Rent(Math.Max(buffer.Length * 2, length + more));
            buffer.AsSpan(0, length).CopyTo(grown);
            ArrayPool<byte>.Shared.Return(buffer);
            buffer = grown;
        }

        public void Dispose()
        {
            byte[] b = buffer;
            buffer = [];
            length = 0;
            if (b.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(b);
            }
        }
    }

    /// <summary>
    /// 按 <see cref="StreamWriter"/>（缓冲 <see cref="CharsPerWrite"/> 个字符、UTF-8）的节奏把字节交给底层流：每满 <see cref="CharsPerWrite"/> 字节写一次，
    /// 收尾写余下的并 <see cref="Stream.Flush"/>（StreamWriter 释放时同样冲洗底层流）。deflate 的输出随每次写入的长度变（zlib-ng），
    /// 节奏相同才与逐行写法压出相同的字节；只在全部文本为 ASCII（一个字符一个字节）时成立，调用方负责判定。
    /// </summary>
    internal sealed class WriterChunks(Stream inner) : IDisposable
    {
        /// <summary>逐行写法的 StreamWriter 缓冲字符数（GeometryParts.WriteSubModelSerial）。</summary>
        public const int CharsPerWrite = 1 << 16;

        private byte[] pending = ArrayPool<byte>.Shared.Rent(CharsPerWrite);
        private int used;

        public void Write(ReadOnlySpan<byte> data)
        {
            while (data.Length > 0)
            {
                int n = Math.Min(CharsPerWrite - used, data.Length);
                data[..n].CopyTo(pending.AsSpan(used));
                used += n;
                data = data[n..];
                if (used == CharsPerWrite)
                {
                    inner.Write(pending, 0, used);
                    used = 0;
                }
            }
        }

        /// <summary>写出余下的字节并冲洗底层流。</summary>
        public void Finish()
        {
            if (used > 0)
            {
                inner.Write(pending, 0, used);
                used = 0;
            }

            inner.Flush();
        }

        public void Dispose()
        {
            byte[] p = pending;
            pending = [];
            if (p.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(p);
            }
        }
    }
}
