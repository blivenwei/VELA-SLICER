namespace Vela.Desktop.ContextMenus;

/// <summary>Resolves a menu table into what is shown: rows not implemented and dynamic rows whose state is off are dropped, a submenu
/// left without rows is dropped, adjacent separators collapse to one and no separator leads or ends the menu. Conditions are evaluated
/// now (each popup).</summary>
public static class ContextMenuBuilder
{
    /// <param name="assumeImplemented">Every row counts as implemented (comparison runs).</param>
    /// <param name="pluginItems">Rows appended after a separator to the object, part and multi-selection menus (the hook only; plugins
    /// may separate their own groups with separators).</param>
    public static IReadOnlyList<ContextMenuEntry> Build(ContextMenuKind kind, ContextMenuFacts facts, bool assumeImplemented = false,
        IReadOnlyList<ContextMenuRow>? pluginItems = null)
    {
        ArgumentNullException.ThrowIfNull(facts);
        IEnumerable<ContextMenuRow> rows = ContextMenuTables.For(kind);
        if (pluginItems is { Count: > 0 } && ContextMenuTables.TakesPluginItems(kind))
            rows = rows.Append(ContextMenuRow.Separator(0)).Concat(pluginItems);
        return Resolve(rows, facts, assumeImplemented);
    }

    public static IReadOnlyList<ContextMenuEntry> Resolve(IEnumerable<ContextMenuRow> rows, ContextMenuFacts facts, bool assumeImplemented = false)
    {
        var shown = new List<ContextMenuEntry>();
        foreach (var row in rows)
        {
            if (row.IsSeparator)
            {
                shown.Add(new(ContextMenuRow.SeparatorId, "", true, null, true, null, 0, null, [], row.SourceLine));
                continue;
            }
            if (!(row.Implemented || assumeImplemented) || row.Shown?.Invoke(facts) == false) continue;
            IReadOnlyList<ContextMenuEntry> children = [];
            var submenu = row.Children is not null || row.DynamicChildren is not null;
            if (submenu)
            {
                children = Resolve(row.Children ?? row.DynamicChildren!(facts), facts, assumeImplemented);
                if (children.Count == 0) continue;
            }
            shown.Add(new(row.Id, row.DynamicLabel?.Invoke(facts) ?? row.Label, row.Verbatim, row.Shortcut, row.Enabled?.Invoke(facts) ?? true,
                row.Checked?.Invoke(facts), row.Argument, row.Color, children, row.SourceLine));
        }
        return CollapseSeparators(shown);
    }

    public static IReadOnlyList<ContextMenuEntry> CollapseSeparators(IReadOnlyList<ContextMenuEntry> entries)
    {
        var result = new List<ContextMenuEntry>(entries.Count);
        foreach (var entry in entries)
        {
            if (entry.IsSeparator && (result.Count == 0 || result[^1].IsSeparator)) continue;
            result.Add(entry);
        }
        while (result.Count > 0 && result[^1].IsSeparator) result.RemoveAt(result.Count - 1);
        return result;
    }
}
