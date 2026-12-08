namespace Vela.Desktop.ContextMenus;

/// <summary>The menus in their final order as the user sees them (the original builds some rows once and re-appends others on every
/// popup). <see cref="ContextMenuRow.Implemented"/> is false for what this app cannot do yet: the row is hidden; switch it on by
/// flipping the flag and handling its id in MainWindow.ContextMenus.RunContextCommand.</summary>
public static class ContextMenuTables
{
    // Row ids (the action MainWindow runs).
    public const string AddPrimitive = "add_primitive", AddHandyModels = "add_handy_models", AddModels = "add_models", ShowLabels = "show_labels";
    /// <summary>First object-menu row, as Bambu Studio (commented out in the original).</summary>
    public const string FillBed = "fill_bed";
    public const string Clone = "clone", FixModel = "fix_model", Simplify = "simplify", MeshBoolean = "mesh_boolean", Center = "center", Drop = "drop";
    public const string Split = "split", SplitToObjects = "split_to_objects", SplitToParts = "split_to_parts";
    public const string Mirror = "mirror", MirrorX = "mirror_x", MirrorY = "mirror_y", MirrorZ = "mirror_z";
    public const string Delete = "delete", DeleteAll = "delete_all";
    public const string AddPart = "add_part", AddNegativePart = "add_negative_part", AddModifier = "add_modifier",
        AddSupportBlocker = "add_support_blocker", AddSupportEnforcer = "add_support_enforcer", HeightRangeModifier = "height_range_modifier";
    public const string Printable = "printable", EditProcessSettings = "edit_process_settings", EditInParameterTable = "edit_in_parameter_table",
        FlushOptions = "flush_options";
    public const string ReloadFromDisk = "reload_from_disk", ReplaceWithStl = "replace_with_stl", ExportAsOneStl = "export_as_one_stl", ExportAsStls = "export_as_stls";
    public const string ConvertFromInches = "convert_from_inches", RestoreToInches = "restore_to_inches",
        ConvertFromMeters = "convert_from_meters", RestoreToMeters = "restore_to_meters";
    public const string InvalidateCutInfo = "invalidate_cut_info", EditText = "edit_text", EditSvg = "edit_svg";
    public const string ChangeFilament = "change_filament", FilamentChoice = "filament_choice", ChangeType = "change_type", Assemble = "assemble";
    public const string SelectAll = "select_all", Arrange = "arrange", ReloadAll = "reload_all", AutoRotate = "auto_rotate", DeletePlate = "delete_plate",
        LockPlate = "lock_plate", EditPlateName = "edit_plate_name";
    public const string SetAsIndividualObject = "set_as_individual_object";
    /// <summary>This app's own row (the original has no local stretch).</summary>
    public const string LocalStretch = "local_stretch";
    // Children of the five "Add ..." submenus. The row's Argument is the ModelVolumeType of the parent (0 part, 1 negative part,
    // 2 modifier, 3 support blocker, 4 support enforcer).
    public const string AddVolumeLoad = "add_volume_load", AddVolumeCube = "add_volume_cube", AddVolumeCylinder = "add_volume_cylinder",
        AddVolumeSphere = "add_volume_sphere", AddVolumeCone = "add_volume_cone", AddVolumeDisc = "add_volume_disc", AddVolumeTorus = "add_volume_torus",
        AddVolumeText = "add_volume_text", AddVolumeSvg = "add_volume_svg";
    /// <summary>Add Primitive ▸ uses the same children with Argument <see cref="NewObject"/> (a new object).</summary>
    public const int NewObject = -1;
    // Add Handy models ▸ (Argument = HandyModels index), Flush Options ▸ (the per-object keys they toggle).
    public const string AddHandyModel = "add_handy_model";
    public const string FlushIntoInfill = "flush_into_infill", FlushIntoObjects = "flush_into_objects", FlushIntoSupport = "flush_into_support";

    /// <summary>The add-volume children that make a primitive, with the shape name the volume command takes (Cube ... Torus).</summary>
    public static IReadOnlyDictionary<string, string> AddVolumeShapes { get; } = new Dictionary<string, string>
    {
        [AddVolumeCube] = "Cube", [AddVolumeCylinder] = "Cylinder", [AddVolumeSphere] = "Sphere",
        [AddVolumeCone] = "Cone", [AddVolumeDisc] = "Disc", [AddVolumeTorus] = "Torus",
    };

    /// <summary>Rows whose <see cref="ContextMenuRow.Argument"/> tells apart rows with the same id (their item names carry it).</summary>
    public static bool IdTakesArgument(string id) => id == FilamentChoice || id == AddVolumeLoad || id == AddVolumeText || id == AddVolumeSvg
        || id == AddHandyModel || AddVolumeShapes.ContainsKey(id);

    private static ContextMenuRow Sep(int line) => ContextMenuRow.Separator(line);

    // ---- shared rows (the append_menu_item_* helpers) ----

    /// <summary>Enabled by can_delete; shortcut "Del" on Windows (EditorSession.DeleteSelectionAsync).</summary>
    private static ContextMenuRow DeleteRow(int line) => new(Delete, "Delete", line, Implemented: true) { Shortcut = "Del", Enabled = f => f.CanDelete };
    /// <summary>Only on Windows 10 or later; enabled by can_fix_through_netfabb. Runs EditorSession.RepairAsync.</summary>
    private static ContextMenuRow FixRow(int line) => new(FixModel, "Fix model", line, Implemented: true) { Shown = f => f.FixModelShown, Enabled = f => f.CanFixModel };
    private static ContextMenuRow SimplifyRow(int line) => new(Simplify, "Simplify Model", line, Implemented: true) { Enabled = f => f.CanSimplify };
    private static ContextMenuRow CenterRow(int line) => new(Center, "Center", line, Implemented: true) { Enabled = f => f.CanCenter };
    private static ContextMenuRow DropRow(int line) => new(Drop, "Drop", line, Implemented: true) { Enabled = f => f.CanDrop };

    /// <summary>Split ▸ To objects / To parts; the parent is enabled by can_split(true).</summary>
    private static ContextMenuRow SplitRow(int line, int toObjects, int toParts) => new(Split, "Split", line, Implemented: true)
    {
        Enabled = f => f.CanSplitToObjects,
        Children =
        [
            new(SplitToObjects, "To objects", toObjects, Implemented: true) { Enabled = f => f.CanSplitToObjects },
            new(SplitToParts, "To parts", toParts, Implemented: true) { Enabled = f => f.CanSplitToParts },
        ],
    };

    private static ContextMenuRow MirrorRow(int line) => new(Mirror, "Mirror", line, Implemented: true)
    {
        Enabled = f => f.CanMirror,
        Children =
        [
            new(MirrorX, "Along X axis", 1172, Implemented: true) { Argument = 0 },
            new(MirrorY, "Along Y axis", 1174, Implemented: true) { Argument = 1 },
            new(MirrorZ, "Along Z axis", 1176, Implemented: true) { Argument = 2 },
        ],
    };

    /// <summary>Each row is shown when it applies to the selection (EditorSession.UnitConversionApplies) and the conversion can run now.</summary>
    private static IEnumerable<ContextMenuRow> UnitRows(int line) =>
    [
        new(ConvertFromInches, "Convert from inches", line, Implemented: true) { Shown = f => f.CanConvertFromInches, Enabled = f => f.CanConvertUnits },
        new(RestoreToInches, "Restore to inches", line, Implemented: true) { Shown = f => f.CanRestoreToInches, Enabled = f => f.CanConvertUnits },
        new(ConvertFromMeters, "Convert from meters", line, Implemented: true) { Shown = f => f.CanConvertFromMeters, Enabled = f => f.CanConvertUnits },
        new(RestoreToMeters, "Restore to meters", line, Implemented: true) { Shown = f => f.CanRestoreToMeters, Enabled = f => f.CanConvertUnits },
    ];

    /// <summary>Shown only with more than one filament and a selection (a single volume only when it is a part or a modifier); Default,
    /// then each filament, then the mixed ones. Every choice is enabled: "(current)" is never marked, as the original.</summary>
    private static ContextMenuRow FilamentRow(int line) => new(ChangeFilament, "Change Filament", line, Implemented: true)
    {
        DynamicLabel = f => f.SelectionCount == 1 ? "Change Filament" : "Set Filament for selected items",
        Shown = f => f.FilamentMenuShown,
        Enabled = f => f.CanChangeFilament,
        DynamicChildren = f => f.Filaments.Select(c => new ContextMenuRow(FilamentChoice, c.Label, 2111, Implemented: true)
            { Argument = c.Id, Verbatim = true, Color = c.Color }).ToArray(),
    };

    private static ContextMenuRow EditTextRow(int line, bool dynamic) => new(EditText, "Edit text", line, Implemented: true)
    {
        Enabled = f => f.SelectionIsText,
        Shown = dynamic ? f => f.SelectionIsText : null,
    };
    private static ContextMenuRow EditSvgRow(int line, bool dynamic) => new(EditSvg, "Edit SVG", line, Implemented: false)
    {
        Enabled = f => f.SelectionIsSvg,
        Shown = dynamic ? f => f.SelectionIsSvg : null,
    };

    /// <summary>Runs EditorSession.ChangeVolumeTypeAsync; enabled whenever an item is selected.</summary>
    private static ContextMenuRow ChangeTypeRow(int line) => new(ChangeType, "Change type", line, Implemented: true) { Enabled = f => f.CanChangeType };

    /// <summary>One "Add ..." parent: enabled by is_instance_or_object_selected; <paramref name="type"/> is its ModelVolumeType.</summary>
    private static ContextMenuRow AddVolumeRow(string id, string label, int type) => new(id, label, 724, Implemented: true)
    {
        Enabled = f => f.CanAddVolume,
        Argument = type,
        Children = AddVolumeChildren(type),
    };

    /// <summary>Load... and a separator (only for a real volume type), the six primitives, then Text and SVG for part, negative part and
    /// modifier only. SVG stays hidden until decals take SVG. <paramref name="type"/> <see cref="NewObject"/> is Add Primitive ▸: no
    /// Load..., the primitives make a new object and Text a new standalone text.</summary>
    private static IReadOnlyList<ContextMenuRow> AddVolumeChildren(int type)
    {
        var rows = new List<ContextMenuRow>();
        if (type != NewObject)
        {
            rows.Add(new(AddVolumeLoad, "Load...", 542, Implemented: true) { Argument = type });
            rows.Add(Sep(544));
        }
        Func<ContextMenuFacts, bool>? shapes = type == NewObject ? f => f.CanAddPrimitive : null;
        rows.AddRange(
        [
            new(AddVolumeCube, "Cube", 547, Implemented: true) { Argument = type, Enabled = shapes },
            new(AddVolumeCylinder, "Cylinder", 550, Implemented: true) { Argument = type, Enabled = shapes },
            new(AddVolumeSphere, "Sphere", 553, Implemented: true) { Argument = type, Enabled = shapes },
            new(AddVolumeCone, "Cone", 556, Implemented: true) { Argument = type, Enabled = shapes },
            new(AddVolumeDisc, "Disc", 559, Implemented: true) { Argument = type, Enabled = shapes },
            new(AddVolumeTorus, "Torus", 562, Implemented: true) { Argument = type, Enabled = shapes },
        ]);
        if (type <= 2)
        {
            rows.Add(Sep(690));
            rows.Add(new(AddVolumeText, "Text", 698, Implemented: true)
            {
                Argument = type,
                Enabled = type == NewObject ? f => f.CanAddStandaloneText : f => f.CanAddText && (type != 2 || f.CanPaintText),
            });
            rows.Add(Sep(690));
            rows.Add(new(AddVolumeSvg, "SVG", 702, Implemented: false) { Argument = type });
        }
        return rows;
    }

    /// <summary>append_submenu_add_handy_model (:573-652): the seven models of resources/handy_models in 2.4.1's order. Only the
    /// models whose licence allows bundling are shipped (<see cref="HandyModels"/>); the others stay hidden. Each loads like Add
    /// Models (Plater::load_files); enabled when a model can be added now (2.4.1 always enables them).</summary>
    private static IReadOnlyList<ContextMenuRow> HandyChildren() =>
        HandyModels.All.Select((m, k) => new ContextMenuRow(AddHandyModel, m.Label, 576, Implemented: m.Bundled)
            { Argument = k, Enabled = f => f.CanAddModel }).ToArray();
    /// <summary>The original opens the object table; here the object parameter panel.</summary>
    private static ContextMenuRow ParameterTableRow(int line) => new(EditInParameterTable, "Edit in Parameter Table", line, Implemented: true)
        { Enabled = f => f.CanEditParameterTable };
    private static ContextMenuRow ProcessSettingsRow(int line) => new(EditProcessSettings, "Edit Process Settings", line, Implemented: true)
        { Enabled = f => f.CanEditProcessSettings };
    /// <summary>Printable: a check item. The object menu's shows the first selected item's instance flag and toggles it; the
    /// multi-selection menu's is checked when every selected item is printable and sets them all to the opposite. The facts carry which.</summary>
    private static ContextMenuRow PrintableRow(int line) => new(Printable, "Printable", line, Implemented: true)
        { Enabled = f => f.CanSetPrintable, Checked = f => f.PrintableChecked };
    private static ContextMenuRow ReloadRow(int line) => new(ReloadFromDisk, "Reload from disk", line, Implemented: true) { Enabled = f => f.CanReloadFromDisk };
    private static ContextMenuRow ReplaceRow(int line) => new(ReplaceWithStl, "Replace with STL", line, Implemented: true) { Enabled = f => f.CanReplaceWithStl };
    private static ContextMenuRow AddModelsRow(int line) => new(AddModels, "Add Models", line, Implemented: true) { Enabled = f => f.CanAddModel };
    private static ContextMenuRow AddPrimitiveRow(int line) => new(AddPrimitive, "Add Primitive", line, Implemented: true) { Children = AddVolumeChildren(NewObject) };
    private static ContextMenuRow AddHandyRow(int line) => new(AddHandyModels, "Add Handy models", line, Implemented: true) { Children = HandyChildren() };

    // ---- the menus ----

    public static IReadOnlyList<ContextMenuRow> Default { get; } =
    [
        AddPrimitiveRow(1286),
        AddHandyRow(1288),
        AddModelsRow(1290),
        Sep(1303),
        // Enabled in the 3D view, checked while the labels are shown.
        new(ShowLabels, "Show Labels", 1305, Implemented: true) { Enabled = f => f.ViewShown, Checked = f => f.LabelsShown },
    ];

    public static IReadOnlyList<ContextMenuRow> Object { get; } =
    [
        // Fill bed with copies comes first, as Bambu Studio.
        new(FillBed, "Fill bed with copies", 1356, Implemented: true) { Enabled = f => f.CanFillBed },
        new(Clone, "Clone", 1358, Implemented: true) { Shortcut = "Ctrl+K", Enabled = f => f.CanClone },
        FixRow(1360),
        SimplifyRow(1362),
        Sep(1158),   // append_menu_item_merge_parts_to_single_part starts with a separator
        new(MeshBoolean, "Mesh boolean", 1364, Implemented: true) { Enabled = f => f.CanMeshBoolean },
        CenterRow(1366),
        DropRow(1368),
        SplitRow(1380, 1373, 1376),
        MirrorRow(1384),
        // This app's own row after Mirror (source line 0: not in the original); shown when the engine serves the command.
        new(LocalStretch, "Local stretch", 0, Implemented: true) { Shown = f => f.LocalStretchShown, Enabled = f => f.CanLocalStretch },
        DeleteRow(1386),
        Sep(1387),
        AddVolumeRow(AddPart, "Add part", 0),
        AddVolumeRow(AddNegativePart, "Add negative part", 1),
        AddVolumeRow(AddModifier, "Add modifier", 2),
        AddVolumeRow(AddSupportBlocker, "Add support blocker", 3),
        AddVolumeRow(AddSupportEnforcer, "Add support enforcer", 4),
        new(HeightRangeModifier, "Height range Modifier", 733, Implemented: true) { Enabled = f => f.CanAddHeightRange },
        Sep(1391),
        PrintableRow(1394),
        ProcessSettingsRow(1395),
        ParameterTableRow(1397),
        // Shown for one object on the current plate when the plate uses more than one extruder; the three check items need the prime tower
        // and toggle the object's own value (else the global one).
        new(FlushOptions, "Flush Options", 1778, Implemented: true)
        {
            Shown = f => f.FlushOptionsShown,
            Children =
            [
                new(FlushIntoInfill, "Flush into objects' infill", 1025, Implemented: true) { Enabled = f => f.CanFlush, Checked = f => f.FlushIntoInfillChecked },
                new(FlushIntoObjects, "Flush into this object", 1042, Implemented: true) { Enabled = f => f.CanFlush, Checked = f => f.FlushIntoObjectsChecked },
                // Hidden: slicing does not honour flush_into_support yet, so the check would do nothing.
                new(FlushIntoSupport, "Flush into objects' support", 1059, Implemented: false) { Enabled = f => f.CanFlush, Checked = f => f.FlushIntoSupportChecked },
            ],
        },
        Sep(1398),
        ReloadRow(1399),
        ReplaceRow(1400),
        new(ExportAsOneStl, "Export as one STL...", 896, Implemented: true) { Enabled = f => f.CanExportStl },
        .. UnitRows(1777),
        // Shown when the selection has a cut object.
        new(InvalidateCutInfo, "Invalidate cut info", 1779, Implemented: true) { Shown = f => f.IsCutObject, Enabled = f => f.CanInvalidateCut },
        EditTextRow(1780, dynamic: true),
        EditSvgRow(1781, dynamic: true),
        FilamentRow(1782),
    ];

    public static IReadOnlyList<ContextMenuRow> Part { get; } =
    [
        DeleteRow(1486),
        FixRow(1488),
        SimplifyRow(1489),
        CenterRow(1490),
        DropRow(1491),
        MirrorRow(1492),
        SplitRow(1504, 1497, 1500),
        Sep(1506),
        ChangeTypeRow(1508),
        ReloadRow(1509),
        ReplaceRow(1510),
        .. UnitRows(1799),
        FilamentRow(1800),
        ParameterTableRow(1801),
    ];

    public static IReadOnlyList<ContextMenuRow> TextPart { get; } =
    [
        EditTextRow(1458, dynamic: false),
        DeleteRow(1459),
        FixRow(1460),
        SimplifyRow(1461),
        MirrorRow(1462),
        Sep(1463),
        ChangeTypeRow(1465),
        FilamentRow(1807),
        ParameterTableRow(1808),
    ];

    public static IReadOnlyList<ContextMenuRow> SvgPart { get; } =
    [
        EditSvgRow(1472, dynamic: false),
        DeleteRow(1473),
        FixRow(1474),
        SimplifyRow(1475),
        MirrorRow(1476),
        Sep(1477),
        ChangeTypeRow(1479),
        FilamentRow(1815),
        ParameterTableRow(1816),
    ];

    public static IReadOnlyList<ContextMenuRow> MultiObjects { get; } =
    [
        new(Assemble, "Assemble", 1852, Implemented: true) { Shown = f => f.CanMergeToMultipart, Enabled = f => f.CanAssemble },
        CenterRow(1855),
        DropRow(1856),
        FixRow(1857),
        DeleteRow(1859),
        Sep(1860),
        PrintableRow(1862),
        ProcessSettingsRow(1863),
        Sep(1864),
        .. UnitRows(1865),
        FilamentRow(1867),
        Sep(1868),
        new(ExportAsOneStl, "Export as one STL...", 896, Implemented: true) { Enabled = f => f.CanExportStls },
        new(ExportAsStls, "Export as STLs...", 907, Implemented: true) { Enabled = f => f.CanExportStls },
    ];

    /// <summary>Change Filament is added early and moved behind the separator in the original, so it is listed once, last.</summary>
    public static IReadOnlyList<ContextMenuRow> MultiParts { get; } =
    [
        CenterRow(1872),
        DropRow(1873),
        FixRow(1874),
        DeleteRow(1876),
        .. UnitRows(1877),
        SplitRow(1888, 1881, 1884),
        Sep(1891),
        FilamentRow(1892),
    ];

    public static IReadOnlyList<ContextMenuRow> Plate { get; } =
    [
        // This plate's objects only.
        new(SelectAll, "Select All", 1644, Implemented: true) { Enabled = f => f.PlateHasObjects },
        new(DeleteAll, "Delete All", 1654, Implemented: true) { Enabled = f => f.PlateHasObjects && f.CanDeletePlateObjects },
        new(Arrange, "Arrange", 1664, Implemented: true) { Enabled = f => f.PlateHasObjects && f.CanArrangePlate },
        // Enabled when the plate has objects; it reloads the whole project.
        new(ReloadAll, "Reload All", 1678, Implemented: true) { Enabled = f => f.PlateHasObjects && f.CanReloadAll },
        new(AutoRotate, "Auto Rotate", 1688, Implemented: true) { Enabled = f => f.PlateHasObjects && f.CanOrientPlate },
        new(DeletePlate, "Delete Plate", 1702, Implemented: true) { Enabled = f => f.CanDeletePlate },
        Sep(1713),
        AddPrimitiveRow(1718),
        AddHandyRow(1720),
        AddModelsRow(1722),
        // "Unlock" on a locked plate, else "Lock".
        new(LockPlate, "Lock", 2170, Implemented: true) { DynamicLabel = f => f.PlateLocked ? "Unlock" : "Lock", Enabled = f => f.CanEditPlate },
        new(EditPlateName, "Edit Plate Name", 2187, Implemented: true) { Enabled = f => f.CanEditPlate },
    ];

    /// <summary>"Set as individual objects" when the whole object is selected; runs EditorSession.SplitInstancesAsync.</summary>
    public static IReadOnlyList<ContextMenuRow> Instance { get; } =
    [
        new(SetAsIndividualObject, "Set as an individual object", 818, Implemented: true)
        {
            DynamicLabel = f => f.InstanceSplitWhole ? "Set as individual objects" : "Set as an individual object",
            Enabled = f => f.CanSetInstanceToObject,
        },
    ];

    public static IReadOnlyList<ContextMenuRow> For(ContextMenuKind kind) => kind switch
    {
        ContextMenuKind.Default => Default,
        ContextMenuKind.Object => Object,
        ContextMenuKind.Part => Part,
        ContextMenuKind.TextPart => TextPart,
        ContextMenuKind.SvgPart => SvgPart,
        ContextMenuKind.MultiObjects => MultiObjects,
        ContextMenuKind.MultiParts => MultiParts,
        ContextMenuKind.Plate => Plate,
        ContextMenuKind.Instance => Instance,
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    /// <summary>Plugin items (place: model) follow the object, part and multi-selection menus.</summary>
    public static bool TakesPluginItems(ContextMenuKind kind) => kind is ContextMenuKind.Object or ContextMenuKind.Part or ContextMenuKind.TextPart
        or ContextMenuKind.SvgPart or ContextMenuKind.MultiObjects or ContextMenuKind.MultiParts;
}
