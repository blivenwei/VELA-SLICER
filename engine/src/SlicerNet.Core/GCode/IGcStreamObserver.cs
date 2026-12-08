using System.Collections.Generic;
using SlicerNet.Core.Model;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.GCode;

/// <summary>写出流的定稿前缀观察者：P8 写出器按"此后不再改写"的前缀分批交出流行，供 P9 第一遍提前消费。
/// 交出的行此后不再改动：改写一律写入文本区的新位置（附属行换新的 <c>byte[]</c> 引用）、不原地改写（P9 汇合时只比行身份）。
/// 观察者只做调度上的提前；它的结果在 P9 汇合时与最终流逐行核对，不同即弃用，产物不变。</summary>
/// <summary>交出的一行的快照：宿主行文本在文本区的位置与长度，附属行的引用（没有为空数组）。</summary>
internal readonly record struct GcLineSnapshot(long TextId, int Length, byte[][] After);

internal interface IGcStreamObserver
{
    /// <summary>写第一层之前调用一次：将写进尾部的配置块各行（与 <see cref="FileFrame.WriteTail"/> 同一渲染，逐字节相同）、初始耗材与生效映射。</summary>
    public void Begin(IReadOnlyList<byte[]> configBlock, FilamentId initialFilament, FilamentMap effectiveMap);

    /// <summary>
    /// 流 <paramref name="stream"/> 中第 <paramref name="from"/> 行起的一批已定稿行（按流序，与此前各批首尾相接）：写出器线程上取的快照（文本位置与长度、附属行），
    /// 观察者在后台按位置读文本区（已交出的位置可在任意线程读，<see cref="GcTextArena"/>）。
    /// </summary>
    public void Lines(int from, GcStream stream, GcLineSnapshot[] batch);

    /// <summary>全部行已交出（写出成功结束）。</summary>
    public void End();

    /// <summary>写出未正常结束（异常、取消）：停止后台消费并等它结束；结果作废。可重复调用。</summary>
    public void Abandon();

    /// <summary>只等后台消费结束（输入须已由 <see cref="End"/> 或 <see cref="Abandon"/> 结束）；不释放、不改变结果。供运行级收尾。</summary>
    public void WaitBackground();
}
