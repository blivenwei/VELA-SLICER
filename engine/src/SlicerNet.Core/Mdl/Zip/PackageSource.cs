using System;
using System.IO;
using Microsoft.Win32.SafeHandles;

namespace SlicerNet.Core.Mdl.Zip;

/// <summary>可定位读取的输入。按偏移读取，线程安全。</summary>
public interface IPackageSource
{
    public long Length { get; }

    /// <summary>从 <paramref name="offset"/> 读满 <paramref name="buffer"/>；越过末尾时抛 E-IO 以外的结构错误由调用方先行防止。</summary>
    public void ReadExactly(long offset, Span<byte> buffer);
}

/// <summary>内存块输入（Worker 协议传入的字节）。</summary>
public sealed class MemorySource(ReadOnlyMemory<byte> data) : IPackageSource
{
    public long Length => data.Length;

    public void ReadExactly(long offset, Span<byte> buffer)
    {
        if (offset < 0 || offset > data.Length - buffer.Length)
        {
            throw new ImportException(MdlCodes.ZipStruct, "read beyond end of package", position: offset);
        }

        data.Span.Slice((int)offset, buffer.Length).CopyTo(buffer);
    }
}

/// <summary>
/// 可取消的输入：每次读取前查 <paramref name="cancel"/>，已取消时抛 <see cref="OperationCanceledException"/>（D-PERF-010 第 5 期：编辑开始时取消后台切片检查，
/// 检查里重读暂存包的那段原先不查取消）。读入照常进行时与 <paramref name="inner"/> 逐字节相同；取消异常不是导入错误，导入器不把它转成 <see cref="ImportException"/>。
/// </summary>
internal sealed class CancellableSource(IPackageSource inner, System.Threading.CancellationToken cancel) : IPackageSource
{
    public long Length => inner.Length;

    public void ReadExactly(long offset, Span<byte> buffer)
    {
        cancel.ThrowIfCancellationRequested();
        inner.ReadExactly(offset, buffer);
    }
}

/// <summary>文件句柄输入（<see cref="RandomAccess"/>）。</summary>
public sealed class FileSource : IPackageSource, IDisposable
{
    private readonly SafeFileHandle handle;

    public FileSource(string path)
    {
        try
        {
            handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            Length = RandomAccess.GetLength(handle);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new ImportException(MdlCodes.Io, "cannot open input file");
        }
    }

    public long Length { get; }

    public void ReadExactly(long offset, Span<byte> buffer)
    {
        if (offset < 0 || offset > Length - buffer.Length)
        {
            throw new ImportException(MdlCodes.ZipStruct, "read beyond end of package", position: offset);
        }

        while (buffer.Length > 0)
        {
            int n;
            try
            {
                n = RandomAccess.Read(handle, buffer, offset);
            }
            catch (IOException)
            {
                throw new ImportException(MdlCodes.Io, "read error", position: offset);
            }

            if (n <= 0)
            {
                throw new ImportException(MdlCodes.Io, "unexpected end of file", position: offset);
            }

            buffer = buffer[n..];
            offset += n;
        }
    }

    public void Dispose() => handle.Dispose();
}
