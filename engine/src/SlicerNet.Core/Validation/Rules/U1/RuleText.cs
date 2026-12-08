using System.Globalization;

namespace SlicerNet.Core.Validation.Rules.U1;

/// <summary>消息中的数值文本（mm、°C；不变区域性）。</summary>
internal static class RuleText
{
    public static string Mm(long micros) => new GcodeNumber(micros, NumberTraits.None).ToDecimalString();

    public static string Mm(long? micros) => micros is long v ? Mm(v) : "unknown";

    public static string Num(GcodeNumber n) => n.ToDecimalString();

    public static string Int(long v) => v.ToString(CultureInfo.InvariantCulture);
}
