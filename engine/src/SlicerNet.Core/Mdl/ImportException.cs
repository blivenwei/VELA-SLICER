using System;

namespace SlicerNet.Core.Mdl;

/// <summary>导入错误记录：代码、部件路径（如有）、位置（如有）、英文消息、消息号（null 为 <c>{Code}.detail</c>）。不回显文件内容。</summary>
public sealed record ImportError(string Code, string? PartPath, long? Position, string Message, string? MessageId = null)
{
    /// <summary>消息表条目 <see cref="MessageId"/>，缺省 <c>{Code}.detail</c>：原版加载失败句加每码一句标题，<see cref="Message"/> 作 detail 嵌入句代入。</summary>
    public Messages.MessageText Text => Messages.MessageTable.Text(
        MessageId ?? Code + ".detail",
        ("part", PartPath),
        ("position", Position?.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        ("detail", Message));
}

/// <summary>解析器内部携带错误的私有异常；在导入边界统一转换为 <see cref="ImportError"/>。只在出错时抛一次，不用于内层循环的控制流。</summary>
internal sealed class ImportException : Exception
{
    public ImportException(string code, string message, string? partPath = null, long? position = null, string? messageId = null)
        : base(message)
    {
        Error = new ImportError(code, partPath, position, message, messageId);
    }

    public ImportError Error { get; }
}

public static class MdlCodes
{
    public const string Io = "E-IO";
    public const string FmtUnknown = "E-FMT-UNKNOWN";
    public const string FmtEmpty = "E-FMT-EMPTY";

    /// <summary><see cref="FmtEmpty"/> 用于 OBJ 时的消息号（原版另有一句，Format/OBJ.cpp）。</summary>
    public const string FmtEmptyObjMessage = "E-FMT-EMPTY.obj";

    public const string StlTruncated = "E-STL-TRUNCATED";
    public const string StlSyntax = "E-STL-SYNTAX";
    public const string LimitStlSize = "E-LIMIT-STL-SIZE";
    public const string LimitStlLine = "E-LIMIT-STL-LINE";
    public const string LimitObjLine = "E-LIMIT-OBJ-LINE";
    public const string ObjSyntax = "E-OBJ-SYNTAX";
    public const string ObjFace = "E-OBJ-FACE";

    /// <summary><see cref="ObjFace"/> 多于 4 个顶点的消息号（原版另有一句，Format/OBJ.cpp）。</summary>
    public const string ObjFaceMoreThan4Message = "E-OBJ-FACE.more_than_4";

    public const string ObjIndex = "E-OBJ-INDEX";

    /// <summary>Draco 解码失败（原版 load_drc 返回 false）。</summary>
    public const string DrcDecode = "E-DRC-DECODE";

    public const string DrcNative = "E-DRC-NATIVE";

    /// <summary>nanosvg 解析失败或没有图形（原版 load_svg 返回 false）。</summary>
    public const string SvgParse = "E-SVG-PARSE";

    public const string SvgNative = "E-SVG-NATIVE";
    public const string AmfStruct = "E-AMF-STRUCT";
    public const string AmfIndex = "E-AMF-INDEX";
    public const string AmfUnit = "E-AMF-UNIT";
    public const string ZipPath = "E-ZIP-PATH";
    public const string ZipDup = "E-ZIP-DUP";
    public const string ZipName = "E-ZIP-NAME";
    public const string ZipMethod = "E-ZIP-METHOD";
    public const string ZipEncrypted = "E-ZIP-ENCRYPTED";
    public const string ZipStruct = "E-ZIP-STRUCT";
    public const string ZipCrc = "E-ZIP-CRC";
    public const string LimitEntries = "E-LIMIT-ENTRIES";
    public const string LimitModelSize = "E-LIMIT-MODEL-SIZE";
    public const string LimitEntrySize = "E-LIMIT-ENTRY-SIZE";
    public const string LimitTotalSize = "E-LIMIT-TOTAL-SIZE";
    public const string LimitRatio = "E-LIMIT-RATIO";
    public const string XmlEncoding = "E-XML-ENCODING";
    public const string XmlDtd = "E-XML-DTD";
    public const string XmlMalformed = "E-XML-MALFORMED";
    public const string LimitXmlDepth = "E-LIMIT-XML-DEPTH";
    public const string LimitAttrLen = "E-LIMIT-ATTR-LEN";
    public const string LimitAttrs = "E-LIMIT-ATTRS";
    public const string NumSyntax = "E-NUM-SYNTAX";
    public const string NumNonFinite = "E-NUM-NONFINITE";
    public const string OpcNoStart = "E-OPC-NOSTART";
    public const string OpcRels = "E-OPC-RELS";
    public const string OpcMissing = "E-OPC-MISSING";
    public const string ReqExt = "E-3MF-REQEXT";
    public const string ObjectStructure = "E-3MF-OBJECT";
    public const string Matrix = "E-3MF-MATRIX";
    public const string PPath = "E-3MF-PPATH";
    public const string Ref = "E-3MF-REF";
    public const string Cycle = "E-3MF-CYCLE";
    public const string Index = "E-3MF-INDEX";
    public const string Unit = "E-3MF-UNIT";
    public const string PrjObject = "E-PRJ-OBJECT";
    public const string PrjPart = "E-PRJ-PART";
    public const string PrjPlate = "E-PRJ-PLATE";
    public const string PrjPlateDup = "E-PRJ-PLATE-DUP";
    public const string PrjRange = "E-PRJ-RANGE";
    public const string PrjCustomGcode = "E-PRJ-CUSTOM-GCODE";
    public const string LimitCount = "E-LIMIT-COUNT";
    public const string LimitObjects = "E-LIMIT-OBJECTS";
    public const string LimitItems = "E-LIMIT-ITEMS";
    public const string LimitPlates = "E-LIMIT-PLATES";
    public const string LimitExpandParts = "E-LIMIT-EXPAND-PARTS";
    public const string LimitExpandTriangles = "E-LIMIT-EXPAND-TRIANGLES";
    public const string WarnZipNameUtf8 = "W-ZIP-NAME-UTF8";
    public const string WarnOpcDangling = "W-OPC-DANGLING";
    public const string WarnOpcNoRels = "W-OPC-NORELS";
    public const string Warn3mfDegenerate = "W-3MF-DEGENERATE";

    /// <summary>多色涂色串不能完整解码，该三角形按未涂处理（原版同样丢弃）。</summary>
    public const string Warn3mfPaintMalformed = "W-3MF-PAINT-MALFORMED";
    public const string Warn3mfObjType = "W-3MF-OBJTYPE";
    public const string WarnPrjPartMissing = "W-PRJ-PART-MISSING";
    public const string WarnPrjSubtype = "W-PRJ-SUBTYPE";
    public const string WarnPrjRangeEmpty = "W-PRJ-RANGE-EMPTY";
    public const string WarnPrjRangeSkip = "W-PRJ-RANGE-SKIP";
    public const string WarnFmtExtMismatch = "W-FMT-EXT-MISMATCH";
    public const string WarnStlTrailing = "W-STL-TRAILING";
    public const string WarnStlNormal = "W-STL-NORMAL";
    public const string WarnStlMergeInexact = "W-STL-MERGE-INEXACT";
    public const string WarnStlNoEndsolid = "W-STL-NO-ENDSOLID";
    public const string WarnObjPolygon = "W-OBJ-POLYGON";
    public const string WarnObjIgnored = "W-OBJ-IGNORED";
    public const string WarnAmfIgnored = "W-AMF-IGNORED";
    public const string WarnAmfDangling = "W-AMF-DANGLING";
}
