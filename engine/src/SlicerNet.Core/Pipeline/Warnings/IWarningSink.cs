using SlicerNet.Core.Messages;

namespace SlicerNet.Core.Pipeline.Warnings;

/// <summary>
/// 警告接收器。阶段体只经上下文提供的接收器发出警告，不得自建列表或静态集合。
/// 实现写入本单元（或本阶段）槽位的局部列表，单元内发出序号 = 列表下标；
/// <paramref name="code"/> 必须是登记表中的同一实例且其阶段 ID 等于发出阶段，否则该单元按"内部错误"失败（退出码 70）。
/// </summary>
public interface IWarningSink
{
    /// <summary>
    /// 发出一条警告。<paramref name="message"/> 由 <see cref="MessageTable.Text"/> 按消息号代入参数得到，
    /// 消息号须为本码或"本码.变体"；参数只含输入派生数据，数值经 <c>NumberFormatter</c>。
    /// </summary>
    public void Warn(WarningCode code, in WarningLocation location, MessageText message);
}
