using Vela.Contracts;
namespace Vela.Rendering;

public sealed record PrepareBedModelAssetIdentity(string? NativeSelectionId,string? EffectiveFilename,bool ValidatedByNativeSelector);
public sealed record PrepareBedModelPlacementData(PrepareVertex Translation,bool FilenameWorkaroundApplied,string NativeSelectionId);
public static class PrepareBedModelPlacement
{
    public const int MaximumContourPoints=4096,MaximumFilenameCharacters=32768,MaximumSelectionIdCharacters=1024;
    public const double SourceTranslationZ=-.41+(double)(-.04f);
    /// <summary>
    /// Mirrors Bed3D::update_model_offset for a native-selected effective STL asset. LOCAL contour order and the complete filename are
    /// used literally; world center already includes placement. Resolves no paths and places no default polygon background.
    /// </summary>
    public static KernelResult<PrepareBedModelPlacementData> Calculate(PrepareBedModelAssetIdentity? selectedAsset,
        ReadOnlySpan<PreparePoint> localContour,PreparePoint worldPrintableCenter)
    {
        if(selectedAsset is null||!selectedAsset.ValidatedByNativeSelector)
            return new(ErrorCode.Unsupported,null,"An upstream native-validated model selection is required.");
        var identity=selectedAsset.NativeSelectionId;var filename=selectedAsset.EffectiveFilename;
        if(identity?.Length>MaximumSelectionIdCharacters||filename?.Length>MaximumFilenameCharacters||localContour.Length>MaximumContourPoints)
            return new(ErrorCode.Unsupported,null,"Model placement metadata or contour exceeds the finite input limit.");
        if(string.IsNullOrWhiteSpace(identity)||string.IsNullOrWhiteSpace(filename)||localContour.Length==0)
            return new(ErrorCode.Unsupported,null,"Model selection identity, effective filename and stored local contour are required.");
        if(identity.Contains('\0')||filename.Contains('\0')||!filename.EndsWith(".stl",StringComparison.OrdinalIgnoreCase))
            return new(ErrorCode.InvalidArgument,null,"Native-selected effective model metadata is malformed.");
        if(localContour.Length<3||!Finite(worldPrintableCenter))
            return new(ErrorCode.InvalidArgument,null,"A finite world center and at least three stored local contour points are required.");
        foreach(var point in localContour)
            if(!Finite(point))return new(ErrorCode.InvalidArgument,null,"Local source contour coordinates must be finite.");
        // std::string::find is case-sensitive and tests the whole filename string, including directories.
        var workaround=filename.Contains("bbl-3dp-",StringComparison.Ordinal);
        var x=worldPrintableCenter.X;var y=worldPrintableCenter.Y;
        if(workaround){x-=localContour[2].X/2.0;y-=localContour[2].Y/2.0;}
        if(!double.IsFinite(x)||!double.IsFinite(y))
            return new(ErrorCode.InvalidArgument,null,"Source model translation overflows finite coordinates.");
        return new(ErrorCode.Success,new(new(x,y,SourceTranslationZ),workaround,identity));
    }
    private static bool Finite(PreparePoint point)=>double.IsFinite(point.X)&&double.IsFinite(point.Y);
}
