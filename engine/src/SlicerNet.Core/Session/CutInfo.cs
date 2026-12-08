using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Xml;
using System.Xml.Linq;
using SlicerNet.Core.Mdl.ThreeMf.Write;

namespace SlicerNet.Core.Session;

/// <summary>对象切割关联的状态。</summary>
public enum CutState
{
    /// <summary>照源包 <c>cut_information.xml</c> 里本对象（按 <see cref="DocumentObject.SourceObject"/>）的段。</summary>
    FromSource = 0,

    /// <summary>已解除切割关联（右键菜单 Invalidate cut info）：不算切割对象，写出时不写切割段。</summary>
    Invalidated = 1,

    /// <summary>仍是切割对象，但连接件标记已丢（单位换算重建零件，同原版）：写出时切割段去掉 <c>connectors</c>。</summary>
    ConnectorsDropped = 2,
}

/// <summary>切割号三元组（原版 <c>CutObjectBase</c>：编号、校验和、连接件数）。"同一次切割"是三者都相等。</summary>
public readonly record struct CutId(ulong Id, ulong CheckSum, ulong ConnectorsCount);

/// <summary>
/// 切割关联的判断（原版 <c>ModelObject::is_cut()</c>）：对象的 <see cref="DocumentObject.CutState"/> 不是 <see cref="CutState.Invalidated"/>，
/// 且源 3MF 的 <c>Metadata/cut_information.xml</c> 有本对象的段、段内切割号的编号有效（不为 0：Bambu 等写出的工程每个对象都带编号为 0 的段）。
/// 段的读法照原版读入器：<c>id</c> 重复的取第一段。本库的切割不建切割记录（原版无连接件的切割也不建），所以切割对象只来自打开的 Orca 工程。
/// </summary>
public static class CutInfo
{
    internal const string Entry = "Metadata/cut_information.xml";

    internal const string UnreadableMessage = "The source 3MF changed or cannot be read.";

    // 每个源 3MF 的切割段表（摘要用，按源记录缓存：摘要每次都要问，不能每次重读整个包）。读不出时为空表（同此前的做法）。
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<DocumentSource, IReadOnlyDictionary<int, CutId>> Cache = new();

    private static readonly IReadOnlyDictionary<int, CutId> None = new Dictionary<int, CutId>();

    /// <summary>
    /// 对象的切割号；不是切割对象为 null。每次重读源包（核对源包未变）：源包读不出或已变时 <paramref name="unreadable"/> 为真、结果为 null
    /// （切割与几何工具的前提据此回 <c>IoError</c>）。
    /// </summary>
    public static CutId? Of(DocumentState state, DocumentObject obj, out bool unreadable)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(obj);
        unreadable = false;
        if (obj.CutState == CutState.Invalidated || obj.SourceObject <= 0 || state.Source is null)
        {
            return null;
        }

        IReadOnlyDictionary<int, CutId>? table = Table(state, out unreadable);
        return table is not null && table.TryGetValue(obj.SourceObject, out CutId id) ? id : null;
    }

    /// <summary>摘要用（对象摘要的 <c>cut</c>）：同 <see cref="Of"/>，但源包的段表按源记录缓存，读不出时当作没有切割段。</summary>
    public static bool IsCut(DocumentState state, DocumentObject obj)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(obj);
        if (obj.CutState == CutState.Invalidated || obj.SourceObject <= 0 || state.Source is not { } src)
        {
            return false;
        }

        IReadOnlyDictionary<int, CutId> table = Cache.GetValue(src, static key =>
        {
            try
            {
                return SourcePackage.Open(key).TryRead(Entry, out byte[] b) ? Parse(b) : None;
            }
            catch (Exception e) when (e is ThreeMfWriteException or IOException or UnauthorizedAccessException)
            {
                return None;
            }
        });
        return table.ContainsKey(obj.SourceObject);
    }

    /// <summary>重读源包的切割段表（源对象序号 → 切割号）；没有源包或没有条目为空表；读不出或已变时 <paramref name="unreadable"/> 为真、结果为 null。</summary>
    internal static IReadOnlyDictionary<int, CutId>? Table(DocumentState state, out bool unreadable)
    {
        unreadable = false;
        if (state.Source is not { } src)
        {
            return None;
        }

        try
        {
            return SourcePackage.Open(src).TryRead(Entry, out byte[] bytes) ? Parse(bytes) : None;
        }
        catch (Exception e) when (e is ThreeMfWriteException or IOException or UnauthorizedAccessException)
        {
            unreadable = true;
            return null;
        }
    }

    /// <summary>
    /// 解析 <c>cut_information.xml</c>：根元素的每个子元素一段，<c>id</c> ≤ 0 的段跳过、重复的取第一段（原版同，继续读）；
    /// <c>cut_id</c> 三个属性读不出为 0；编号为 0 的段不进表（不是切割对象）。读不成 XML 时为空表。
    /// </summary>
    internal static IReadOnlyDictionary<int, CutId> Parse(byte[] bytes)
    {
        XDocument doc;
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            using XmlReader r = Mdl.Xml.XmlReaderFactory.Create(stream, ProjectArtefactParts.MaxXmlChars, new NameTable());
            doc = XDocument.Load(r);
        }
        catch (XmlException)
        {
            return None;
        }

        var table = new Dictionary<int, CutId>();
        var seen = new HashSet<int>();
        foreach (XElement o in doc.Root?.Elements() ?? [])
        {
            int id = ProjectArtefactParts.PtreeInt(o.Attribute("id")?.Value);
            if (id <= 0 || !seen.Add(id))
            {
                continue;
            }

            XElement? cut = o.Element("cut_id");
            var cutId = new CutId(Number(cut?.Attribute("id")?.Value), Number(cut?.Attribute("check_sum")?.Value), Number(cut?.Attribute("connectors_cnt")?.Value));
            if (cutId.Id != 0)
            {
                table[id] = cutId; // 编号为 0 的不是切割对象（ObjectID::valid）
            }
        }

        return table;

        static ulong Number(string? text) =>
            ulong.TryParse(text.AsSpan().Trim(" \t\n\v\f\r"), NumberStyles.None, CultureInfo.InvariantCulture, out ulong v) ? v : 0;
    }
}
