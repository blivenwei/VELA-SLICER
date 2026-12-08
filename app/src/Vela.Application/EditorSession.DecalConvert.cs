using Vela.Application.Decals;
using Vela.Contracts;
namespace Vela.Application;

// Old text parts → decals: one decal-edit {op:"convert"} (project-decal-edit in project mode), one commit and one undo step; never
// split into "delete the part" + "create a decal".
public sealed partial class EditorSession
{
    /// <summary>Converts text part <paramref name="part"/> (volume_id) of object <paramref name="objectIndex"/> with the font file
    /// <paramref name="fontPath"/>. The outcome's Decal is the new decal (for selecting it).</summary>
    public Task<DecalSendOutcome> ConvertTextPartAsync(int objectIndex, ulong part, string fontPath, CancellationToken ct = default)
    {
        var request = new DecalEditRequest(DecalEditOp.Convert, 0, false, false, [], null, null, new(), true, objectIndex) { ComposedRevision = Document.Revision };
        return SendDecalEditAsync(request, null, (DecalInfo? _, out string? refusal) => { refusal = null; return DecalPayload.Convert(objectIndex, part, fontPath); }, ct);
    }
}
