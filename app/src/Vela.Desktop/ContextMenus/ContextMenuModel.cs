namespace Vela.Desktop.ContextMenus;

// The right-click menus as static tables, free of Avalonia so order, separators and conditions are unit tested.

/// <summary>The menus: empty space, object, part (plain / text / SVG), multi-selection (objects or parts), plate and instance
/// (object list only).</summary>
public enum ContextMenuKind { Default, Object, Part, TextPart, SvgPart, MultiObjects, MultiParts, Plate, Instance }

/// <summary>One choice of the Change Filament submenu: <paramref name="Id"/> 0 is "Default", then the physical filaments, then the
/// mixed ones. <paramref name="Label"/> is shown as given (the caller translates "Default", "Filament %d", "Mixed Filament %d").</summary>
public sealed record FilamentMenuChoice(int Id, string Label, uint? Color);

/// <summary>What the menu rows read when the menu opens (conditions are evaluated on every popup). Rows not implemented yet are
/// not modelled: they are hidden.</summary>
public sealed record ContextMenuFacts
{
    public int SelectionCount { get; init; }
    public bool CanAddModel { get; init; }
    public bool CanSimplify { get; init; }
    public bool CanMeshBoolean { get; init; }
    public bool CanSplitToObjects { get; init; }
    public bool CanSplitToParts { get; init; }
    public bool CanMirror { get; init; }
    public bool LocalStretchShown { get; init; }
    public bool CanLocalStretch { get; init; }
    public bool CanDelete { get; init; }
    /// <summary>Center: the 3D view, the selection box centre is off the selected plate's centre in X / Y, and a move can run now.</summary>
    public bool CanCenter { get; init; }
    /// <summary>Drop: the 3D view, the selection box bottom is not at z = 0, and a move can run now.</summary>
    public bool CanDrop { get; init; }
    public bool CanClone { get; init; }
    /// <summary>Fill bed with copies: one object selected, not cut, every instance printable, and the fill can run now.</summary>
    public bool CanFillBed { get; init; }
    public bool CanEditProcessSettings { get; init; }
    public bool CanEditParameterTable { get; init; }
    public bool CanDeletePlateObjects { get; init; }
    public bool SelectionIsText { get; init; }
    public bool SelectionIsSvg { get; init; }
    /// <summary>Change Filament is offered (more than one filament, something selected, a single volume only when it is a part or a
    /// modifier).</summary>
    public bool FilamentMenuShown { get; init; }
    public IReadOnlyList<FilamentMenuChoice> Filaments { get; init; } = [];
    public bool CanChangeFilament { get; init; }
    /// <summary>The five "Add ..." submenus: one whole instance or one whole object is selected and the volume command can run now.</summary>
    public bool CanAddVolume { get; init; }
    /// <summary>The Text child of Add part / negative part / modifier: the text tool can open on the selected object now.</summary>
    public bool CanAddText { get; init; }
    /// <summary>More than one filament: Add modifier ▸ Text preselects the flat colour inlay, which needs a second filament
    /// (DecalTexts.InlayNeedsTwo); with one filament that row is grey.</summary>
    public bool CanPaintText { get; init; }
    public bool CanChangeType { get; init; }
    public bool CanAddHeightRange { get; init; }
    public bool CanExportStl { get; init; }
    public bool CanExportStls { get; init; }
    /// <summary>"Reload from disk": no cut object selected, a reloadable part in the selection, and the engine serves the reload.</summary>
    public bool CanReloadFromDisk { get; init; }
    public bool CanReplaceWithStl { get; init; }
    public bool CanReloadAll { get; init; }
    /// <summary>"Fix model" is added (Windows 10.0.10240 or later).</summary>
    public bool FixModelShown { get; init; }
    /// <summary>"Fix model" is enabled: a selection, the engine serves the repair and nothing is busy.</summary>
    public bool CanFixModel { get; init; }
    public bool CanAddPrimitive { get; init; }
    public bool CanAddStandaloneText { get; init; }
    public bool CanSetPrintable { get; init; }
    /// <summary>Printable's check: the first selected item's instance (object menu) or every selected item (multi-selection menu).</summary>
    public bool PrintableChecked { get; init; }
    /// <summary>Flush Options ▸: one object on the current plate, which uses more than one extruder.</summary>
    public bool FlushOptionsShown { get; init; }
    /// <summary>The flush items are enabled: the prime tower is on (enable_prime_tower) and the object settings can be edited now.</summary>
    public bool CanFlush { get; init; }
    /// <summary>The object's own flush_into_infill / flush_into_objects / flush_into_support, else the global value.</summary>
    public bool FlushIntoInfillChecked { get; init; }
    public bool FlushIntoObjectsChecked { get; init; }
    public bool FlushIntoSupportChecked { get; init; }
    /// <summary>Show Labels: the 3D view is shown (enabled) and the labels are on (checked).</summary>
    public bool ViewShown { get; init; }
    public bool LabelsShown { get; init; }
    public bool CanMergeToMultipart { get; init; }
    public bool CanAssemble { get; init; }
    public bool CanSetInstanceToObject { get; init; }
    public bool InstanceSplitWhole { get; init; }
    public bool IsCutObject { get; init; }
    public bool CanInvalidateCut { get; init; }
    public bool CanConvertFromInches { get; init; }
    public bool CanRestoreToInches { get; init; }
    public bool CanConvertFromMeters { get; init; }
    public bool CanRestoreToMeters { get; init; }
    public bool CanConvertUnits { get; init; }
    public int Plate { get; init; } = -1;
    public bool PlateHasObjects { get; init; }
    public bool PlateLocked { get; init; }
    public bool CanArrangePlate { get; init; }
    public bool CanOrientPlate { get; init; }
    public bool CanDeletePlate { get; init; }
    public bool CanEditPlate { get; init; }
}

/// <summary>One row of a menu table: id, English label (translated through the .mo files), shortcut hint, enabled / checked / shown
/// conditions, whether it is implemented (an unimplemented row is hidden, not grey) and its line in the original source. The action is
/// the id: MainWindow.ContextMenus runs it.</summary>
public sealed record ContextMenuRow(string Id, string Label, int SourceLine, bool Implemented)
{
    public const string SeparatorId = "---";
    public static ContextMenuRow Separator(int sourceLine) => new(SeparatorId, "", sourceLine, true);
    public bool IsSeparator => Id == SeparatorId;
    public string? Shortcut { get; init; }
    public Func<ContextMenuFacts, string>? DynamicLabel { get; init; }
    public Func<ContextMenuFacts, bool>? Enabled { get; init; }
    public Func<ContextMenuFacts, bool>? Checked { get; init; }
    /// <summary>A dynamic row added only in some states (unit conversion, Edit text, Change Filament...).</summary>
    public Func<ContextMenuFacts, bool>? Shown { get; init; }
    public IReadOnlyList<ContextMenuRow>? Children { get; init; }
    public Func<ContextMenuFacts, IReadOnlyList<ContextMenuRow>>? DynamicChildren { get; init; }
    public int Argument { get; init; }
    public bool Verbatim { get; init; }
    public uint? Color { get; init; }
}

public sealed record ContextMenuEntry(string Id, string Label, bool Verbatim, string? Shortcut, bool Enabled, bool? Checked,
    int Argument, uint? Color, IReadOnlyList<ContextMenuEntry> Children, int SourceLine)
{
    public bool IsSeparator => Id == ContextMenuRow.SeparatorId;
}
