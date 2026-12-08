using System;
using System.Collections.Generic;
using System.Globalization;

namespace SlicerNet.Cli;

internal sealed record OptionSpec(string Name, bool TakesValue, bool Repeatable = false);

/// <summary>解析结果：子命令、位置参数、按出现顺序的（选项名，值）列表。</summary>
internal sealed class ParsedArgs
{
    public ParsedArgs(string? command, IReadOnlyList<string> positionals, IReadOnlyList<KeyValuePair<string, string?>> options)
    {
        Command = command;
        Positionals = positionals;
        Options = options;
    }

    public string? Command { get; }

    public IReadOnlyList<string> Positionals { get; }

    /// <summary>按命令行出现顺序；不带值的选项其值为 null。</summary>
    public IReadOnlyList<KeyValuePair<string, string?>> Options { get; }

    public bool Has(string name)
    {
        foreach (KeyValuePair<string, string?> o in Options)
        {
            if (string.Equals(o.Key, name, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>非重复选项的值；未出现时为 null。</summary>
    public string? Value(string name)
    {
        foreach (KeyValuePair<string, string?> o in Options)
        {
            if (string.Equals(o.Key, name, StringComparison.Ordinal))
            {
                return o.Value;
            }
        }

        return null;
    }

    /// <summary>可重复选项的全部值，按出现顺序。</summary>
    public IReadOnlyList<string> Values(string name)
    {
        var list = new List<string>();
        foreach (KeyValuePair<string, string?> o in Options)
        {
            if (string.Equals(o.Key, name, StringComparison.Ordinal))
            {
                list.Add(o.Value!);
            }
        }

        return list;
    }
}

/// <summary>通用长选项解析器：<c>--key value</c> / <c>--key=value</c> / <c>--flag</c>；<c>=</c> 右侧全部为值（可含 <c>=</c>，可为空串）；单个 <c>-</c> 开头为用法错误；
/// 位置参数与选项可交错，第一个位置参数是子命令。选项是否带值按"全部子命令选项表的并集"判断（同名选项带值属性必须一致），子命令确定后再检查归属与重复。</summary>
internal static class OptionParser
{
    /// <summary>任何位置都可以出现的全局开关。</summary>
    public static readonly IReadOnlyList<OptionSpec> Global = [new("--help", false), new("--version", false)];

    public static bool TryParse(
        IReadOnlyList<string> args,
        IReadOnlyDictionary<string, IReadOnlyList<OptionSpec>> commandSpecs,
        out ParsedArgs result,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(commandSpecs);
        result = new ParsedArgs(null, [], []);
        error = null;

        string? command = null;
        var positionals = new List<string>();
        var options = new List<KeyValuePair<string, string?>>();

        for (int i = 0; i < args.Count; i++)
        {
            string arg = args[i];
            if (!arg.StartsWith('-') || arg == "-")
            {
                if (command is null)
                {
                    command = arg;
                }
                else
                {
                    positionals.Add(arg);
                }

                continue;
            }

            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                error = Fmt($"Short options are not supported: '{arg}'.");
                return false;
            }

            string name = arg;
            string? value = null;
            int eq = arg.IndexOf('=', StringComparison.Ordinal);
            if (eq >= 0)
            {
                name = arg[..eq];
                value = arg[(eq + 1)..];
            }

            OptionSpec? spec = FindAny(name, commandSpecs);
            if (spec is null)
            {
                error = Fmt($"Unknown option '{name}'.");
                return false;
            }

            if (spec.TakesValue)
            {
                if (value is null)
                {
                    if (i + 1 >= args.Count)
                    {
                        error = Fmt($"Option '{name}' requires a value.");
                        return false;
                    }

                    value = args[++i];
                }
            }
            else if (value is not null)
            {
                error = Fmt($"Option '{name}' does not take a value.");
                return false;
            }

            options.Add(new KeyValuePair<string, string?>(name, value));
        }

        // 子命令确定后：选项归属与重复检查。
        IReadOnlyList<OptionSpec>? allowed = null;
        if (command is not null && !commandSpecs.TryGetValue(command, out allowed))
        {
            allowed = null; // 未知子命令由调用方报告。
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string?> o in options)
        {
            OptionSpec? spec = Find(o.Key, Global);
            if (spec is null && allowed is not null)
            {
                spec = Find(o.Key, allowed);
            }

            if (spec is null && command is not null && allowed is not null)
            {
                error = Fmt($"Option '{o.Key}' is not valid for '{command}'.");
                return false;
            }

            if (spec is { Repeatable: false } && !seen.Add(o.Key))
            {
                error = Fmt($"Option '{o.Key}' may be given only once.");
                return false;
            }
        }

        result = new ParsedArgs(command, positionals, options);
        return true;
    }

    private static OptionSpec? FindAny(string name, IReadOnlyDictionary<string, IReadOnlyList<OptionSpec>> commandSpecs)
    {
        OptionSpec? spec = Find(name, Global);
        if (spec is not null)
        {
            return spec;
        }

        foreach (KeyValuePair<string, IReadOnlyList<OptionSpec>> kv in commandSpecs)
        {
            spec = Find(name, kv.Value);
            if (spec is not null)
            {
                return spec;
            }
        }

        return null;
    }

    private static OptionSpec? Find(string name, IReadOnlyList<OptionSpec> specs)
    {
        foreach (OptionSpec s in specs)
        {
            if (string.Equals(s.Name, name, StringComparison.Ordinal))
            {
                return s;
            }
        }

        return null;
    }

    private static string Fmt(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
}
