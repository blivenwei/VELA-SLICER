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

    public CommandSet(IEnumerable<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        foreach (string n in names)
        {
            Add(n);
        }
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
            CommandKind.Extended => extended.Contains(line.CommandName),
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
