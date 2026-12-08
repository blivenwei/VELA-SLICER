namespace Vela.Application;

public sealed partial class SceneDocument
{
    internal void SetPaint(PaintMap paint, PaintMap? effectivePaint = null)
    {
        ArgumentNullException.ThrowIfNull(paint);
        lock (sync) { EnsureEditable(); Commit(current with { Paint = paint, EffectivePaint = effectivePaint }); }
    }

    internal long PaintHistoryBytes()
    {
        lock (sync) return PaintMap.DistinctBytes(undo.Select(x => x.Paint).Concat(redo.Select(x => x.Paint)).Append(current.Paint));
    }
}
