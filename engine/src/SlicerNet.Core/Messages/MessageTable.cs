using System;
using System.Collections.Generic;
using System.Text;

namespace SlicerNet.Core.Messages;

public enum MessageSyntax
{
    /// <summary>本库自有：<c>{name}</c>；<c>[…]</c> 为可选段（其中参数都有值才写出）；字面的 <c>{ } [ ]</c> 写两遍。</summary>
    Named,

    /// <summary>原版 msgid 原文：boost <c>%1%</c>… 或 printf <c>%s</c>、<c>%d</c>…，第 k 个占位符取第 k 个参数；<c>%%</c> 为字面 %。</summary>
    Libslic3r,
}

/// <summary>
/// 消息表的一条（由 <c>scripts/gen-messages.py</c> 生成，见 <see cref="MessageTableData"/>）。
/// <paramref name="Fallback"/>：R2 提示缺参数时整段改用的句子；<paramref name="Detail"/>：配置诊断变体套框架之前的说明句；
/// <paramref name="Parts"/>：组合条目的各部件（此时 <paramref name="Template"/> 为空串）；<paramref name="BlocksPrint"/>：作为切片警告出现时拦打印。
/// </summary>
public sealed record MessageEntry(string Code, MessageSyntax Syntax, string Template, IReadOnlyList<string> Params, string? Fallback, string? Detail,
    IReadOnlyList<MessagePart>? Parts = null, bool BlocksPrint = false);

/// <summary>
/// 组合条目的一个部件：自有语法的模板与参数名，后接 <paramref name="Suffix"/>。
/// <paramref name="Repeat"/> 不为 null 时，部件对该 list 参数的前 <paramref name="Max"/> 项各代入一次（参数名为该项的字段），每次后接 <paramref name="Suffix"/>；
/// 否则参数取自条目本身。
/// </summary>
public sealed record MessagePart(string Template, IReadOnlyList<string> Params, string? Repeat, int Max, string Suffix);

/// <summary>
/// 一个消息参数：名称与已格式化的值（数值经 <c>NumberFormatter</c> 等现行写法格式化后传入）。
/// 值为 null 表示缺值：只允许出现在模板的可选段 <c>[…]</c> 中（该段整段省略），输出的参数中也省略。
/// </summary>
public readonly record struct MessageArg(string Name, string? Value)
{
    /// <summary>list 参数（只用于组合条目）的各项，每项为该部件参数名下的值；此时 <see cref="Value"/> 为 null。输出中写成对象数组。</summary>
    public IReadOnlyList<MessageArg[]>? Items { get; init; }

    /// <summary>
    /// 该参数的值是另一条消息的英文文本时（如 E-CLI-001.blocked 的 {message} 引第一条拦截项），那条消息本身。
    /// 输出 params 时另写 <c>&lt;name&gt;.@id</c> 与 <c>&lt;name&gt;.&lt;参数&gt;</c>，应用据此分别翻译外层与内层；不影响英文文本。
    /// </summary>
    public MessageText? Nested { get; init; }

    /// <summary>值为另一条消息的参数：值取其英文文本。</summary>
    public static MessageArg Quote(string name, MessageText nested) => new(name, nested.Text) { Nested = nested };

    public static implicit operator MessageArg((string Name, string? Value) t) => new(t.Name, t.Value);

    /// <summary>list 参数。</summary>
    public static MessageArg List(string name, IReadOnlyList<MessageArg[]> items) => new(name, null) { Items = items };
}

/// <summary>代入参数后的消息：代码、参数（按表中声明次序）与英文文本。</summary>
public sealed record MessageText(string Code, IReadOnlyList<MessageArg> Params, string Text);

/// <summary>
/// 本库输出英文文本的唯一出口：按代码查生成表，代入参数。
/// 不认识的代码、参数名或个数与表不符都是程序错误（<c>gen-messages.py --check</c> 在构建前拦住），抛 <see cref="InvalidOperationException"/>。
/// </summary>
public static class MessageTable
{
    private static readonly MessageEntry[] Entries = MessageTableData.Create();
    private static readonly Dictionary<string, MessageEntry> ByCode = Build();

    /// <summary>全部条目（按消息号排序，生成表的次序）。</summary>
    public static IReadOnlyList<MessageEntry> All => Entries;

    public static bool Contains(string code) => ByCode.ContainsKey(code);

    /// <summary>
    /// 消息号作为切片警告出现时是否拦打印（<c>warnings.json</c> 的 <c>blocks_print</c>）。
    /// 不在表中的消息号为 false（只有表中写"是"的才拦）。
    /// </summary>
    public static bool BlocksPrint(string messageId) => ByCode.TryGetValue(messageId, out MessageEntry? e) && e.BlocksPrint;

    /// <summary>按代码取条目。</summary>
    public static MessageEntry Entry(string code) =>
        ByCode.TryGetValue(code, out MessageEntry? e) ? e : throw new InvalidOperationException("internal error: message code " + code + " is not in the message table (S-MSG-001)");

    /// <summary>代入参数，返回代码、参数与英文文本。</summary>
    public static MessageText Text(string code, params MessageArg[] args) => new(code, args, Format(code, args));

    /// <summary>配置诊断变体的说明句（不含框架）代入参数后的英文文本；参数与 <see cref="Format"/> 相同。</summary>
    public static string DetailText(string code, params MessageArg[] args)
    {
        MessageEntry e = Checked(code, args);
        if (e.Detail is null)
        {
            throw new InvalidOperationException("internal error: message " + code + " has no detail sentence (S-MSG-001)");
        }

        return FillNamed(e with { Template = e.Detail }, args);
    }

    /// <summary>查条目并核对参数：须与表中声明的名称、次序完全一致。</summary>
    private static MessageEntry Checked(string code, MessageArg[] args)
    {
        ArgumentNullException.ThrowIfNull(code);
        ArgumentNullException.ThrowIfNull(args);
        if (!ByCode.TryGetValue(code, out MessageEntry? e))
        {
            throw new InvalidOperationException("internal error: message code " + code + " is not in the message table (S-MSG-001)");
        }

        if (args.Length != e.Params.Count)
        {
            throw new InvalidOperationException("internal error: message " + code + " takes " + e.Params.Count + " parameters, got " + args.Length + " (S-MSG-001)");
        }

        for (int i = 0; i < args.Length; i++)
        {
            if (!string.Equals(args[i].Name, e.Params[i], StringComparison.Ordinal))
            {
                throw new InvalidOperationException("internal error: message " + code + " parameter " + (i + 1) + " must be '" + e.Params[i] + "' (S-MSG-001)");
            }

            // list 参数只出现在组合条目、作为某个重复部件的"重复"参数；其余参数都是标量。
            MessagePart? repeated = RepeatedPart(e, args[i].Name);
            if (repeated is null ? args[i].Items is not null : args[i].Items is null || args[i].Value is not null)
            {
                throw new InvalidOperationException("internal error: message " + code + " parameter '" + args[i].Name + "' must be a " + (repeated is null ? "scalar" : "list") + " (S-MSG-001)");
            }

            if (repeated is not null)
            {
                // 每一项都核对（输出写出全部项，渲染只取前 Max 项）：字段名、次序，以及必填字段有值（试代入一次）。
                MessageEntry pe = e with { Template = repeated.Template, Params = repeated.Params, Parts = null };
                foreach (MessageArg[] item in args[i].Items!)
                {
                    CheckListItem(code, repeated, item);
                    _ = FillNamed(pe, item);
                }
            }
        }

        return e;
    }

    private static MessagePart? RepeatedPart(MessageEntry e, string name)
    {
        if (e.Parts is null)
        {
            return null;
        }

        foreach (MessagePart part in e.Parts)
        {
            if (string.Equals(part.Repeat, name, StringComparison.Ordinal))
            {
                return part;
            }
        }

        return null;
    }

    private static void CheckListItem(string code, MessagePart part, MessageArg[] item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Length != part.Params.Count)
        {
            throw new InvalidOperationException("internal error: message " + code + " list item has " + item.Length + " fields, expected " + part.Params.Count + " (S-MSG-001)");
        }

        for (int f = 0; f < item.Length; f++)
        {
            if (!string.Equals(item[f].Name, part.Params[f], StringComparison.Ordinal) || item[f].Items is not null)
            {
                throw new InvalidOperationException("internal error: message " + code + " list field " + (f + 1) + " must be the scalar '" + part.Params[f] + "' (S-MSG-001)");
            }
        }
    }

    /// <summary>代入参数，返回英文文本。参数须与表中声明的名称、次序完全一致。</summary>
    public static string Format(string code, params MessageArg[] args)
    {
        MessageEntry e = Checked(code, args);
        if (e.Parts is { } parts)
        {
            return FillComposite(e, parts, args);
        }

        return e.Syntax == MessageSyntax.Named ? FillNamed(e, args) : FillLibslic3r(e, args);
    }

    /// <summary>组合条目中不重复的第 <paramref name="part"/> 个部件（1 起）单独代入的文本（参数同整条消息）；不后接连接串。</summary>
    internal static string FormatPart(string code, int part, params MessageArg[] args)
    {
        MessageEntry e = Checked(code, args);
        if (e.Parts is not { } parts || part < 1 || part > parts.Count || parts[part - 1].Repeat is not null)
        {
            throw new InvalidOperationException("internal error: message " + code + " has no single part " + part + " (S-MSG-001)");
        }

        MessagePart p = parts[part - 1];
        return FillNamed(e with { Template = p.Template, Params = p.Params, Parts = null }, args);
    }

    /// <summary>
    /// 组合条目：部件依次代入、各自后接其连接串；重复的部件对 list 参数的前 <c>Max</c> 项各代入一次。
    /// list 参数及其各项已由 <see cref="Checked"/> 核对。
    /// </summary>
    private static string FillComposite(MessageEntry e, IReadOnlyList<MessagePart> parts, MessageArg[] args)
    {
        var sb = new StringBuilder();
        foreach (MessagePart part in parts)
        {
            MessageEntry pe = e with { Template = part.Template, Params = part.Params, Parts = null };
            if (part.Repeat is null)
            {
                sb.Append(FillNamed(pe, args)).Append(part.Suffix);
                continue;
            }

            IReadOnlyList<MessageArg[]> items = args[IndexOf(args, part.Repeat)].Items!;
            for (int k = 0; k < items.Count && k < part.Max; k++)
            {
                sb.Append(FillNamed(pe, items[k])).Append(part.Suffix);
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// 自有语法：<c>[</c> 连写偶数个为字面方括号；奇数个时第一个开可选段、其余成对为字面。可选段内 <c>]</c> 连写奇数个时
    /// 最后一个闭段、其余成对为字面。可选段中参数全部有值才写出。
    /// </summary>
    private static string FillNamed(MessageEntry e, MessageArg[] args)
    {
        string t = e.Template;
        var sb = new StringBuilder(t.Length + 32);
        int i = 0;
        while (i < t.Length)
        {
            if (t[i] == '[' && Run(t, i) % 2 == 1)
            {
                int close = OddRunEnd(t, i + 1, ']');
                string optional = Fill(e, t[(i + 1)..close], args, out bool complete);
                if (complete)
                {
                    sb.Append(optional);
                }

                i = close + 1;
                continue;
            }

            int next = NextOptional(t, i);
            sb.Append(Fill(e, t[i..next], args, out bool all));
            if (!all)
            {
                throw new InvalidOperationException("internal error: message " + e.Code + " lacks a required parameter (S-MSG-001)");
            }

            i = next;
        }

        return sb.ToString();
    }

    private static int Run(string t, int i)
    {
        int j = i;
        while (j < t.Length && t[j] == t[i])
        {
            j++;
        }

        return j - i;
    }

    /// <summary>从 <paramref name="from"/> 起第一个奇数长 <paramref name="c"/> 连写的最后一个字符位置。</summary>
    private static int OddRunEnd(string t, int from, char c)
    {
        int i = from;
        while (i < t.Length)
        {
            if (t[i] == c)
            {
                int n = Run(t, i);
                if (n % 2 == 1)
                {
                    return i + n - 1;
                }

                i += n;
                continue;
            }

            i++;
        }

        throw new InvalidOperationException("internal error: unclosed optional segment in a message template (S-MSG-001)");
    }

    /// <summary>从 <paramref name="from"/> 起第一个开可选段的 <c>[</c>（奇数长连写的第一个）；没有时为串长。</summary>
    private static int NextOptional(string t, int from)
    {
        int i = from;
        while (i < t.Length)
        {
            if (t[i] == '[')
            {
                int n = Run(t, i);
                if (n % 2 == 1)
                {
                    return i;
                }

                i += n;
                continue;
            }

            i++;
        }

        return t.Length;
    }

    /// <summary>代入一段（不含可选段）：<paramref name="complete"/> 为假表示段中有参数缺值（null）。</summary>
    private static string Fill(MessageEntry e, string t, MessageArg[] args, out bool complete)
    {
        complete = true;
        var sb = new StringBuilder(t.Length + 16);
        int i = 0;
        while (i < t.Length)
        {
            char c = t[i];
            if ((c is '{' or '}' or '[' or ']') && i + 1 < t.Length && t[i + 1] == c)
            {
                sb.Append(c);
                i += 2;
            }
            else if (c == '{')
            {
                int close = t.IndexOf('}', i + 1);
                string name = close < 0 ? string.Empty : t[(i + 1)..close];
                int k = IndexOf(args, name);
                if (k < 0)
                {
                    throw new InvalidOperationException("internal error: message " + e.Code + " template names an undeclared parameter (S-MSG-001)");
                }

                if (args[k].Value is null)
                {
                    complete = false;
                }
                else
                {
                    sb.Append(args[k].Value);
                }

                i = close + 1;
            }
            else
            {
                sb.Append(c);
                i++;
            }
        }

        return sb.ToString();
    }

    private static string FillLibslic3r(MessageEntry e, MessageArg[] args)
    {
        string t = e.Template;
        var sb = new StringBuilder(t.Length + 32);
        int next = 0;
        int i = 0;
        while (i < t.Length)
        {
            char c = t[i];
            if (c != '%' || i + 1 >= t.Length)
            {
                sb.Append(c);
                i++;
                continue;
            }

            if (t[i + 1] == '%')
            {
                sb.Append('%');
                i += 2;
                continue;
            }

            // boost：%N%
            int j = i + 1;
            while (j < t.Length && char.IsAsciiDigit(t[j]))
            {
                j++;
            }

            if (j > i + 1 && j < t.Length && t[j] == '%')
            {
                int n = int.Parse(t.AsSpan(i + 1, j - i - 1), System.Globalization.CultureInfo.InvariantCulture);
                sb.Append(Arg(e, args, n - 1));
                i = j + 1;
                continue;
            }

            // printf：%[flags][width][.prec][length]conv
            j = i + 1;
            while (j < t.Length && "-+ #0123456789.lhzjt".Contains(t[j], StringComparison.Ordinal))
            {
                j++;
            }

            if (j < t.Length && "sdiufFeEgGxXc".Contains(t[j], StringComparison.Ordinal))
            {
                sb.Append(Arg(e, args, next++));
                i = j + 1;
                continue;
            }

            sb.Append(c);
            i++;
        }

        return sb.ToString();
    }

    private static string Arg(MessageEntry e, MessageArg[] args, int k) =>
        k >= 0 && k < args.Length && args[k].Value is not null ? args[k].Value! : throw new InvalidOperationException("internal error: message " + e.Code + " placeholder out of range (S-MSG-001)");

    private static int IndexOf(MessageArg[] args, string name)
    {
        for (int k = 0; k < args.Length; k++)
        {
            if (string.Equals(args[k].Name, name, StringComparison.Ordinal))
            {
                return k;
            }
        }

        return -1;
    }

    private static Dictionary<string, MessageEntry> Build()
    {
        var d = new Dictionary<string, MessageEntry>(StringComparer.Ordinal);
        foreach (MessageEntry e in Entries)
        {
            d.Add(e.Code, e);
        }

        return d;
    }
}
