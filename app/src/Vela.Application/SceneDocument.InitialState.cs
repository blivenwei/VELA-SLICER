namespace Vela.Application;

public sealed partial class SceneDocument
{
    internal bool AdoptLastStepAsInitial(long expectedRevision, bool wasClean)
    {
        lock (sync)
        {
            if (expectedRevision != revision) return false;
            if (undo.Count != 0) undo.Pop();
            redo.Clear();
            if (wasClean) savedContentKey = current.ContentKey;
            return true;
        }
    }
}
