using System.Collections.Immutable;
using System.Globalization;

namespace SlicerNet.Core.Session;

/// <summary>
/// 只有一个体积的对象上、这个体积自带的耗材号（D-SES-001 第 9 节；S-WRK-001 9.4.2 G2）。
/// 读入 3MF 时这个号被删掉〔Bambu Studio 2.9.2.62 bbs_3mf.cpp 2699–2701，Lix 同文件 2362–2364；<see cref="DocumentImport.NormalizeExtruders"/>〕，所以带着它的状态写成文件再读回就不是原来的状态：
/// 保存的重开比较拒绝保存，整工程切片（经暂存文件）按对象的号打。切割、布尔零件模式、贴花的增减都会留下这种形态。
/// 负责人 2026-12-23："多色零件切开后保存再打开，颜色保持。"——每次提交、每次写 owned 文件与带涂色切片的暂存模型之前把这个号挪到对象上，
/// 提交出去的状态与这些文件里就没有这种形态；读入照旧只删不挪（外来文件，同原版）。两处共用 <see cref="Applies"/> 与 <see cref="Number"/>。
/// </summary>
public static class SoleVolumeFilament
{
    private const string Key = "extruder";

    /// <summary>对象处于这种形态：只有一个体积（各种类型都算，同原版 <c>mo-&gt;volumes.size() == 1</c>），且它带 <c>extruder</c> 键。</summary>
    internal static bool Applies(DocumentObject o) => o.Volumes.Length == 1 && o.Volumes[0].Config.ContainsKey(Key);

    /// <summary>设置里的耗材号：可带正负号的十进制整数；没有键或读不成整数时为 0（原版取 ConfigOptionInt：读不成整数的值在读入时已经替换或丢弃，这里按缺省 0 计）。</summary>
    internal static int Number(ImmutableSortedDictionary<string, string> config) =>
        config.TryGetValue(Key, out string? text) && int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int n) ? n : 0;

    /// <summary>
    /// 把这种形态的对象规整掉：体积的号是不小于 1 的整数时写到对象上（十进制，盖掉对象原有的号），其余（0、负数、读不成整数）对象不动；体积的键都删掉。
    /// 只动这一个键；不看耗材数（超出耗材数的号照挪：对象上的越界号与体积上的越界号在场景检查里是同一句话）。
    /// 没有对象处于这种形态时原样返回同一引用（提交按引用判断切片输入变没变）；规整过的结果再规整一次无事可做。
    /// </summary>
    public static ImmutableArray<DocumentObject> MoveToObject(ImmutableArray<DocumentObject> objects)
    {
        ImmutableArray<DocumentObject>.Builder? result = null;
        for (int o = 0; o < objects.Length; o++)
        {
            DocumentObject obj = objects[o];
            if (!Applies(obj))
            {
                continue;
            }

            DocumentVolume sole = obj.Volumes[0];
            int number = Number(sole.Config);
            result ??= objects.ToBuilder();
            result[o] = obj with
            {
                Config = number >= 1 ? obj.Config.SetItem(Key, number.ToString(CultureInfo.InvariantCulture)) : obj.Config,
                Volumes = [sole with { Config = sole.Config.Remove(Key) }],
            };
        }

        return result?.ToImmutable() ?? objects;
    }

    internal static DocumentState MoveToObject(DocumentState state)
    {
        ImmutableArray<DocumentObject> objects = MoveToObject(state.Objects);
        return objects == state.Objects ? state : state with { Objects = objects };
    }
}
