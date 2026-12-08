using SlicerNet.Core.Config;
using SlicerNet.Core.Pipeline;

namespace SlicerNet.Core.GCode;

/// <summary>换头回抽生效值的共用查表：写出器（<see
/// cref="WriterSettingsBuilder"/>）、切片前无塔判定（<c>ToolChangeSupportRules</c>）、校验器（X-RETRACT.1/2）同一取法，边界情形一律按写出器的结果。</summary>
internal static class ToolchangeRetract
{
    public static long Effective(ConfigView view, int f) => WriterSettingsBuilder.RetractLengthToolchangeNm(view, f);

    public static long? TryEffective(ConfigView view, int f)
    {
        try
        {
            return Effective(view, f);
        }
        catch (PipelineFailureException)
        {
            return null;
        }
        catch (ConfigAccessException)
        {
            return null;
        }
    }
}
