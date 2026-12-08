using Vela.Application.OnlineModels;
using Vela.Contracts;
using Vela.Localization;

namespace Vela.Desktop.Web;


internal sealed record ModelFileDownload(string Path, Func<IProgress<double>, CancellationToken, Task<KernelResult>> Save, Action Discard);

/// <summary>
/// What the user sees of an online failure: a fixed text with at most the failure's code, e.g. "加载失败（500）";
/// never the server's text, host, address, exception text or URL (those go to the app log).
/// </summary>
internal static class OnlineFailureText
{
    public static string Loading(string? message) => Compose("Loading failed.", "Loading failed ({0}).", message);

    public static string Download(string? message) => Compose("Download failed.", "Download failed ({0}).", message);

    private static string Compose(string plain, string withCode, string? message) => OnlineModelHelpers.ReasonOf(message) switch
    {
        null => LocalText.Get(plain),
        var reason => string.Format(System.Globalization.CultureInfo.CurrentCulture, LocalText.Get(withCode), reason switch
        {
            OnlineModelHelpers.TimeoutReason => LocalText.Get("timed out"),
            OnlineModelHelpers.NetworkReason => LocalText.Get("network"),
            _ => reason,
        }),
    };
}
