using System;

namespace SlicerNet.Core.Mdl.ThreeMf.Write;

/// <summary>
/// 写出 3MF 的生成程序身份，由调用方给出，库内不写死任何产品名。根模型写 <c>Application</c>（<c>名字-版本</c>）与 <c>OrcaSlicer</c>（<see cref="OrcaFormatVersion"/>）两个标签〔Lix bbs_3mf.cpp〕。
/// 原版读入时 Application 以 <c>Snapmaker_Orca-</c> / <c>BambuStudio-</c> 开头，或 OrcaSlicer 标签能解析为版本号，才按本家工程读，所以 <see cref="OrcaFormatVersion"/> 必填。
/// </summary>
public sealed record GeneratorIdentity
{
    public GeneratorIdentity(string applicationName, string applicationVersion, string orcaFormatVersion)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationName);
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationVersion);
        ArgumentException.ThrowIfNullOrWhiteSpace(orcaFormatVersion);
        ApplicationName = applicationName;
        ApplicationVersion = applicationVersion;
        OrcaFormatVersion = orcaFormatVersion;
    }

    public string ApplicationName { get; }

    public string ApplicationVersion { get; }

    public string OrcaFormatVersion { get; }

    /// <summary>Application 标签的值。</summary>
    public string ApplicationTag => ApplicationName + "-" + ApplicationVersion;
}

public sealed class ThreeMfWriteException : Exception
{
    public ThreeMfWriteException(string message)
        : base(message)
    {
    }

    public ThreeMfWriteException(string message, Exception inner)
        : base(message, inner)
    {
    }

    /// <summary>应用 <c>WorkerErrorCode</c> 的名字。</summary>
    public static string ErrorCode => "IoError";
}
