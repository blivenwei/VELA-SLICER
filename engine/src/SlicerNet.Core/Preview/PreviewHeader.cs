using System;
using System.Buffers.Binary;

namespace SlicerNet.Core.Preview;

/// <summary>文件头这一层：外层头的生成只在这一个接口里，摘要与记录不受影响。</summary>
internal interface IPreviewHeaderWriter
{
    /// <summary>
    /// 写出外层头（文件偏移 0–15）。<paramref name="header"/> 是整个 80 字节文件头，其中偏移 16–79 的摘要已写好，实现不得改动。
    /// </summary>
    public void Write(Span<byte> header, ulong recordCount);
}

/// <summary>
/// PreviewExchange v1 外层头：magic "OCRP"、文件版本 1、摘要长度 64、记录长度 112，全部小端。
/// 读取方逐个比对这四个值，不同即整份拒绝。
/// </summary>
internal sealed class V1PreviewHeader : IPreviewHeaderWriter
{
    public static V1PreviewHeader Instance { get; } = new();

    public void Write(Span<byte> header, ulong recordCount)
    {
        if (header.Length != PreviewFormat.HeaderSize)
        {
            throw new ArgumentException("header must be exactly 80 bytes", nameof(header));
        }

        BinaryPrimitives.WriteUInt32LittleEndian(header[0..], PreviewFormat.Magic);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], PreviewFormat.FileVersion);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..], PreviewFormat.SummarySize);
        BinaryPrimitives.WriteInt32LittleEndian(header[12..], PreviewFormat.RecordSize);
    }
}
