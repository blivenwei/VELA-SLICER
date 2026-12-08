using System;
using System.IO;
using System.Text.Json;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>读入、追加、打开工程的可选字段 <c>sourceFile</c>：用户文件的真实路径（应用读的是自己复制出的副本），只写进部件的来源记录，引擎不打开它。缺省或 null 为不补来源；给了时须是合法的绝对路径（规范化为完整路径）。</summary>
internal static class SourceFileField
{
    /// <summary>字段不合时的应答文字（{命令} 由调用方给）。</summary>
    public static string Message(string command) => command + " sourceFile must be null or an absolute path.";

    /// <summary>读 <paramref name="value"/>：缺省（<see cref="JsonValueKind.Undefined"/>）或 null 时 <paramref name="sourceFile"/> 为 null；不合时返回 false。</summary>
    public static bool TryRead(JsonElement value, out string? sourceFile)
    {
        sourceFile = null;
        if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return true;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        return TryNormalize(WorkerFrames.TryString(value), out sourceFile);
    }

    /// <summary>已取出的文字：须是合法的绝对路径，规范化为完整路径。</summary>
    public static bool TryNormalize(string? text, out string? sourceFile)
    {
        sourceFile = null;
        if (!ProjectCommandSupport.ValidPath(text) || !Path.IsPathFullyQualified(text!))
        {
            return false;
        }

        try
        {
            sourceFile = Path.GetFullPath(text!);
            return true;
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }
}
