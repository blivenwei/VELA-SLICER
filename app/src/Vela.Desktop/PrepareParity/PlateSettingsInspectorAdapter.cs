using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Vela.Application;
using Vela.Contracts;
namespace Vela.Desktop.PrepareParity;

public sealed class PlateSettingsPlate
{
    internal PlateSettingsPlate(ProjectPlateView plate,string bed,double angle,string sequence,bool spiral,string first,string other)
    {EntityId=plate.EntityId;FileIndex=plate.FileIndex;ConfigurationJson=plate.ConfigurationJson;BedType=bed;SkirtStartAngle=angle;PrintSequence=sequence;SpiralVase=spiral;FirstLayerSequenceChoice=first;OtherLayersSequenceChoice=other;}
    public ulong EntityId{get;}
    public int FileIndex{get;}
    public string ConfigurationJson{get;}
    public string BedType{get;}
    public double SkirtStartAngle{get;}
    public string PrintSequence{get;}
    public bool SpiralVase{get;}
    public string FirstLayerSequenceChoice{get;}
    public string OtherLayersSequenceChoice{get;}
}

/// <summary>Owned managed read snapshot. Display binding is not native/job validation authority.</summary>
public sealed class PlateSettingsInspectorSnapshot
{
    internal PlateSettingsInspectorSnapshot(ProjectReadAuthority authority,ImmutableArray<PlateSettingsPlate> plates)
    {AuthorityId=authority.AuthorityId;NativeRevision=authority.NativeRevision;PublishedSceneRevision=authority.PublishedSceneRevision;Identity=authority.Identity;ActivePlateEntityId=authority.ActivePlateId;Plates=plates;}
    public Guid AuthorityId{get;}
    public ulong NativeRevision{get;}
    public long PublishedSceneRevision{get;}
    public ProjectPipelineIdentity Identity{get;}
    public ulong ActivePlateEntityId{get;}
    public ImmutableArray<PlateSettingsPlate> Plates{get;}
    public bool CanEdit=>false;
    public bool CanSlice=>false;
    public bool HasValidationAuthority=>false;
    public KernelResult<PlateSettingsPlate> Find(ulong entityId)
    {foreach(var plate in Plates)if(plate.EntityId==entityId)return new(ErrorCode.Success,plate);return new(ErrorCode.Unsupported,null,"Plate is not present in this readonly authority snapshot.");}
}

public static class PlateSettingsInspectorAdapter
{
    public const int MaximumPlates=1024,MaximumConfigurationBytes=4*1024*1024;
    // Exact serialized source values from PrintConfig.cpp; not printer-name capability inference.
    internal static readonly ImmutableArray<string> BedValues=["Default Plate","Supertack Plate","Cool Plate","Engineering Plate","High Temp Plate","Textured PEI Plate","Textured Cool Plate","Graphic Effect Plate"];
    internal static readonly ImmutableArray<string> BedLabels=["Default","Cool Plate (SuperTack)","Smooth Cool Plate","Engineering Plate","Smooth High Temp Plate","Textured PEI Plate","Textured Cool Plate","Graphic Effect Plate"];
    internal static readonly ImmutableArray<string> SequenceValues=["by layer","by object"];
    internal static readonly ImmutableArray<string> SequenceLabels=["By layer","By object"];
    internal static readonly ImmutableArray<string> LayerChoices=["Auto","Customize"];
    public static KernelResult<PlateSettingsInspectorSnapshot> Create(ProjectReadAuthority? authority)
    {
        if(authority is null||authority.Plates.Count==0)return new(ErrorCode.Unsupported,null,"A complete readonly project authority with actual plate configurations is required.");
        if(authority.AuthorityId==Guid.Empty||authority.Identity is null||authority.Identity.SessionId==Guid.Empty||authority.Identity.RequestId==Guid.Empty||authority.PublishedSceneRevision<0||authority.Identity.SceneRevision<0||authority.ActivePlateId==0||authority.Plates.Count>MaximumPlates)
            return new(ErrorCode.InvalidArgument,null,"Readonly authority identity, revision or plate count is invalid.");
        var ids=new HashSet<ulong>();var indices=new HashSet<int>();var result=ImmutableArray.CreateBuilder<PlateSettingsPlate>(authority.Plates.Count);
        foreach(var plate in authority.Plates)
        {
            if(plate is null||plate.EntityId==0||plate.FileIndex<0||!ids.Add(plate.EntityId)||!indices.Add(plate.FileIndex))return new(ErrorCode.InvalidArgument,null,"Readonly plate entities or file indices are invalid or duplicated.");
            var parsed=ReadPlate(plate);if(!parsed.IsSuccess)return new(parsed.ErrorCode,null,parsed.Message);result.Add(parsed.Value!);
        }
        if(!ids.Contains(authority.ActivePlateId))return new(ErrorCode.InvalidArgument,null,"Active plate is missing from readonly authority.");
        return new(ErrorCode.Success,new(authority,result.MoveToImmutable()));
    }
    internal static KernelResult<PlateSettingsPlate> ReadPlate(ProjectPlateView plate)
    {
        var raw=plate.ConfigurationJson;
        if(string.IsNullOrEmpty(raw))return new(ErrorCode.Unsupported,null,"Plate configuration is missing.");
        if(raw.Length>MaximumConfigurationBytes||Encoding.UTF8.GetByteCount(raw)>MaximumConfigurationBytes)return new(ErrorCode.Unsupported,null,"Plate configuration exceeds the bounded inspection limit.");
        try
        {
            using var json=JsonDocument.Parse(raw,new JsonDocumentOptions{MaxDepth=64});var root=json.RootElement;
            if(root.ValueKind!=JsonValueKind.Object)return new(ErrorCode.InvalidArgument,null,"Plate configuration must be an object.");
            var names=new HashSet<string>(StringComparer.Ordinal);foreach(var property in root.EnumerateObject())if(!names.Add(property.Name))return new(ErrorCode.InvalidArgument,null,"Duplicate plate configuration field.");
            foreach(var key in new[]{"curr_bed_type","skirt_start_angle","print_sequence","spiral_mode"})
                if(!root.TryGetProperty(key,out _))return new(ErrorCode.Unsupported,null,"Required readonly plate setting is unavailable: "+key);
            // The two *_sequence_choice keys are GUI-only in official 2.4.1: no 3MF stores them and the SliceCore configuration does not
            // carry them. Official derives them from the plate's own *_print_sequence (absent -> Auto). The effective configuration always
            // holds the default sequence "0", so only a non-default sequence counts as Customize. A key that is present is still read as is.
            var bed=String(root,"curr_bed_type");var sequence=String(root,"print_sequence");
            var first=root.TryGetProperty("first_layer_sequence_choice",out _)?String(root,"first_layer_sequence_choice"):DerivedChoice(root,"first_layer_print_sequence");
            var other=root.TryGetProperty("other_layers_sequence_choice",out _)?String(root,"other_layers_sequence_choice"):DerivedChoice(root,"other_layers_print_sequence");
            if(bed is null||sequence is null||first is null||other is null)return new(ErrorCode.InvalidArgument,null,"Plate enum values must be native serialized strings.");
            if(!BedValues.Contains(bed)||!SequenceValues.Contains(sequence)||!LayerChoices.Contains(first)||!LayerChoices.Contains(other))return new(ErrorCode.Unsupported,null,"An unknown native plate enum cannot be displayed as a preset default.");
            var angle=root.GetProperty("skirt_start_angle");double number;
            if(!(angle.ValueKind==JsonValueKind.Number&&angle.TryGetDouble(out number))&&!(angle.ValueKind==JsonValueKind.String&&double.TryParse(angle.GetString(),NumberStyles.Float,CultureInfo.InvariantCulture,out number)))return new(ErrorCode.InvalidArgument,null,"Skirt start angle is not a number.");
            if(!double.IsFinite(number)||number is <-180 or >180)return new(ErrorCode.InvalidArgument,null,"Skirt start angle is outside the native range.");
            var spiral=root.GetProperty("spiral_mode");bool spiralValue;
            if(spiral.ValueKind is JsonValueKind.True or JsonValueKind.False)spiralValue=spiral.GetBoolean();
            else if(spiral.ValueKind==JsonValueKind.String&&spiral.GetString() is "0" or "1")spiralValue=spiral.GetString()=="1";
            else return new(ErrorCode.Unsupported,null,"Unknown native spiral-vase value.");
            // Custom sequence bytes remain owned in ConfigurationJson; no local reordering or logical/physical guess.
            if((first=="Customize"&&!SequenceAvailable(root,"first_layer_print_sequence"))||(other=="Customize"&&!SequenceAvailable(root,"other_layers_print_sequence")))return new(ErrorCode.Unsupported,null,"Custom sequence data is unavailable.");
            return new(ErrorCode.Success,new(plate,bed,number,sequence,spiralValue,first,other));
        }
        catch(JsonException ex){return new(ErrorCode.InvalidArgument,null,ex.Message);}
    }
    /// <summary>Customize when the plate carries its own sequence, else Auto; the default "0" / [0] (or empty) is Auto.</summary>
    internal static string DerivedChoice(JsonElement root,string sequenceKey)
    {
        if(!root.TryGetProperty(sequenceKey,out var value))return "Auto";
        var items=value.ValueKind switch
        {
            JsonValueKind.String=>(value.GetString()??"").Split(',',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries),
            JsonValueKind.Array=>value.EnumerateArray().Select(e=>e.ValueKind==JsonValueKind.Number?e.GetRawText():e.ValueKind==JsonValueKind.String?(e.GetString()??"").Trim():"?").ToArray(),
            _=>["?"],
        };
        return items.Length==0||items is ["0"]?"Auto":"Customize";
    }
    private static bool SequenceAvailable(JsonElement root,string key)=>root.TryGetProperty(key,out var value)&&value.ValueKind is JsonValueKind.String or JsonValueKind.Array;
    private static string? String(JsonElement root,string key){var value=root.GetProperty(key);return value.ValueKind==JsonValueKind.String?value.GetString():null;}
}
