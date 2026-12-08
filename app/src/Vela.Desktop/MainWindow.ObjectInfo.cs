using Vela.Application;
using Vela.Desktop.Notifications;
namespace Vela.Desktop;

// The object info card, refreshed on a selection change and after a committed scale.
public sealed partial class MainWindow
{
    internal const string ObjectInfoTextContext = "objectinfo";

    internal static string ObjectInfoText(string source)
    {
        var bambu = LocalText.Get(source, ObjectInfoTextContext);
        return !ReferenceEquals(bambu, source) && bambu != source ? bambu : LocalText.Get(source);
    }

    internal static string ObjectInfoCardText(ObjectInfoData data)
    {
        static string F(string source, params object[] args)
        {
            var text = ObjectInfoText(source);
            for (var i = 0; i < args.Length; i++) text = text.Replace("%" + (i + 1) + "%", Convert.ToString(args[i], System.Globalization.CultureInfo.InvariantCulture));
            return text;
        }
        static string N(double v) => ObjectInfo.Number(v);
        switch (data.Kind)
        {
            case ObjectInfoKind.Tower:
                return ObjectInfoText("Prime Tower:") + "\n" + ObjectInfoText("A cube printed during a filament change to purge old color and ensure smooth color transition.");
            case ObjectInfoKind.Parts: return F("Number of currently selected parts: %1%\n", data.Count);
            case ObjectInfoKind.Objects: return F("Number of currently selected objects: %1%\n", data.Count);
        }
        var text = data.Kind == ObjectInfoKind.Part ? F("Part name: %1%\n", data.Name) : F("Object name: %1%\n", data.Name);
        text += F("Size: %1% x %2% x %3% mm\n", N(data.Size.X), N(data.Size.Y), N(data.Size.Z));
        text += F("Volume: %1% mm³\n", N(data.Volume));
        text += F("Triangles: %1%\n", data.Triangles);
        if (data.Issues is not { } issues) return text;   // not counted yet: the card shows without them meanwhile
        string D(string singular, string plural, int n) => ObjectInfoText(n == 1 ? singular : plural).Replace("%1$d", n.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var info = issues.HasInfo ? D("Info: %1$d open edge", "Info: %1$d open edges", issues.OpenEdges) : "";
        var errors = issues.NonManifoldEdges > 0 ? D("Error: %1$d non-manifold edge", "Error: %1$d non-manifold edges", issues.NonManifoldEdges) : "";
        if (issues.ReversedFaces) errors += (errors.Length > 0 ? "\n" : "") + ObjectInfoText("Error: reversed faces detected, which may affect rendering");
        if (errors.Length > 0) info += (info.Length > 0 ? "\n" : "") + errors;
        return text + info;
    }

    private long objectInfoRequest;
    internal Task? ObjectInfoIssuesOperation { get; private set; }

    /// <summary>Counts the meshes' statistics on a worker thread (cached per mesh), then shows the card again if it still is the
    /// one asked for (no newer selection, scale or scene since).</summary>
    private async Task CountObjectInfoIssuesAsync(IReadOnlyList<Vela.Contracts.RenderMesh> meshes, long request)
    {
        try { await Task.Run(() => ObjectInfo.Issues(meshes)); }
        catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentException or InvalidOperationException)
        { Vela.Application.Diagnostics.AppLog.Warning("object-info", "mesh statistics: " + ex.Message); return; }
        if (closing || request != objectInfoRequest) return;
        ShowObjectInfo();
    }

    internal void ShowObjectInfoAfterHistory() => ShowObjectInfo();

    internal ObjectInfoData? ShownObjectInfo { get; private set; }

    internal void ShowObjectInfo()
    {
        if (closing) return;
        ObjectInfoData? data = null;
        try
        {
            // the mesh statistics from the cache only: a first count runs off the UI thread (owner rule: no long work on it)
            if (ShownSceneJson is { } scene) data = ObjectInfo.Of(scene, ShownMeshes, editor.Selection, viewport.WipeTowerSelected && viewport.WipeTower is not null, issues: false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or KeyNotFoundException or IndexOutOfRangeException) { data = null; }
        ShownObjectInfo = data;
        var request = ++objectInfoRequest;
        if (data is null) { Notifications.CloseKind(NotificationKind.ObjectInfo); return; }
        if (data.Issues is null && data.IssueMeshes is { } issueMeshes) ObjectInfoIssuesOperation = CountObjectInfoIssuesAsync(issueMeshes, request);
        var warn = data.Issues is { HasAny: true };
        string hyper = ""; Func<bool>? action = null;
        if (data.Kind == ObjectInfoKind.Tower)
        {
            hyper = ObjectInfoText("Wiki for details");
            action = () =>
            {
                var region = LocalText.Current.Language.StartsWith("zh", StringComparison.Ordinal) ? "zh" : "en";
                _ = Launcher.LaunchUriAsync(new Uri("https://wiki.bambulab.com/" + region + "/software/bambu-studio/parameter/prime-tower"));
                return false;
            };
        }
        else if (warn)
        {
            hyper = ObjectInfoText(" (Repair)").Trim();
            action = () => { _ = RunContextCommand(ContextMenus.ContextMenuTables.FixModel, 0, new ContextCall(ContextMenus.ContextMenuKind.Object, editor.ActivePlateIndex, editor.Selection, null)); return false; };
        }
        // PrintInfo level, 10 days interval, one card replaced by the next.
        Notifications.Push(new Notification
        {
            Kind = NotificationKind.ObjectInfo, Level = NotificationLevel.PrintInfo, Text = ObjectInfoCardText(data).TrimEnd('\n'),
            Hypertext = hyper, Action = action, DurationSeconds = 864000, WarnColor = warn,
        });
    }
}
