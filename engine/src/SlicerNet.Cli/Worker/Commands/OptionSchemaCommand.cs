using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Config;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>option-schema</c>：data 为裸数组，每个键一项（<see cref="OptionSchema"/>）。只读。可带 <c>configuration</c>（扁平配置）盖在会话配置上。热床类型的板型表与全量模式的键集取决于会话配置，所以只在文档会话下自处理；会话关时转发。
/// </summary>
internal sealed class OptionSchemaCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability =>
        DocumentSessionHost.Capability("option-schema", CommandHandling.Self, "document session: option definitions from SliceCore");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new OptionSchemaCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!DocumentSessionHost.Enabled)
        {
            return false;
        }

        if (request.Payload.ValueKind != JsonValueKind.Object)
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", "Invalid or incompatible request.");
            return true;
        }

        List<string>? requested = null;
        if (request.Payload.TryGetProperty("keys", out JsonElement k) && k.ValueKind != JsonValueKind.Null)
        {
            requested = [];
            bool ok = k.ValueKind == JsonValueKind.Array;
            if (ok)
            {
                foreach (JsonElement e in k.EnumerateArray())
                {
                    if (e.ValueKind != JsonValueKind.String)
                    {
                        ok = false;
                        break;
                    }

                    requested.Add(e.GetString()!);
                }
            }

            if (!ok)
            {
                DocumentSessionHost.Reply(request, context, "InvalidArgument", "keys must be an array of option names.");
                return true;
            }
        }

        if (DocumentSessionHost.ReplyIfBusy(request, context))
        {
            return true;
        }

        var input = new Dictionary<string, string>(System.StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> kv in DocumentSessionHost.Session.Current.Config.Entries)
        {
            input[kv.Key] = kv.Value;
        }

        // 可选的 configuration（扁平 {键: 原版序列化文本}）盖在会话配置上：整工程（项目权威）的配置不在文档会话里，
        // 应用传入它所显示的配置，热床类型才按该机的板型表列出（D-BED-001）。
        if (request.Payload.TryGetProperty("configuration", out JsonElement given) && given.ValueKind != JsonValueKind.Null)
        {
            if (given.ValueKind != JsonValueKind.Object)
            {
                DocumentSessionHost.Reply(request, context, "InvalidArgument", "configuration must be an object of option values.");
                return true;
            }

            foreach (JsonProperty p in given.EnumerateObject())
            {
                if (p.Value.ValueKind == JsonValueKind.String)
                {
                    input[p.Name] = p.Value.GetString()!;
                }
            }
        }

        if (requested is not null)
        {
            foreach (string key in requested)
            {
                if (!OptionSchema.IsKnown(key))
                {
                    DocumentSessionHost.Reply(request, context, "InvalidArgument", "Unknown option: " + key);
                    return true;
                }
            }
        }

        IReadOnlyList<string> keys = requested ?? OptionSchema.AllKeys(input);
        PresetCommandSupport.RunAndReply(request, context,
            () => DocumentSessionHost.Result(request, SessionOutcome.Success, null, w => OptionSchema.Write(w, keys, input)));
        return true;
    }
}
