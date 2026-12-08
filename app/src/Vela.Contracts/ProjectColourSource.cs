using System.IO.Compression;
using System.Text.Json;

namespace Vela.Contracts;

public sealed record ColourSourceFilament(string Name,string Type,string Colour,string Vendor="");
public sealed record ProjectColourSource(int SchemaVersion,string Printer,ColourSourceFilament[] Filaments,bool JunctionWasSpecified);

/// <summary>Bounded, non-executable source references. These never select a physical U1 tool or alter its print settings.</summary>
public static class ProjectColourSourceArchive
{
    public const string EntryName="Metadata/u1_colour_transfer.json";
    public static bool Valid(ProjectColourSource? source) => source is { SchemaVersion:1,Printer.Length:<=512,Filaments.Length:>0 and <=256 }
        &&source.Filaments.All(f=>f is not null&&f.Name is {Length:<=512}&&f.Type is {Length:<=128}
            &&f.Colour is {Length:<=32}&&f.Vendor is {Length:<=128});

    public static ProjectColourSource? Read(string path)
    {
        if(!Path.GetExtension(path).Equals(".3mf",StringComparison.OrdinalIgnoreCase))return null;
        using var archive=ZipFile.OpenRead(path);return Read(archive);
    }
    public static ProjectColourSource? Read(ZipArchive archive)
    {
        if(archive.Entries.Count(e=>e.FullName==EntryName)>1)throw new InvalidDataException("Duplicate colour source metadata.");
        if(archive.GetEntry(EntryName) is { } provenance)
        {
            if(provenance.Length>256*1024)throw new InvalidDataException("Colour source metadata exceeds its budget.");
            using var stream=provenance.Open();var value=JsonSerializer.Deserialize<ProjectColourSource>(stream,WorkerProtocol.JsonOptions);
            return Valid(value)?value:throw new InvalidDataException("Invalid colour source metadata.");
        }
        if(archive.GetEntry("Metadata/project_settings.config") is not { } settings)return null;
        if(settings.Length>4*1024*1024)throw new InvalidDataException("Source settings exceed their budget.");
        using var input=settings.Open();using var json=JsonDocument.Parse(input);
        string[] Items(string key)=>json.RootElement.TryGetProperty(key,out var value)&&value.ValueKind==JsonValueKind.Array
            ?value.EnumerateArray().Select(x=>x.ValueKind==JsonValueKind.String?x.GetString()??"":throw new InvalidDataException("Invalid source material value.")).ToArray():[];
        var names=Items("filament_settings_id");var types=Items("filament_type");var colours=Items("filament_colour");var vendors=Items("filament_vendor");
        if(names.Length==0)return null;
        var printer=json.RootElement.TryGetProperty("printer_settings_id",out var p)&&p.ValueKind==JsonValueKind.String?p.GetString()??"":"";
        var source=new ProjectColourSource(1,printer,names.Select((name,i)=>new ColourSourceFilament(name,i<types.Length?types[i]:"",
            i<colours.Length?colours[i]:"",i<vendors.Length?vendors[i]:"")).ToArray(),json.RootElement.TryGetProperty("machine_max_junction_deviation",out _));
        return Valid(source)?source:throw new InvalidDataException("Invalid source material references.");
    }
}
