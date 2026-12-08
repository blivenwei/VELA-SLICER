using Vela.Application.Tco;

namespace Vela.Desktop.Tco;

/// <summary>UI text of the TCO section, results card and output windows: English sources under the "TCO" context of
/// supplements/tco.json, so short words (On, New, Advanced) never pick up an unrelated base-catalog translation.</summary>
internal static class TcoText
{
    public const string Context = "TCO";
    public static string Get(string source) => LocalText.Get(source, Context);
    public static string Format(string source, params string[] values) => TcoUiText.Format(Get, source, values);
}
