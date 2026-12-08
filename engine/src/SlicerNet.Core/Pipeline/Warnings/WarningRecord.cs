using SlicerNet.Core.Messages;

namespace SlicerNet.Core.Pipeline.Warnings;

/// <summary>
/// 一条警告记录。由接收器在槽位中生成，收尾时补入层号与名称后参与聚合。
/// </summary>
/// <param name="Code">登记表中的警告码实例。</param>
/// <param name="UnitKey">工作单元键（排序第二键；阶段级发出时为 <c>stageId &lt;&lt; 40 | 0</c>）。</param>
/// <param name="EmitSequence">单元内发出序号（排序第三键）。</param>
/// <param name="Location">位置（物体、零件、实例、输出行号）。</param>
/// <param name="OutputLayer">输出层号（从 0 起）；单元位于被删除的尾部空层或不适用时为 null。</param>
/// <param name="Detail">确定性的详情文本。</param>
/// <param name="ObjectName">物体名原文（收尾时由 <see cref="WarningLocation.ObjectIndex"/> 解析；null 时省略 <c>object</c> 字段）。</param>
/// <param name="PartName">零件名原文（收尾时由 <see cref="WarningLocation.PartIndex"/> 解析；null 时省略 <c>part</c> 字段）。</param>
/// <param name="Message">消息号与参数；<see cref="Detail"/> 即其英文文本。</param>
public sealed record WarningRecord(
    WarningCode Code,
    long UnitKey,
    int EmitSequence,
    WarningLocation Location,
    int? OutputLayer,
    string Detail,
    string? ObjectName = null,
    string? PartName = null,
    MessageText? Message = null)
{
    /// <summary>消息号（warnings.json 的 <c>message_id</c>）：本码或"本码.变体"。</summary>
    public string MessageId => Message?.Code ?? Code.Code;

    /// <summary>按消息号检查后建记录：消息号须为 <paramref name="code"/> 或其变体。</summary>
    public static WarningRecord Of(WarningCode code, long unitKey, int emitSequence, WarningLocation location, int? outputLayer, MessageText message)
    {
        System.ArgumentNullException.ThrowIfNull(code);
        System.ArgumentNullException.ThrowIfNull(message);
        if (!BelongsTo(message.Code, code.Code))
        {
            throw new PipelineFailureException(Geo.GeoErrorCategory.Internal, Messages.MessageTable.Text("E-WARN-UNREGISTERED.message", ("message", message.Code), ("code", code.Code)));
        }

        return new WarningRecord(code, unitKey, emitSequence, location, outputLayer, message.Text, null, null, message);
    }

    /// <summary>消息号 <paramref name="messageId"/> 是否属于码 <paramref name="code"/>（相同，或为"码.变体"）。</summary>
    public static bool BelongsTo(string messageId, string code) =>
        messageId.Length == code.Length ? string.Equals(messageId, code, System.StringComparison.Ordinal)
        : messageId.Length > code.Length + 1 && messageId[code.Length] == '.' && messageId.StartsWith(code, System.StringComparison.Ordinal);
}
