using System;
using System.IO;
using System.Text;

namespace SlicerNet.Core.Mdl.Xml;

public sealed record XmlLimits(int MaxDepth = 64, long MaxAttributeLength = 64L << 20, int MaxAttributes = 1000)
{
    public static XmlLimits Default { get; } = new();
}

/// <summary>
/// 解压流与 <c>XmlReader</c> 之间的字节级守卫：先嗅探编码（UTF-16/32 的 BOM 或无 BOM 形式、
/// XML 声明中非 UTF-8 的 encoding → E-XML-ENCODING），再以线性状态机随字节流过检查 DOCTYPE、嵌套深度、
/// 属性值长度（按 Unicode 码点计）与单元素属性数。不是 XML 解析器：格式错误留给 <c>XmlReader</c>。零分配。
/// </summary>
public sealed class XmlGuardStream : Stream
{
    private const int SniffBytes = 1024;

    private readonly Stream inner;
    private readonly XmlLimits limits;
    private readonly string partPath;
    private byte[]? prefix;
    private int prefixPos;
    private int prefixLen;
    private long position;

    private State state = State.Text;
    private int depth;
    private int attrs;
    private long attrLen;
    private byte quote;
    private bool slashBefore;
    private int match;      // Bang 状态下已匹配的字符数；结束标记匹配进度
    private int kind;       // 1 注释，2 CDATA，3 DOCTYPE
    private int run;        // 连续的 '-' / ']' / '?' 个数

    public XmlGuardStream(Stream inner, string partPath, XmlLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        this.inner = inner;
        this.partPath = partPath;
        this.limits = limits ?? XmlLimits.Default;
    }

    private enum State
    {
        Text,
        Lt,
        StartTag,
        AttrValue,
        EndTag,
        Bang,
        Comment,
        CData,
        Pi,
        Skip,
    }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => position;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (prefix is null)
        {
            Sniff();
        }

        int n;
        if (prefixPos < prefixLen)
        {
            n = Math.Min(buffer.Length, prefixLen - prefixPos);
            prefix.AsSpan(prefixPos, n).CopyTo(buffer);
            prefixPos += n;
        }
        else
        {
            n = inner.Read(buffer);
        }

        Scan(buffer[..n]);
        return n;
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
        }

        base.Dispose(disposing);
    }

    private ImportException Fail(string code, string message) => new(code, message, partPath, position);

    private void Sniff()
    {
        prefix = new byte[SniffBytes];
        while (prefixLen < SniffBytes)
        {
            int n = inner.Read(prefix.AsSpan(prefixLen));
            if (n == 0)
            {
                break;
            }

            prefixLen += n;
        }

        ReadOnlySpan<byte> p = prefix.AsSpan(0, prefixLen);
        if (p.StartsWith((ReadOnlySpan<byte>)[0x00, 0x00, 0xFE, 0xFF]) || p.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE, 0x00, 0x00])
            || p.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]) || p.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE])
            || p.StartsWith((ReadOnlySpan<byte>)[0x3C, 0x00]) || p.StartsWith((ReadOnlySpan<byte>)[0x00, 0x3C]))
        {
            throw Fail(MdlCodes.XmlEncoding, "XML part is not UTF-8 encoded");
        }

        if (p.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            p = p[3..];
        }

        if (p.StartsWith("<?xml"u8) && p.Length > 5 && IsXmlSpace(p[5]))
        {
            int end = p.IndexOf("?>"u8);
            ReadOnlySpan<byte> decl = end < 0 ? p : p[..end];
            int e = decl.IndexOf("encoding"u8);
            if (e >= 0)
            {
                ReadOnlySpan<byte> rest = decl[(e + 8)..].TrimStart(" \t\r\n"u8);
                if (rest.Length > 0 && rest[0] == '=')
                {
                    rest = rest[1..].TrimStart(" \t\r\n"u8);
                    if (rest.Length > 0 && (rest[0] == '"' || rest[0] == '\''))
                    {
                        int close = rest[1..].IndexOf(rest[0]);
                        ReadOnlySpan<byte> name = close < 0 ? rest[1..] : rest.Slice(1, close);
                        if (!Ascii.EqualsIgnoreCase(name, "UTF-8"u8))
                        {
                            throw Fail(MdlCodes.XmlEncoding, "XML declaration names an encoding other than UTF-8");
                        }
                    }
                }
            }
        }
    }

    private static bool IsXmlSpace(byte b) => b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n';

    private void Scan(ReadOnlySpan<byte> data)
    {
        for (int i = 0; i < data.Length; i++)
        {
            byte b = data[i];
            switch (state)
            {
                case State.Text:
                    if (b == '<')
                    {
                        state = State.Lt;
                    }

                    break;
                case State.Lt:
                    if (b == '/')
                    {
                        depth--;
                        state = State.EndTag;
                    }
                    else if (b == '!')
                    {
                        match = 0;
                        state = State.Bang;
                    }
                    else if (b == '?')
                    {
                        run = 0;
                        state = State.Pi;
                    }
                    else
                    {
                        if (++depth > limits.MaxDepth)
                        {
                            position += i;
                            throw Fail(MdlCodes.LimitXmlDepth, $"XML nesting depth exceeds {limits.MaxDepth}");
                        }

                        attrs = 0;
                        slashBefore = false;
                        state = State.StartTag;
                    }

                    break;
                case State.StartTag:
                    if (b == '"' || b == '\'')
                    {
                        if (++attrs > limits.MaxAttributes)
                        {
                            position += i;
                            throw Fail(MdlCodes.LimitAttrs, $"element has more than {limits.MaxAttributes} attributes");
                        }

                        quote = b;
                        attrLen = 0;
                        state = State.AttrValue;
                    }
                    else if (b == '>')
                    {
                        if (slashBefore)
                        {
                            depth--;
                        }

                        state = State.Text;
                    }
                    else
                    {
                        slashBefore = b == '/';
                    }

                    break;
                case State.AttrValue:
                    if (b == quote)
                    {
                        slashBefore = false;
                        state = State.StartTag;
                    }
                    else if ((b & 0xC0) != 0x80 && ++attrLen > limits.MaxAttributeLength)
                    {
                        position += i;
                        throw Fail(MdlCodes.LimitAttrLen, $"attribute value longer than {limits.MaxAttributeLength} characters");
                    }

                    break;
                case State.EndTag:
                    if (b == '>')
                    {
                        state = State.Text;
                    }

                    break;
                case State.Bang:
                    BangByte(b, i);
                    break;
                case State.Comment:
                    state = EndRun(b, (byte)'-', 2, State.Comment);
                    break;
                case State.CData:
                    state = EndRun(b, (byte)']', 2, State.CData);
                    break;
                case State.Pi:
                    state = EndRun(b, (byte)'?', 1, State.Pi);
                    break;
                case State.Skip:
                    if (b == '>')
                    {
                        state = State.Text;
                    }

                    break;
            }

        }

        position += data.Length;
    }

    // 结束标记 "-->"、"]]>"、"?>"：至少 need 个 c 之后紧跟 '>'。
    private State EndRun(byte b, byte c, int need, State stay)
    {
        if (b == c)
        {
            run++;
            return stay;
        }

        if (b == '>' && run >= need)
        {
            return State.Text;
        }

        run = 0;
        return stay;
    }

    // "<!" 之后：按首字符确定候选（"--" 注释、"[CDATA["、"D" 即 DOCTYPE），逐字节匹配；不符即交给 XmlReader 报错。
    private void BangByte(byte b, int i)
    {
        if (match == 0)
        {
            kind = b switch { (byte)'-' => 1, (byte)'[' => 2, (byte)'D' => 3, _ => 0 };
            if (kind == 0)
            {
                state = State.Skip;
                return;
            }

            // XML 中 "<!D" 只能是 DOCTYPE 的开头（否则即格式错误）；XmlReader 在这一字节就判定 DTD，守卫须同样早。
            if (kind == 3)
            {
                position += i;
                throw Fail(MdlCodes.XmlDtd, "DOCTYPE is not allowed");
            }

            match = 1;
            return;
        }

        ReadOnlySpan<byte> target = kind == 1 ? "--"u8 : "[CDATA["u8;
        if (b != target[match])
        {
            state = State.Skip;
            return;
        }

        if (++match < target.Length)
        {
            return;
        }

        run = 0;
        switch (kind)
        {
            case 1:
                state = State.Comment;
                break;
            default:
                state = State.CData;
                break;
        }
    }
}
