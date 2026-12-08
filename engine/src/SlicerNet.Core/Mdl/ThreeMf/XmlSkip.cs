using System.Xml;

namespace SlicerNet.Core.Mdl.ThreeMf;

/// <summary>
/// 跳过当前元素的子树，停在它的结束标记上（空元素则不动），与各读取循环"处理完停在结束标记、由外层 Read 前进"的约定一致。
/// 不用 <see cref="XmlReader.Skip"/>：它会前进到下一个兄弟节点，外层循环再 Read 一次就漏掉该兄弟。
/// </summary>
internal static class XmlSkip
{
    public static void Subtree(XmlReader r)
    {
        if (r.NodeType != XmlNodeType.Element || r.IsEmptyElement)
        {
            return;
        }

        int d = r.Depth;
        while (r.Read() && r.Depth > d)
        {
        }
    }
}
