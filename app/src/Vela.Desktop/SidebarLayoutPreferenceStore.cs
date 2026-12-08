using System.Text.Json;
using System.Text.Json.Nodes;
using Vela.Contracts;
using Vela.Localization;
namespace Vela.Desktop;

/// <summary>Uses the same strict JSON and same-directory atomic publication as the other preferences.</summary>
internal sealed class SidebarLayoutPreferenceStore(string path)
{
    private readonly PreferencesTransactionStore transactions = new(path);
    internal KernelResult<IReadOnlyList<string>> Load()
    {
        var read = transactions.Read();
        if (!read.IsSuccess || read.Value is null) return new(read.ErrorCode, null, read.Message);
        if (!read.Value.Document.TryGetProperty("order", out var order)) return new(ErrorCode.Success, Array.Empty<string>());
        if (order.ValueKind != JsonValueKind.Array || order.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String))
            return new(ErrorCode.ConfigurationInvalid, null, "Sidebar layout order must be an array of section keys.");
        return new(ErrorCode.Success, order.EnumerateArray().Select(x => x.GetString()!).ToArray());
    }
    internal KernelResult Save(IReadOnlyList<string> order)
    {
        var saved = transactions.Update(root =>
        {
            root["order"] = new JsonArray(order.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
            return new(ErrorCode.Success);
        });
        return new(saved.ErrorCode, saved.Message);
    }

    internal KernelResult<double> LoadWidth()
    {
        var read = transactions.Read();
        if (!read.IsSuccess || read.Value is null) return new(read.ErrorCode, MainWindow.DefaultSidebarWidth, read.Message);
        if (!read.Value.Document.TryGetProperty("widthDip", out var width)) return new(ErrorCode.Success, MainWindow.DefaultSidebarWidth);
        if (width.ValueKind != JsonValueKind.Number || !width.TryGetDouble(out var value) || !double.IsFinite(value)
            || value < MainWindow.MinimumSidebarWidth || value > MainWindow.MaximumSidebarWidth)
            return new(ErrorCode.ConfigurationInvalid, MainWindow.DefaultSidebarWidth, "Sidebar width must be between 320 and 640 DIPs.");
        return new(ErrorCode.Success, value);
    }

    internal KernelResult SaveWidth(double width)
    {
        if (!double.IsFinite(width) || width < MainWindow.MinimumSidebarWidth || width > MainWindow.MaximumSidebarWidth)
            return new(ErrorCode.InvalidArgument, "Sidebar width must be between 320 and 640 DIPs.");
        var saved = transactions.Update(root =>
        {
            root["widthDip"] = width;
            return new(ErrorCode.Success);
        });
        return new(saved.ErrorCode, saved.Message);
    }
}
