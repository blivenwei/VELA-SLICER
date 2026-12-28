using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SlicerNet.Core.ToolChange.Report;

/// <summary>作业报告的 JSON 值：照原版 <c>nlohmann::json</c> 的 <c>dump(-1)</c> 写法〔Core JobReport.cpp〕：对象的键按 UTF-8
/// 字节序，逗号与冒号后无空格；整数不带小数点；浮点为最短往返写法（见 <see cref="NlohmannNumber"/>）；非 ASCII 字符原样，控制字符按 <c>\uXXXX</c>；不加行尾。</summary>
internal abstract class JobJson
{
    internal static JobJson Null { get; } = new Leaf("null");

    internal static JobJson Int(long v) => new Leaf(v.ToString(CultureInfo.InvariantCulture));

    internal static JobJson Num(double v) => new Leaf(NlohmannNumber(v));

    internal static JobJson Bool(bool v) => new Leaf(v ? "true" : "false");

    internal static JobJson Str(string v) => new StrLeaf(v);

    /// <summary>已按同一写法生成的 JSON 原文（如 <c>materials_applied</c>）。</summary>
    internal static JobJson Raw(string json) => new Leaf(json);

    public override string ToString()
    {
        var sb = new StringBuilder();
        Write(sb);
        return sb.ToString();
    }

    internal abstract void Write(StringBuilder sb);

    /// <summary>对象：键按字节序写出（同 <c>std::map&lt;std::string, …&gt;</c>）。</summary>
    internal sealed class Obj : JobJson
    {
        private readonly SortedDictionary<string, JobJson> _items = new(StringComparer.Ordinal);

        public Obj Add(string key, JobJson value)
        {
            _items[key] = value;
            return this;
        }

        public Obj Add(string key, long value) => Add(key, Int(value));

        public Obj Add(string key, double value) => Add(key, Num(value));

        public Obj Add(string key, bool value) => Add(key, Bool(value));

        public Obj Add(string key, string value) => Add(key, Str(value));

        internal override void Write(StringBuilder sb)
        {
            sb.Append('{');
            bool first = true;
            foreach (KeyValuePair<string, JobJson> kv in _items)
            {
                if (!first)
                {
                    sb.Append(',');
                }

                first = false;
                Quote(sb, kv.Key);
                sb.Append(':');
                kv.Value.Write(sb);
            }

            sb.Append('}');
        }
    }

    /// <summary>数组：按加入次序。</summary>
    internal sealed class Arr : JobJson
    {
        private readonly List<JobJson> _items = [];

        public int Count => _items.Count;

        public Arr Add(JobJson value)
        {
            _items.Add(value);
            return this;
        }

        internal override void Write(StringBuilder sb)
        {
            sb.Append('[');
            for (int i = 0; i < _items.Count; i++)
            {
                if (i > 0)
                {
                    sb.Append(',');
                }

                _items[i].Write(sb);
            }

            sb.Append(']');
        }
    }

    private sealed class Leaf(string text) : JobJson
    {
        internal override void Write(StringBuilder sb) => sb.Append(text);
    }

    private sealed class StrLeaf(string text) : JobJson
    {
        internal override void Write(StringBuilder sb) => Quote(sb, text);
    }

    private static void Quote(StringBuilder sb, string s)
    {
        sb.Append('"');
        foreach (char c in s)
        {
            switch (c)
            {
                case '"':
                    sb.Append("\\\"");
                    break;
                case '\\':
                    sb.Append("\\\\");
                    break;
                case '\b':
                    sb.Append("\\b");
                    break;
                case '\f':
                    sb.Append("\\f");
                    break;
                case '\n':
                    sb.Append("\\n");
                    break;
                case '\r':
                    sb.Append("\\r");
                    break;
                case '\t':
                    sb.Append("\\t");
                    break;
                default:
                    if (c < 0x20)
                    {
                        sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(c);
                    }

                    break;
            }
        }

        sb.Append('"');
    }

    /// <summary>
    /// nlohmann::json 的浮点写法（grisu2 最短往返位数 + format_buffer，min_exp = −4、max_exp = 15）：小数点位置 n 在 (−4, 15] 内写定点、整数值补 ".0"，
    /// 否则写 <c>d.ddde±XX</c>（指数至少两位）；零写 <c>0.0</c>。
    /// </summary>
    internal static string NlohmannNumber(double v)
    {
        if (!double.IsFinite(v))
        {
            return "null";
        }

        if (v == 0)
        {
            return double.IsNegative(v) ? "-0.0" : "0.0";
        }

        (ulong d, int e10) = Numerics.ShortestDecimal.Shortest(v);
        string digits = d.ToString(CultureInfo.InvariantCulture);
        int k = digits.Length, n = k + e10;
        var sb = new StringBuilder(32);
        if (v < 0)
        {
            sb.Append('-');
        }

        if (k <= n && n <= 15)
        {
            sb.Append(digits).Append('0', n - k).Append(".0");
        }
        else if (n > 0 && n <= 15)
        {
            sb.Append(digits, 0, n).Append('.').Append(digits, n, k - n);
        }
        else if (n > -4 && n <= 0)
        {
            sb.Append("0.").Append('0', -n).Append(digits);
        }
        else
        {
            sb.Append(digits[0]);
            if (k > 1)
            {
                sb.Append('.').Append(digits, 1, k - 1);
            }

            int e = n - 1;
            sb.Append('e').Append(e < 0 ? '-' : '+');
            int a = Math.Abs(e);
            sb.Append(a < 10 ? "0" + a.ToString(CultureInfo.InvariantCulture) : a.ToString(CultureInfo.InvariantCulture));
        }

        return sb.ToString();
    }
}
