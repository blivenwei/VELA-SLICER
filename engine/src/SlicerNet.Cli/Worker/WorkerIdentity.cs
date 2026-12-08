using System;
using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using SlicerNet.Cli.Worker.Commands;
using SlicerNet.Core.Validation.Data;

namespace SlicerNet.Cli.Worker;

/// <summary>
/// 我方身份与能力表。原版对 <c>hello</c> / <c>engine</c> 的应答原样回传，只在其 <c>data</c> 对象末尾加一个
/// <c>sliceCore</c> 成员；原版的字段一个不改（不冒充原版身份）。形状：
/// <code>
/// "sliceCore": {
///   "schema": "slicecore.worker-identity/1",
///   "engine": "SliceCore", "version": "0.4.0", "commit": "&lt;40 位小写十六进制&gt;",
///   "validator": { "validatorVersion": 9, "rulesVersion": "u1-firmware/6" },
///   "upstream": "reference-worker",
///   "defaultHandling": "forwarded",
///   "commands": [ { "command": "slice", "handling": "partial", "note": "…" }, … ]
/// }
/// </code>
/// <c>commit</c> 只在程序集信息版本带完整 40 位提交号时写出。<c>upstream</c> 为回退目标：有原版 Worker 时为
/// <c>reference-worker</c>，独立运行时为 <c>none</c>（此时 <c>defaultHandling</c> 为 <c>unsupported</c>）。
/// <c>commands</c> 按命令名序数排序，未列出的命令按 <c>defaultHandling</c> 处理。<c>handling</c> 取
/// <c>self</c> / <c>partial</c> / <c>forwarded</c> / <c>unsupported</c>。
/// </summary>
internal static class WorkerIdentity
{
    public const string Schema = "slicecore.worker-identity/1";

    private static readonly Lazy<(int Version, string Rules)?> Validator = new(ReadValidator);

    /// <summary>原版应答帧加上 <c>sliceCore</c>。帧解析不出或没有 <c>data</c> 对象时原样返回。</summary>
    public static string Annotate(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Object
                || data.TryGetProperty("sliceCore", out _))
            {
                return line;
            }

            var buffer = new ArrayBufferWriter<byte>(line.Length + 1024);
            using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            {
                w.WriteStartObject();
                foreach (JsonProperty p in root.EnumerateObject())
                {
                    if (p.NameEquals("data"))
                    {
                        w.WriteStartObject("data");
                        foreach (JsonProperty d in data.EnumerateObject())
                        {
                            d.WriteTo(w);
                        }

                        w.WritePropertyName("sliceCore");
                        Write(w);
                        w.WriteEndObject();
                    }
                    else
                    {
                        p.WriteTo(w);
                    }
                }

                w.WriteEndObject();
            }

            return Encoding.UTF8.GetString(buffer.WrittenSpan);
        }
        catch (JsonException)
        {
            return line;
        }
    }

    /// <summary>写 <c>sliceCore</c> 对象；<paramref name="standalone"/> 为没有原版 Worker 时。</summary>
    public static void Write(Utf8JsonWriter w, bool standalone = false)
    {
        string full = SlicerNet.Core.EngineInfo.Version;
        int plus = full.IndexOf('+', StringComparison.Ordinal);
        w.WriteStartObject();
        w.WriteString("schema", Schema);
        w.WriteString("engine", SlicerNet.Core.EngineInfo.Name);
        w.WriteString("version", plus >= 0 ? full[..plus] : full);
        if (plus >= 0 && IsFullCommit(full.AsSpan(plus + 1)))
        {
            w.WriteString("commit", full[(plus + 1)..]);
        }

        if (Validator.Value is { } v)
        {
            w.WriteStartObject("validator");
            w.WriteNumber("validatorVersion", v.Version);
            w.WriteString("rulesVersion", v.Rules);
            w.WriteEndObject();
        }

        w.WriteString("upstream", standalone ? "none" : "reference-worker");
        w.WriteString("defaultHandling", Name(standalone ? WorkerCommandRegistry.StandaloneDefaultHandling : WorkerCommandRegistry.DefaultHandling));
        w.WriteStartArray("commands");
        foreach (WorkerCommandCapability c in WorkerCommandRegistry.All(standalone))
        {
            w.WriteStartObject();
            w.WriteString("command", c.Command);
            w.WriteString("handling", Name(c.Handling));
            w.WriteString("note", c.Note);
            w.WriteEndObject();
        }

        w.WriteEndArray();
        w.WriteEndObject();
    }

    private static string Name(CommandHandling h) => h switch
    {
        CommandHandling.Self => "self",
        CommandHandling.Partial => "partial",
        CommandHandling.Forwarded => "forwarded",
        _ => "unsupported",
    };

    private static (int Version, string Rules)? ReadValidator()
    {
        try
        {
            ValRulesData rules = ValRulesData.LoadEmbedded();
            return (rules.ValidatorVersion, rules.RulesVersion);
        }
        catch (ValRulesFormatException)
        {
            return null;
        }
    }

    private static bool IsFullCommit(ReadOnlySpan<char> s)
    {
        if (s.Length != 40)
        {
            return false;
        }

        foreach (char c in s)
        {
            if (!char.IsAsciiDigit(c) && c is not (>= 'a' and <= 'f'))
            {
                return false;
            }
        }

        return true;
    }
}
