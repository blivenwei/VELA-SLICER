using System;
using System.IO;
using System.Xml;

namespace SlicerNet.Core.Mdl.Xml;

/// <summary>
/// 统一的 <see cref="XmlReader"/> 设置：禁止 DTD、无解析器、不展开实体、忽略注释与处理指令、
/// 保留空白（由读取代码区分）、检查字符、每部件一个 <see cref="NameTable"/>。
/// </summary>
public static class XmlReaderFactory
{
    public static XmlReader Create(Stream guarded, long maxCharacters, XmlNameTable nameTable)
    {
        ArgumentNullException.ThrowIfNull(guarded);
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersFromEntities = 0,
            MaxCharactersInDocument = maxCharacters,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            IgnoreWhitespace = false,
            CheckCharacters = true,
            NameTable = nameTable,
            CloseInput = true,
        };
        return XmlReader.Create(guarded, settings);
    }

    /// <summary>
    /// 同 <see cref="Create(Stream, long, XmlNameTable)"/>，另预先绑定前缀 <c>slic3rpe</c>：原版 model_settings 的文字部件写
    /// <c>slic3rpe:shape</c> / <c>slic3rpe:text</c> 而根元素不声明该前缀（原版 expat 不查命名空间）〔Lix bbs_3mf.cpp〕。
    /// </summary>
    public static XmlReader CreateWithSlic3rPrefix(Stream guarded, long maxCharacters, XmlNameTable nameTable)
    {
        ArgumentNullException.ThrowIfNull(guarded);
        return XmlReader.Create(guarded, Slic3rSettings(maxCharacters, nameTable), Slic3rContext(nameTable));
    }

    /// <summary>
    /// 同 <see cref="CreateWithSlic3rPrefix(Stream, long, XmlNameTable)"/>，从已解码的文字读（model_settings 先按声明的编码解成字符串，
    /// 浮雕元素原文从同一字符串截取；浮雕片段的解析也走这里）。
    /// </summary>
    public static XmlReader CreateWithSlic3rPrefix(TextReader text, long maxCharacters, XmlNameTable nameTable, ConformanceLevel conformance = ConformanceLevel.Document)
    {
        ArgumentNullException.ThrowIfNull(text);
        XmlReaderSettings settings = Slic3rSettings(maxCharacters, nameTable);
        settings.ConformanceLevel = conformance;
        return XmlReader.Create(text, settings, Slic3rContext(nameTable));
    }

    private static XmlParserContext Slic3rContext(XmlNameTable nameTable)
    {
        var ns = new XmlNamespaceManager(nameTable);
        ns.AddNamespace("slic3rpe", "http://schemas.slic3r.org/3mf/2017/06");
        return new XmlParserContext(nameTable, ns, null, XmlSpace.None);
    }

    private static XmlReaderSettings Slic3rSettings(long maxCharacters, XmlNameTable nameTable)
    {
        ArgumentNullException.ThrowIfNull(nameTable);
        return new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersFromEntities = 0,
            MaxCharactersInDocument = maxCharacters,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            IgnoreWhitespace = false,
            CheckCharacters = true,
            NameTable = nameTable,
            CloseInput = true,
        };
    }

    /// <summary>
    /// 同 <see cref="Create(Stream, long, XmlNameTable)"/>，但属性值不按 XML 规范化空白（字面换行、制表符照原样读出）：原版以 boost property_tree
    /// （rapidxml，<c>parse_default</c>）读、写的条目，写出时属性里的换行不转义，读回仍是换行〔Lix bbs_3mf.cpp <c>pt::read_xml</c> / <c>write_xml</c>〕。
    /// 不规范化时不查字符范围（rapidxml 同样不查）。
    /// </summary>
    public static XmlReader CreateUnnormalized(Stream guarded, long maxCharacters, XmlNameTable nameTable)
    {
        ArgumentNullException.ThrowIfNull(guarded);
        ArgumentNullException.ThrowIfNull(nameTable);
        var text = new XmlTextReader(guarded, nameTable)
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            Normalization = false,
            WhitespaceHandling = WhitespaceHandling.All,
        };
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersFromEntities = 0,
            MaxCharactersInDocument = maxCharacters,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            IgnoreWhitespace = false,
            CheckCharacters = false,
            NameTable = nameTable,
            CloseInput = true,
        };
        return XmlReader.Create(text, settings);
    }

    /// <summary>把 <see cref="XmlException"/> 映射为 E-XML-MALFORMED（附行列号，不回显内容）。</summary>
    internal static ImportException Malformed(XmlException e, string partPath) =>
        new(MdlCodes.XmlMalformed, $"malformed XML at line {e.LineNumber.ToString(System.Globalization.CultureInfo.InvariantCulture)}, column {e.LinePosition.ToString(System.Globalization.CultureInfo.InvariantCulture)}", partPath);
}
