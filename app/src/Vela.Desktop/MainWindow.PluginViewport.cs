using Avalonia;
using Avalonia.Controls;
using Vela.Desktop.PluginUi;
using Vela.Desktop.Plugins;

namespace Vela.Desktop;

/// <summary>The plugin buttons right of "Zoom to fit" and their popups over the 3D view.</summary>
public partial class MainWindow
{
    private PluginViewportBar? pluginViewportBar;

    internal PluginViewportBar? PluginViewportBar => pluginViewportBar;

    private Control CreatePluginViewportBar(Grid scene)
    {
        if (PluginHost.Current is null) return new Panel { IsVisible = false };
        pluginViewportBar = new PluginViewportBar(scene, () => WorkspaceSessionId, () => IsPresentationActive, () => CliTab, PluginHomeServices,
            PluginSceneJson)
        {
            Margin = new Thickness(Vela.Rendering.ViewNavigator.CubeSize + 8 + 32 + 8, 0, 0, 20),
        };
        return pluginViewportBar;
    }

    private void ClosePluginViewportBar() => pluginViewportBar?.CloseWorkspace();

    private object? pluginSizeSource;
    private Dictionary<int, double[]> pluginSizes = [];

    /// <summary>Each object's box size (X, Y, Z mm) as the 3D view shows it now (moves not synchronised yet included), worked out
    /// again only when the shown meshes change.</summary>
    private Dictionary<int, double[]> PluginSceneSizes()
    {
        var meshes = ShownMeshes;
        if (ReferenceEquals(meshes, pluginSizeSource)) return pluginSizes;
        var lo = new Dictionary<int, double[]>(); var hi = new Dictionary<int, double[]>();
        foreach (var mesh in meshes.Where(m => m.IsModelPart && m.InstanceIndex == 0))
        {
            if (!lo.TryGetValue(mesh.ObjectIndex, out var mn)) { lo[mesh.ObjectIndex] = mn = [double.MaxValue, double.MaxValue, double.MaxValue]; hi[mesh.ObjectIndex] = [double.MinValue, double.MinValue, double.MinValue]; }
            var mx = hi[mesh.ObjectIndex];
            var t = mesh.Transform; var v = mesh.Mesh.Vertices;
            for (var i = 0; i + 2 < v.Length; i += 3)
                for (var a = 0; a < 3; a++)
                {
                    var w = t[a * 4] * v[i] + t[a * 4 + 1] * v[i + 1] + t[a * 4 + 2] * v[i + 2] + t[a * 4 + 3];
                    if (w < mn[a]) mn[a] = w;
                    if (w > mx[a]) mx[a] = w;
                }
        }
        pluginSizes = lo.ToDictionary(kv => kv.Key, kv => Enumerable.Range(0, 3).Select(a => hi[kv.Key][a] - kv.Value[a]).ToArray());
        pluginSizeSource = meshes;
        return pluginSizes;
    }

    /// <summary>The objects of this tab and what is selected, for the plugins' on_scene event (D-PLG-006 18.1, 19.1):
    /// {"objects":[{"index","name","plate" (0-based, null off every plate),"parts" (model parts),"size" ([X,Y,Z] mm as shown
    /// now)}],"selected":[object]}.</summary>
    internal string PluginSceneJson()
    {
        var objects = new System.Text.Json.Nodes.JsonArray();
        var snapshot = editor.Document.Snapshot();
        if (snapshot.Geometry is { } geometry && geometry.Json.TryGetProperty("objects", out var list) && list.ValueKind == System.Text.Json.JsonValueKind.Array)
        {
            var plates = editor.Plates;
            var sizes = PluginSceneSizes();
            for (var o = 0; o < list.GetArrayLength(); o++)
            {
                var obj = list[o];
                var parts = obj.TryGetProperty("volumes", out var volumes) && volumes.ValueKind == System.Text.Json.JsonValueKind.Array
                    ? volumes.EnumerateArray().Count(v => !v.TryGetProperty("type", out var t) || t.ValueKind != System.Text.Json.JsonValueKind.Number || t.GetInt32() == 0) : 0;
                objects.Add(new System.Text.Json.Nodes.JsonObject
                {
                    ["index"] = o,
                    ["name"] = obj.TryGetProperty("name", out var name) ? name.GetString() : null,
                    ["plate"] = plates.FirstOrDefault(p => p.Members.Any(m => m.ObjectIndex == o))?.Index,
                    ["parts"] = parts,
                    ["size"] = sizes.TryGetValue(o, out var size) ? new System.Text.Json.Nodes.JsonArray(size.Select(x => (System.Text.Json.Nodes.JsonNode?)Math.Round(x, 1)).ToArray()) : null,
                });
            }
        }
        var selected = new System.Text.Json.Nodes.JsonArray(editor.Selection.Items.Select(x => x.ObjectIndex).Distinct().Order()
            .Select(x => (System.Text.Json.Nodes.JsonNode?)x).ToArray());
        return new System.Text.Json.Nodes.JsonObject { ["objects"] = objects, ["selected"] = selected }.ToJsonString();
    }
}
