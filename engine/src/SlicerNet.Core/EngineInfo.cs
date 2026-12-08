using System.Reflection;

namespace SlicerNet.Core;

/// <summary>引擎自述信息。</summary>
public static class EngineInfo
{
    /// <summary>
    /// 库名（对应原版的 libslic3r），对外名称只改这一处。G-code 生成行的软件名由调用方给出，不给时写本名作占位（S-GC-000）。
    /// </summary>
    public const string Name = "SliceCore";

    /// <summary>引擎版本，来自程序集信息版本（可带提交号后缀）；取不到时返回 "0.0.0"，不抛异常。</summary>
    public static string Version { get; } = ReadVersion();

    private static string ReadVersion()
    {
        AssemblyInformationalVersionAttribute? attribute =
            typeof(EngineInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
        return string.IsNullOrEmpty(attribute?.InformationalVersion) ? "0.0.0" : attribute.InformationalVersion;
    }
}
