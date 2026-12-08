using System;
using System.Globalization;
using System.IO;
using SlicerNet.Core.Serialization;

namespace SlicerNet.Core.Pipeline.Output;

/// <summary><c>build_info.json</c> 写出，格式 1（<see cref="CanonicalJsonWriter"/>）。</summary>
public static class BuildInfoWriter
{
    /// <summary>格式版本。</summary>
    public const int Format = 1;

    /// <summary>写出 <paramref name="info"/> 的规范字节（含结尾 LF）。值不合法时抛出 <see cref="ArgumentException"/>。</summary>
    public static void Write(Stream destination, BuildInfo info)
    {
        ArgumentNullException.ThrowIfNull(destination);
        CanonicalJsonWriter.Write(destination, ToJson(info));
    }

    /// <summary>构建 <paramref name="info"/> 的 JSON 值树。</summary>
    public static CanonicalJsonObject ToJson(BuildInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        if (info.Build is not ("aot" or "jit"))
        {
            throw new ArgumentException("build must be \"aot\" or \"jit\"", nameof(info));
        }

        if (info.GeneratedUtc.Kind != DateTimeKind.Utc)
        {
            throw new ArgumentException("generated time must be UTC", nameof(info));
        }

        if (info.Threads < 1)
        {
            throw new ArgumentException("threads must be at least 1", nameof(info));
        }

        var json = new CanonicalJsonObject()
            .Add("build", info.Build)
            .Add("commit", info.Commit)
            .Add("format", Format)
            .Add("generated_utc", info.GeneratedUtc.ToString("yyyy'-'MM'-'dd'T'HH':'mm':'ss'Z'", CultureInfo.InvariantCulture));
        if (info.InterimAssembly)
        {
            json.Add("interim_assembly", true);
        }

        return json
            .Add("platform", info.Platform)
            .Add("product", info.Product)
            .Add("runtime", info.Runtime.Trim())
            .Add("threads", info.Threads)
            .Add("version", info.Version);
    }
}
