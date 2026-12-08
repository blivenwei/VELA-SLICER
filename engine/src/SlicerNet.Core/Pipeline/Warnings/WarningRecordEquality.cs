using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Pipeline.Warnings;

/// <summary>
/// 两段警告记录逐条相同（续切先用的核对）：次序、警告码、单元键、发出序号、位置、输出层号、详情、名称与消息号、参数逐项比较。
/// </summary>
internal static class WarningRecordEquality
{
    internal static bool Same(IReadOnlyList<WarningRecord> a, IReadOnlyList<WarningRecord> b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        if (a.Count != b.Count)
        {
            return false;
        }

        for (int i = 0; i < a.Count; i++)
        {
            if (!Same(a[i], b[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool Same(WarningRecord a, WarningRecord b)
    {
        if (!string.Equals(a.Code.Code, b.Code.Code, StringComparison.Ordinal) || a.UnitKey != b.UnitKey || a.EmitSequence != b.EmitSequence
            || a.Location != b.Location || a.OutputLayer != b.OutputLayer || !string.Equals(a.Detail, b.Detail, StringComparison.Ordinal)
            || !string.Equals(a.ObjectName, b.ObjectName, StringComparison.Ordinal) || !string.Equals(a.PartName, b.PartName, StringComparison.Ordinal))
        {
            return false;
        }

        if (a.Message is null || b.Message is null)
        {
            return a.Message is null && b.Message is null;
        }

        if (!string.Equals(a.Message.Code, b.Message.Code, StringComparison.Ordinal) || !string.Equals(a.Message.Text, b.Message.Text, StringComparison.Ordinal)
            || a.Message.Params.Count != b.Message.Params.Count)
        {
            return false;
        }

        for (int i = 0; i < a.Message.Params.Count; i++)
        {
            if (a.Message.Params[i] != b.Message.Params[i])
            {
                return false;
            }
        }

        return true;
    }
}
