using Vela.Contracts;
namespace Vela.Desktop;

/// <summary>The scene operation a failure came from; it names what did not finish and what to try when the engine's
/// own text says nothing a user can act on.</summary>
internal enum SceneOperation
{
    None, Cut, Mirror, Boolean, Simplify, Split, Arrange, Orient, Plate, LayerHeight, Paste, Assembly, PlaceOnFace,
    ObjectFilament, History, Delete, AddVolume, ChangeVolumeType, ExportStl, ReplaceWithStl, ReloadFromDisk, LayerRanges, Printable,
    Repair, UnitConversion, InvalidateCut, InstanceSplit, Assemble, LocalStretch, ResetSettings, Rename, AssemblyView,
}

/// <summary>A failed operation in plain words: what did not finish, why, and what to try, in the UI language. The engine's scene
/// commands answer with an error code and an English sentence written for developers; the code and that sentence stay in the
/// dialog's collapsed details and in the log, never in the explanation. In order: a known engine sentence rewritten below, a
/// sentence the UI catalog already translates, the error code's own explanation for codes that are not about the input, the
/// operation's general explanation.</summary>
internal static class OperationFailureText
{
    internal sealed record Text(string Title, string Reason, string Suggestion);

    private sealed record Plain(string Title, string Reason, string Suggestion);

    private static readonly Dictionary<SceneOperation, Plain> Operations = new()
    {
        [SceneOperation.Cut] = new("The cut did not finish", "The model could not be cut at this position.", "Check the cut position and the model, then try again."),
        [SceneOperation.Mirror] = new("Mirroring did not finish", "The selected model could not be mirrored.", "Check the selection, then try again."),
        [SceneOperation.Boolean] = new("The boolean operation did not finish", "The two parts could not be combined.",
            "Check that both parts are closed, unpainted ordinary parts with the same filament and print settings, then try again."),
        [SceneOperation.Simplify] = new("Simplifying did not finish", "The part could not be simplified.", "Choose a smaller target triangle count or another part, then try again."),
        [SceneOperation.Split] = new("Splitting did not finish", "The object could not be split.", "Check that the object is made of separate pieces, then try again."),
        [SceneOperation.Arrange] = new("Arranging did not finish", "The objects could not be arranged.", "Check the objects and the arrange settings, then try again."),
        [SceneOperation.Orient] = new("Auto-orient did not finish", "The objects could not be auto-oriented.", "Select whole objects on unlocked plates, then try again."),
        [SceneOperation.Plate] = new("The plate change did not finish", "The plate could not be changed.", "Check the plate and the objects on it, then try again."),
        [SceneOperation.LayerHeight] = new("Variable layer height did not finish", "Variable layer height could not be applied to this object.",
            "Select one whole object with a single instance and check the nozzle's layer height limits, then try again."),
        [SceneOperation.Paste] = new("Pasting did not finish", "The copied objects could not be pasted.", "Copy the objects again, then paste them on an unlocked plate."),
        [SceneOperation.Assembly] = new("Assembling did not finish", "The two features could not be put together.", "Pick the two faces again, then try again."),
        [SceneOperation.AssemblyView] = new("The assembly view did not update", "The assembly could not be updated.", "Return to the prepare view and open the assembly view again."),
        [SceneOperation.PlaceOnFace] = new("Placing on the face did not finish", "The object could not be laid on this face.", "Pick another face, then try again."),
        [SceneOperation.ObjectFilament] = new("Changing the filament did not finish", "The filament could not be set.", "Check the selected object and filament, then try again."),
        [SceneOperation.Delete] = new("Deleting did not finish", "The selection could not be deleted.", "Check the selection, then try again."),
        [SceneOperation.AddVolume] = new("Adding did not finish", "The part could not be added.", "Check the selected object and the file, then try again."),
        [SceneOperation.ChangeVolumeType] = new("Changing the type did not finish", "The type of the part could not be changed.", "Check the selected part, then try again."),
        [SceneOperation.ReplaceWithStl] = new("Replacing did not finish", "The part could not be replaced with the file.", "Check the file, then try again."),
        [SceneOperation.ReloadFromDisk] = new("Reloading did not finish", "The parts could not be reloaded from disk.", "Check that the files exist and can be read, then try again."),
        [SceneOperation.LayerRanges] = new("Editing height ranges did not finish", "The height ranges could not be changed.", "Check the heights and the settings, then try again."),
        [SceneOperation.Printable] = new("Changing printable did not finish", "The printable setting could not be changed.", "Check the selection, then try again."),
        [SceneOperation.Repair] = new("Repairing did not finish", "The model could not be repaired.", "Check the selection, then try again."),
        [SceneOperation.UnitConversion] = new("Unit conversion did not finish", "The selected model could not be converted.", "Check the selection, then try again."),
        [SceneOperation.InvalidateCut] = new("Invalidating the cut info did not finish", "The cut information could not be removed.", "Check the selected object, then try again."),
        [SceneOperation.InstanceSplit] = new("Setting instances as objects did not finish", "The instances could not be set as individual objects.", "Check the selected instances, then try again."),
        [SceneOperation.Assemble] = new("Assemble did not finish", "The selected objects could not be assembled.", "Check the selection, then try again."),
        [SceneOperation.ResetSettings] = new("Resetting the settings did not finish", "The own settings of the object or part could not be reset.", "Check the selected object, then try again."),
        [SceneOperation.Rename] = new("Renaming did not finish", "The name could not be changed.", "Check the name, then try again."),
        [SceneOperation.LocalStretch] = new("Local stretch did not finish", "The selected object could not be stretched.", "Check the planes and the new length, then try again."),
        [SceneOperation.ExportStl] = new("Exporting STL did not finish", "The STL file could not be written.", "Check the selection, the folder and the file name, then try again."),
        [SceneOperation.History] = new("Undo or redo did not finish", "The change could not be undone or redone.", "Try again. If it keeps failing, save the project and reopen it."),
    };

    // Engine sentences matched by fragment, first match wins. A reason that is an existing catalog sentence keeps that translation.
    private static readonly (string[] Fragments, string Reason, string Suggestion)[] Known =
    [
        (["Cut plane must pass through"], "The cut plane does not cross the model.", "Move the cut plane into the model, then try again."),
        (["Cut produced no retained solid"], "Nothing of the model would be left on the side you keep.", "Move the cut plane or keep the other side, then try again."),
        (["Cut produced an empty or non-manifold solid"], "The cut would leave a broken piece, so the model was kept unchanged.", "Move the cut plane a little or repair the model, then try again."),
        (["Cut currently requires an object with exactly one instance", "Cutting requires one complete object"],
            "Cutting requires one complete object with a single instance.", "Select one whole object that has a single instance, then try again."),
        (["Stretch planes must lie within"], "Both planes must lie within the object.", "Move the planes into the object, then try again."),
        (["Stretch length equals the section length"], "The new length equals the section length, so nothing would change.", "Change the new length, then try again."),
        (["Stretch length is out of range"], "The section or the new length is too short, or the result would be too large.", "Change the planes or the new length, then try again."),
        (["Local stretch requires an object with exactly one instance", "Local stretch needs one whole object"],
            "Local stretch needs one whole object with a single instance.", "Select one whole object that has a single instance, then try again."),
        (["Local stretch produced an open or invalid mesh"], "The stretch would leave a broken model, so the model was kept unchanged.", "Move the planes a little or repair the model, then try again."),
        (["Cutting objects with existing connectors"], "This object was already cut with connectors and cannot be cut again.", "Undo the earlier cut, then cut again."),
        (["height-range settings or variable layer heights", "do not support cut connectors, height ranges or variable layers"],
            "Objects with height-range settings, variable layer height or cut connectors cannot be changed this way.",
            "Remove the height-range settings or reset the variable layer height, then try again."),
        (["locked plate", "This plate is locked"], "The objects are on a locked plate, or the result would land on one.", "Unlock the plate, then try again."),
        (["cannot preserve facet painting", "Painted models need the reference engine for topology tools"],
            "Painted models cannot be changed this way.", "Clear the painting first, then try again."),
        (["Boolean requires closed meshes"], "Both parts must be closed shapes that do not cross themselves.", "Repair the parts, then try again."),
        (["Boolean requires exactly two ordinary parts"], "Boolean requires exactly two ordinary parts in one object.", "Pick two different parts of the same object, then try again."),
        (["Boolean parts must have identical material"], "The two parts use different filaments or print settings.", "Give both parts the same filament and settings, then try again."),
        (["Boolean produced an empty result"], "The result would be empty, so the parts were kept unchanged.", "Check that the parts overlap, or choose another operation."),
        (["Operation produced an empty or open mesh"], "The result would be a broken model, so the model was kept unchanged.", "Repair the model or change the settings, then try again."),
        (["Target must be smaller than current triangle count"], "The target triangle count is not smaller than the part's current count.", "Enter a smaller target triangle count."),
        (["no disconnected shells"], "The object has no separate pieces to split.", "Only objects made of separate pieces can be split."),
        (["require one whole object with one instance", "Variable layer height requires one whole object"],
            "This works on one whole object with a single instance.", "Select one whole object, then try again."),
        (["require ordinary solid parts"], "Text, modifiers and negative parts cannot be changed this way.", "Choose ordinary parts, then try again."),
        (["outside object/nozzle limits", "nozzle layer-height limits"], "The layer heights would fall outside the nozzle's layer height limits.",
            "Check the nozzle's minimum and maximum layer height, then try again."),
        (["Deleting the last solid part is not allowed."], "Deleting the last solid part is not allowed.", "Delete the whole object instead, or keep at least one solid part."),
        (["Remove or detach the object's decals first."], "Parts of an object with decals cannot be deleted.", "Delete the decals first, or delete the whole object."),
        (["Decal parts are generated"], "Decal parts are made from the decal and cannot be deleted on their own.", "Delete the decal in the decal tool instead."),
        (["The type of the last solid object part is not to be changed."], "The type of the last solid object part is not to be changed.",
            "Add another part first, or change the type of another part."),
        (["A text or SVG part can only be"], "A text part can only be a part, a negative part or a modifier.", "Choose part, negative part or modifier."),
        (["Precise seam volumes cannot change type."], "Seam helper volumes cannot change type.", "Choose another part, then try again."),
        (["Only an empty plate can be deleted"], "Only an empty plate can be deleted.", "Move or delete the objects on the plate first."),
        (["Only one plate left"], "Only one plate left, it cannot be deleted.", "A project keeps at least one plate."),
        (["The project has the most plates"], "The project has the most plates (36).", "Delete a plate you do not need, then add one."),
        // The engine's limits (DocumentImport.MaxObjects / MaxFileBytes; no triangle limit and no 500 MB file limit since owner 12-18, as the
        // original; MaxFileBytes is now only what one byte array holds, about 2 GB), its
        // out-of-memory refusal (MemoryCheck: the scene is left as it was) and the per-part mesh snapshot limit (OmshWriter, 1 GiB).
        (["Not enough memory"], "There is not enough memory for this.", "Close other programs, or work with fewer or simpler models, then try again. Nothing was changed."),
        // Out of disk space while a file is opened (ProjectInputFailure; no expanded-size limit on a 3MF since owner 12-18).
        (["Not enough disk space"], "There is not enough disk space for this.", "Free up some disk space, then try again."),
        (["Mesh exceeds snapshot limit"], "This part is too large to show.", "Simplify the part or split it into smaller parts, then try again."),
        (["Import budget exceeded: objects ", "Import budget exceeded: objectCount "], "There would be more than 2000 objects.", "Delete some objects, then try again."),
        (["Import budget exceeded: fileBytes "], "The file is too large to open (over 2 GB).", "Split the model into several files, or simplify it and save it again."),
    ];

    // Engine sentences whose plain wording depends on the operation: checked before Known.
    private static readonly Dictionary<SceneOperation, (string[] Fragments, string Reason, string Suggestion)[]> KnownFor = new()
    {
        [SceneOperation.AddVolume] =
        [
            (["Remove or detach the object's decals first."], "Parts cannot be added to an object with decals.", "Delete the decals first, then try again."),
            (["Model file does not exist", "Model file could not be", "Model file has no objects"], "Failed to get the model data in the current file.",
                "Check the file, or choose another file."),
        ],
        [SceneOperation.ChangeVolumeType] =
        [
            (["Remove or detach the object's decals first."], "The parts of an object with decals cannot change type.", "Delete the decals first, then try again."),
            (["Decal parts are generated"], "Decal parts are made from the decal and cannot change type.", "Edit the decal in the decal tool instead."),
        ],
    };

    private static bool AboutTheApplication(ErrorCode code) => code is ErrorCode.Busy or ErrorCode.Cancelled or ErrorCode.WorkerExited
        or ErrorCode.NativeUnavailable or ErrorCode.ProtocolMismatch or ErrorCode.IoError;

    internal static Text Explain(SceneOperation operation, ErrorCode code, string? message)
    {
        var byCode = CodeText(code);
        var general = Operations.GetValueOrDefault(operation);
        var title = general?.Title ?? byCode.Title;
        string? reason = null, suggestion = null;
        if (!string.IsNullOrWhiteSpace(message))
        {
            foreach (var known in KnownFor.GetValueOrDefault(operation, []).Concat(Known))
                if (known.Fragments.Any(f => message.Contains(f, StringComparison.Ordinal))) { (reason, suggestion) = (known.Reason, known.Suggestion); break; }
            if (reason is null && Translated(message) is { } sentence)
                return new(LocalText.Get(title), sentence, LocalText.Get(AboutTheApplication(code) || general is null ? byCode.Suggestion : general.Suggestion));
        }
        if (reason is null && (AboutTheApplication(code) || general is null)) (reason, suggestion) = (byCode.Reason, byCode.Suggestion);
        return new(LocalText.Get(title), LocalText.Get(reason ?? general!.Reason), LocalText.Get(suggestion ?? general!.Suggestion));
    }

    internal static string Line(SceneOperation operation, ErrorCode code, string? message)
    {
        var text = Explain(operation, code, message);
        return string.Format(System.Globalization.CultureInfo.CurrentCulture, LocalText.Get("{0}: {1}"), text.Title, text.Reason);
    }

    private static string? Translated(string message)
    {
        var translated = LocalText.Get(message);
        if (translated != message) return translated;
        return LocalText.Current.Language != "en" && message.Any(c => c is >= '一' and <= '鿿') ? message : null;
    }

    private static Plain CodeText(ErrorCode code) => code switch
    {
        ErrorCode.InvalidArgument => new("Unable to complete the operation", "Some input could not be used.", "Review the values and selections, then try the operation again."),
        ErrorCode.ImportFailed => new("Unable to open the file", "The file could not be read as a supported project or model.", "Check that the file is complete and uses a supported format. You can also choose another file."),
        ErrorCode.ConfigurationInvalid => new("Check your settings", "Some settings could not be used.", "Review the selected printer, filament and print settings, then try again."),
        ErrorCode.SliceFailed => new("Slicing did not finish", "The model could not be sliced with the current settings.", "Review the model and print settings, then start slicing again."),
        ErrorCode.Cancelled => new("Operation cancelled", "The operation was cancelled.", "You can continue working and start the operation again when you are ready."),
        ErrorCode.WorkerExited => new("The slicing engine stopped", "The slicing engine stopped responding before the operation finished.", "Wait for recovery to finish. If the engine remains unavailable, save your work and restart the application."),
        ErrorCode.Busy => new("Please wait", "Another operation is still running.", "Wait for the current operation to finish, then try again."),
        ErrorCode.IoError => new("Unable to access a file", "A file or folder could not be accessed.", "Check that the location is available, you have permission to use it, and there is enough free space."),
        ErrorCode.Unsupported => new("This operation is unavailable", "The current file, printer or selection does not support this operation.", "Choose a supported file, printer or selection, then try again."),
        ErrorCode.NativeUnavailable or ErrorCode.ProtocolMismatch => new("A required component is unavailable", "A required component is missing or incompatible with this version.", "Restart the application. If the problem continues, install a complete copy of this version."),
        _ => new("Unable to complete the operation", "The operation could not be completed.", "Try the operation again. If the problem continues, copy the error details when asking for help."),
    };
}
