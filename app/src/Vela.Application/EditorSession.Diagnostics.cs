using System.Collections.Immutable;
using Vela.Application.Diagnostics;
using Vela.Application.Tco.Safety;
using Vela.Contracts;
namespace Vela.Application;

public sealed partial class EditorSession
{
    /// <summary>User data folder the diagnostic attachments are read from (tests override; default <see cref="DataRoot.Root"/>).</summary>
    public string? DiagnosticsDataDirectory { get; set; }

    /// <summary>Inputs for the "Export diagnostic bundle" action: works with or without a slice (without one: identity, upload verdict
    /// and fallback history only). Always adds the logs / device sessions / time-table index attachments. If the slice part fails, the
    /// bundle is still produced and carries the reason as an attachment.</summary>
    public async Task<KernelResult<TcoDiagnosticInputs>> CollectDiagnosticsAsync(CancellationToken ct = default)
    {
        var attachments = new List<DiagnosticAttachment>();
        string data = DiagnosticsDataDirectory ?? DataRoot.Root;
        try { attachments.AddRange(DiagnosticAttachments.Collect(data)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { attachments.Add(DiagnosticAttachment.Bytes("attachments-error.txt", System.Text.Encoding.UTF8.GetBytes(ex.Message))); }
        if (CurrentSlice is { } current)
            attachments.Add(DiagnosticAttachment.Bytes("slice-producer.txt", System.Text.Encoding.UTF8.GetBytes(
                "job " + current.Preview.JobId + "\n" + (current.Preview.Producer is { } producer
                    ? "producer " + producer.Engine + " " + producer.Version + "+" + producer.Commit
                    : "producer none (libslic3r Worker)") + "\n" + (current.Preview.FileJob is not null ? "binding file-validation\n" : current.Preview.TcoJob is not null ? "binding tco-job\n" : "binding none\n"))));
        if (CurrentSlice is not null)
        {
            var sliced = await CollectTcoDiagnosticsAsync(ct).ConfigureAwait(false);
            if (sliced.IsSuccess) return new(ErrorCode.Success, sliced.Value! with { Attachments = attachments });
            if (sliced.ErrorCode == ErrorCode.Cancelled) return sliced;
            attachments.Add(DiagnosticAttachment.Bytes("slice-collection-error.txt",
                System.Text.Encoding.UTF8.GetBytes(sliced.ErrorCode + ": " + sliced.Message)));
        }
        AppLog.Info("diagnostics", "bundle requested; slice " + (CurrentSlice is null ? "none" : "present") + ", " + attachments.Count + " attachments");
        return new(ErrorCode.Success, new TcoDiagnosticInputs(TcoDiagnosticIdentity, null, ImmutableSortedDictionary<string, string>.Empty,
            ReadOnlyMemory<byte>.Empty, [], "no slice", null, LastUploadVerdict, TcoFallback.History, null, null, null, attachments));
    }
}
