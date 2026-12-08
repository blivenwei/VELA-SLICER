using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace SlicerNet.Cli;

/// <summary>
/// 规范 JSON 写出：单行、无缩进、LF 结尾、整数无小数点。
/// 键必须由调用方按 UTF-8 字节序给出，本类型逐对象断言（顺序错误是编程错误，抛出 → 70），因此不做排序。
/// 过渡实现：流水线的 CanonicalJsonWriter 合入后改为复用它。
/// </summary>
internal sealed class CanonicalJson : IDisposable
{
    private static readonly JsonWriterOptions Options = new()
    {
        Indented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        SkipValidation = false,
    };

    private readonly MemoryStream _stream = new();
    private readonly Utf8JsonWriter _writer;
    private readonly Stack<byte[]?> _lastKey = new();

    public CanonicalJson()
    {
        _writer = new Utf8JsonWriter(_stream, Options);
    }

    public CanonicalJson BeginObject()
    {
        _writer.WriteStartObject();
        _lastKey.Push(null);
        return this;
    }

    public CanonicalJson EndObject()
    {
        _writer.WriteEndObject();
        _lastKey.Pop();
        return this;
    }

    public CanonicalJson BeginArray()
    {
        _writer.WriteStartArray();
        return this;
    }

    public CanonicalJson EndArray()
    {
        _writer.WriteEndArray();
        return this;
    }

    public CanonicalJson Key(string name)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(name);
        byte[]? previous = _lastKey.Pop();
        if (previous is not null && ((ReadOnlySpan<byte>)previous).SequenceCompareTo(utf8) >= 0)
        {
            throw new InvalidOperationException("JSON keys must be written in strictly increasing UTF-8 byte order: '" + name + "'");
        }

        _lastKey.Push(utf8);
        _writer.WritePropertyName(utf8);
        return this;
    }

    public CanonicalJson String(string value)
    {
        _writer.WriteStringValue(value);
        return this;
    }

    public CanonicalJson Integer(long value)
    {
        _writer.WriteNumberValue(value);
        return this;
    }

    public CanonicalJson Bool(bool value)
    {
        _writer.WriteBooleanValue(value);
        return this;
    }

    public CanonicalJson Null()
    {
        _writer.WriteNullValue();
        return this;
    }

    public void Dispose()
    {
        _writer.Dispose();
        _stream.Dispose();
    }

    /// <summary>结束写出并返回字节（末尾一个 LF）。</summary>
    public byte[] ToBytes()
    {
        _writer.Flush();
        _stream.WriteByte((byte)'\n');
        return _stream.ToArray();
    }
}
