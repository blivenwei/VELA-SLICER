using Avalonia.Controls;
namespace Vela.Desktop;

internal enum LocalizedTarget { Text, Header, Content, Tooltip }
internal sealed class LocalizedBindings
{
    private readonly List<(WeakReference<Control> Control, string Source, LocalizedTarget Target)> bindings = [];
    /// <summary>Binds a control again for the same target (a relabelled split button): only the new source stays.</summary>
    public T Rebind<T>(T control, string source, LocalizedTarget target) where T : Control
    {
        bindings.RemoveAll(x => x.Target == target && x.Control.TryGetTarget(out var bound) && ReferenceEquals(bound, control));
        return Bind(control, source, target);
    }
    public T Bind<T>(T control, string source, LocalizedTarget target) where T : Control
    {
        bindings.Add((new(control), source, target));
        Apply(control, source, target);
        return control;
    }
    public void Refresh()
    {
        bindings.RemoveAll(x => !x.Control.TryGetTarget(out _));
        foreach (var item in bindings)
            if (item.Control.TryGetTarget(out var control)) Apply(control, item.Source, item.Target);
    }
    private static void Apply(Control control, string source, LocalizedTarget target)
    {
        string text = LocalText.Get(source);
        switch (target)
        {
            case LocalizedTarget.Text: ((TextBlock)control).Text = text; break;
            case LocalizedTarget.Header:
                if (control is MenuItem menu) menu.Header = text;
                else if (control is TabItem tab) tab.Header = text;
                break;
            case LocalizedTarget.Content: ((Button)control).Content = text; break;
            case LocalizedTarget.Tooltip: ToolTip.SetTip(control, text); break;
        }
    }
}
