using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Vela.Desktop;

public sealed partial class MainWindow
{
    private Border? projectDirtyDot;
    // Keep the document identity separate from workspace navigation. This is the current document,
    // not a second project-session owner; actual project tabs must reuse ProjectSessionManager.
    private Control CreateProjectStrip()
    {
        var strip = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Background = ShellStyles.Workspace,
            Margin = new Thickness(12, 0, 12, 0), Name = "ProjectStrip" };
        var document = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        document.Children.Add(ShellStyles.Icon("tab_3d_active", 20));
        document.Children.Add(title);
        projectDirtyDot = new Border { Width = 7, Height = 7, CornerRadius = new CornerRadius(4), Background = ShellStyles.Accent,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0), IsVisible = false };
        document.Children.Add(projectDirtyDot);
        strip.Children.Add(new Border { Child = document, Background = ShellStyles.Surface, CornerRadius = new CornerRadius(12, 12, 0, 0),
            BorderBrush = ShellStyles.Outline, BorderThickness = new Thickness(1, 1, 1, 0), Padding = new Thickness(16, 7),
            Name = "CurrentProjectCard", MinWidth = 220 });
        if (projectStripTools is not null) AddAt(strip, projectStripTools, column: 2);
        return strip;
    }

    private static Border SidebarCard(Control? header, Control content)
    {
        var stack = new StackPanel { Spacing = 0 };
        if (header is not null) stack.Children.Add(header);
        stack.Children.Add(content);
        // Full-width square sections as Bambu (title icon 10 DIP in, option lines 2 em inside a 10 DIP group border): 6 DIP in from
        // the left puts the parameter labels (row indent 24) at 30 DIP like Bambu; 6 DIP on the right also clears the sidebar splitter
        // that lies over the card's right edge.
        return new Border { Child = stack, Background = ShellStyles.Surface, CornerRadius = new CornerRadius(0),
            Padding = new Thickness(6, 4, 6, 8), BorderBrush = ShellStyles.Outline, BorderThickness = new Thickness(0) };
    }

    private void ModelTool(Button button, string caption)
    {
        button.Width = button.Height = 40;
        button.MinWidth = button.MinHeight = 40;
        // every top toolbar tool, whatever made its icon, greys as Bambu's disabled sprite
        if (button.Content is ShellIcon icon) { icon.Width = icon.Height = 36; icon.GreyWhenDisabled = true; }
        button.HorizontalContentAlignment = HorizontalAlignment.Center;
        button.VerticalContentAlignment = VerticalAlignment.Center;
        ToolTip.SetShowOnDisabled(button, true);
        Avalonia.Automation.AutomationProperties.SetName(button, LocalText.Get(caption));
        button.Classes.Add("model-tool");
        AddViewTooltipTarget(button);
    }
}
