namespace Vela.Contracts;

/// <summary>The plate edits of a model-mode scene.</summary>
public enum PlateOp { Add, Delete, Lock, Rename, Orient, Move, Settings }

/// <summary>Worker "model-plate-op": payload {op, plate (0-based; not for add), locked (lock), name (rename), ownedPath}; Orient also
/// accepts instances:[{object,instance}] instead of plate, with 1..4096 distinct complete instances. This explicit form never
/// changes active-plate selection. Reply {report, sceneValidation}, report being the native plate-op report.</summary>
public static class PlateOpProtocol
{
    public const string Command = "model-plate-op";
    public const int MaximumPlates = 36;
    public const int MaximumNameBytes = 255;
    public static readonly string[] Fields = ["op", "plate", "locked", "name", "target", "ownedPath", "config", "instances"];
    public static string OpName(PlateOp op) => op switch
    {
        PlateOp.Add => "add", PlateOp.Delete => "delete", PlateOp.Lock => "lock", PlateOp.Rename => "rename", PlateOp.Orient => "orient", PlateOp.Move => "move", PlateOp.Settings => "settings",
        _ => throw new ArgumentOutOfRangeException(nameof(op))
    };
    /// <summary>Lock and rename change no slice input: no job is invalidated by them.</summary>
    public static bool ChangesSliceInput(PlateOp op) => op is not (PlateOp.Lock or PlateOp.Rename);
}
