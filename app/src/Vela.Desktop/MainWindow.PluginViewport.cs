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
        pluginViewportBar = new PluginViewportBar(scene, () => WorkspaceSessionId, () => IsPresentationActive, () => CliTab, PluginHomeServices)
        {
            Margin = new Thickness(Vela.Rendering.ViewNavigator.CubeSize + 8 + 32 + 8, 0, 0, 20),
        };
        return pluginViewportBar;
    }

    private void ClosePluginViewportBar() => pluginViewportBar?.CloseWorkspace();
}
