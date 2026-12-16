using System;
using System.Collections.Generic;
using SlicerNet.Core.Validation.Parsing;

namespace SlicerNet.Core.Validation;

/// <summary>
/// 命令词集合，匹配规则（S-QA-001）：标准命令（字母 + 数字）字母不分大小写、数字按数值比较；扩展命令按 ASCII 大写比较（固件整行大写）。
/// 命令号带前导零的标准命令（<c>G01</c>）固件不执行，不与任何清单项匹配。
/// </summary>
public sealed class CommandSet
{
    private readonly HashSet<long> standard = new();
    private readonly HashSet<string> extended = new(StringComparer.Ordinal);
    private readonly bool firmwareIgnoredWords;

    public CommandSet(IEnumerable<string> names)
        : this(names, false)
    {
    }

    /// <param name="firmwareIgnoredWords">为 true 时，固件只回 Unknown command 的含 <c>=</c> 命令词（<see cref="IsFirmwareIgnoredWord"/>）也算集合成员（不移动清单用）。</param>
    public CommandSet(IEnumerable<string> names, bool firmwareIgnoredWords)
    {
        ArgumentNullException.ThrowIfNull(names);
        this.firmwareIgnoredWords = firmwareIgnoredWords;
        foreach (string n in names)
        {
            Add(n);
        }
    }

    /// <summary>
    /// 固件一定不认的命令词：扩展命令的命令词（到第一个空白为止）含 <c>=</c>，例如模板把参数拆到下一行的 <c>ADAPTIVE=1 ADAPTIVE_MARGIN=0</c>。
    /// U1 固件把行首字母段与其后到下一个字母之前的文本拼成命令词〔u1-klipper 2.0.0 klippy/gcode.py 214–227〕，所得命令词同样含 <c>=</c>；
    /// 固件与出厂宏注册的命令名都是标识符（<c>register_command</c>、<c>gcode_macro</c> 节名），查不到时走 <c>cmd_default</c>，只回一行
    /// Unknown command，不移动、不加热、不换头〔同文件 329–359〕。命令词不含 <c>=</c> 的未知命令可能是用户宏，不在此列（D-VAL-004 第 8 节）。
    /// </summary>
    public static bool IsFirmwareIgnoredWord(GcodeLine line)
    {
        ArgumentNullException.ThrowIfNull(line);
        return line.Kind == CommandKind.Extended && !line.IsMalformed && line.CommandName.Contains('=', StringComparison.Ordinal);
    }

    /// <summary>加入一个命令词（如 <c>G4</c>、<c>SET_VELOCITY_LIMIT</c>）。</summary>
    public void Add(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (TryStandardKey(name, out long key))
        {
            standard.Add(key);
        }
        else
        {
            extended.Add(name.ToUpperInvariant());
        }
    }

    /// <summary>该行的命令词是否在集合中。</summary>
    public bool Contains(GcodeLine line)
    {
        ArgumentNullException.ThrowIfNull(line);
        return line.Kind switch
        {
            CommandKind.Standard => line.Code >= 0 && (line.Traits & LineTraits.CommandLeadingZero) == 0 && standard.Contains(Key(line.Letter, line.Code)),
            CommandKind.Extended => extended.Contains(line.CommandName) || (firmwareIgnoredWords && IsFirmwareIgnoredWord(line)),
            _ => false,
        };
    }

    /// <summary>标准命令是否在集合中。</summary>
    public bool ContainsStandard(char letter, int code) => standard.Contains(Key(char.ToUpperInvariant(letter), code));

    private static long Key(char letter, int code) => ((long)letter << 32) | (uint)code;

    private static bool TryStandardKey(string name, out long key)
    {
        key = 0;
        if (name.Length < 2 || !char.IsAsciiLetter(name[0]))
        {
            return false;
        }

        long code = 0;
        for (int i = 1; i < name.Length; i++)
        {
            if (!char.IsAsciiDigit(name[i]))
            {
                return false;
            }

            code = (code * 10) + (name[i] - '0');
            if (code > int.MaxValue)
            {
                return false;
            }
        }

        key = Key(char.ToUpperInvariant(name[0]), (int)code);
        return true;
    }
}
