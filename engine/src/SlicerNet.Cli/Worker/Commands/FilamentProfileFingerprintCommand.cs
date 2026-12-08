using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Messages;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>filament-profile-fingerprint</c>：各耗材有效设置的指纹（Core <c>tco_filament_profile_sha256</c> / <c>tco_filament_profile_canonical</c>）。
/// 原版没有这条 Worker 命令（RC2 在切片内部取指纹），本库把同一求值做成只读命令。配置：文档会话开时为会话配置，独立运行且会话关时为原版全部缺省；
/// 可选 <c>configuration</c> 只叠在副本上（同 <c>wipe-tower-estimate</c>）。不改状态、不释放作业。
/// </summary>
internal sealed class FilamentProfileFingerprintCommand : IWorkerCommand
{
    private const string Command = "filament-profile-fingerprint";

    private const string Note = "U1-TCO filament settings fingerprint (tco.filament_settings/1) of the session config (read-only)";

    public WorkerCommandCapability Capability =>
        new(Command, DocumentSessionHost.Enabled ? CommandHandling.Self : CommandHandling.Forwarded,
            DocumentSessionHost.Enabled ? Note : "forwarded (document session off)", (CommandHandling.Self, Note));

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new FilamentProfileFingerprintCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!DocumentSessionHost.Enabled && !context.Standalone)
        {
            return false;
        }

        if (DocumentSessionHost.Enabled && DocumentSessionHost.ReplyIfBusy(request, context))
        {
            return true;
        }

        JsonElement payload = request.Payload;
        JsonElement? configuration = null;
        long? filament = null;
        bool canonical = false;
        if (payload.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty p in payload.EnumerateObject())
            {
                bool ok;
                switch (p.Name)
                {
                    case "filament":
                        ok = p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt64(out long f) && f >= 0;
                        if (ok)
                        {
                            filament = p.Value.GetInt64();
                        }

                        break;
                    case "configuration":
                        ok = p.Value.ValueKind == JsonValueKind.Object;
                        configuration = p.Value;
                        break;
                    case "canonical":
                        ok = p.Value.ValueKind is JsonValueKind.True or JsonValueKind.False;
                        canonical = p.Value.ValueKind == JsonValueKind.True;
                        break;
                    default:
                        ok = false;
                        break;
                }

                if (!ok)
                {
                    Fail(request, context, MessageTable.Text("E-TCO-FILAMENT-FIELDS"));
                    return true;
                }
            }
        }
        else if (payload.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
        {
            Fail(request, context, MessageTable.Text("E-TCO-FILAMENT-FIELDS"));
            return true;
        }

        SessionConfig cfg = DocumentSessionHost.Enabled ? DocumentSessionHost.Session.Current.Config : SessionConfig.Defaults;
        if (configuration is JsonElement c)
        {
            ConfigPatchResult r = WipeTowerEstimate.Overlay(cfg, c);
            if (r.Config is null)
            {
                DocumentSessionHost.Reply(request, context, r.ErrorCode, r.Message);
                return true;
            }

            cfg = r.Config;
        }

        var rows = new List<(int Filament, string Sha, string Canonical)>();
        try
        {
            int count = FilamentSettingsFingerprint.FilamentCount(cfg);
            if (filament is long one)
            {
                if (one >= count)
                {
                    Fail(request, context, MessageTable.Text("E-TCO-FILAMENT-INDEX", ("index", one.ToString(System.Globalization.CultureInfo.InvariantCulture))));
                    return true;
                }

                int index = (int)one;
                string text = FilamentSettingsFingerprint.Canonical(cfg, index);
                rows.Add((index, FilamentSettingsFingerprint.Sha256(text), text));
            }
            else
            {
                for (int i = 0; i < count; i++)
                {
                    string text = FilamentSettingsFingerprint.Canonical(cfg, i);
                    rows.Add((i, FilamentSettingsFingerprint.Sha256(text), text));
                }
            }
        }
        catch (FilamentSettingsException ex)
        {
            var args = new MessageArg[ex.Args.Count];
            for (int i = 0; i < args.Length; i++)
            {
                args[i] = new MessageArg(ex.Args[i].Name, ex.Args[i].Value);
            }

            Fail(request, context, MessageTable.Text(ex.Code, args));
            return true;
        }

        DocumentSessionHost.Reply(request, context, SessionOutcome.Success, null, w =>
        {
            w.WriteStartObject();
            w.WriteString("canon", FilamentSettingsFingerprint.Canon);
            w.WriteStartArray("filaments");
            foreach ((int f, string sha, string text) in rows)
            {
                w.WriteStartObject();
                w.WriteNumber("filament", f);
                w.WriteString("sha256", sha);
                if (canonical)
                {
                    w.WriteString("canonical", text);
                }

                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteEndObject();
        });
        return true;
    }

    /// <summary>错误应答：原版 TCO_E_ARG → InvalidArgument，消息为英文文本。</summary>
    private static void Fail(WorkerRequest request, WorkerCommandContext context, MessageText text) =>
        DocumentSessionHost.Reply(request, context, "InvalidArgument", text.Text);
}
