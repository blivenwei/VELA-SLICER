using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Vela.Contracts.TcoHeaderCandidate;

public static class TcoHeaderDecoder
{
    public const string PublishedSchema = "tco.header/1";
    public const int MaximumJsonBytes = 6144, MaximumDepth = 12, MaximumNodes = 512;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly TcoHeaderJsonContext Context = new(new JsonSerializerOptions
    { PropertyNameCaseInsensitive = false, Converters = { new TcoHeaderIntegerConverter() } });

    public static KernelResult<TcoOwnedHeader> Decode(ReadOnlyMemory<byte> json)
    {
        if (json.IsEmpty || json.Length > MaximumJsonBytes) return new(ErrorCode.InvalidArgument, null, "Header JSON byte budget.");
        try
        {
            var owned = json.ToArray(); _ = Utf8.GetCharCount(owned);
            using var document = JsonDocument.Parse(owned, new JsonDocumentOptions { MaxDepth = MaximumDepth });
            var root = document.RootElement; int nodes = 0; Walk(root, ref nodes);
            Object(root, ["schema", "state", "software", "abi_version", "firmware", "switches", "tower", "markers", "validation"]);
            Text(Required(root,"schema")); Text(Required(root,"state"));
            if (root.GetProperty("schema").GetString() != PublishedSchema) throw new UnsupportedHeader("Unsupported header schema/version.");
            if (root.GetProperty("state").GetString() is not ("pending" or "final")) throw new UnsupportedHeader("Unknown header state.");
            foreach (var key in new[] {"software","firmware"}) if(root.TryGetProperty(key,out var field))Text(field);
            if(root.TryGetProperty("abi_version",out var abi))_ = Integer(abi);
            if(root.TryGetProperty("markers",out var markers))NonnegativeInteger(markers);
            if(root.TryGetProperty("switches",out var switches))
            {
                Require(switches.ValueKind == JsonValueKind.Object,"Switches must be an object.");
                foreach(var p in switches.EnumerateObject())Text(p.Value);
            }
            if(root.TryGetProperty("tower",out var tower) && tower.ValueKind != JsonValueKind.Null)
            {
                Object(tower,["x","y","width","depth","brim_width"]);
                foreach(var key in new[]{"x","y","width","depth","brim_width"})
                { var value=Required(tower,key);Require(value.ValueKind==JsonValueKind.Number && value.TryGetDouble(out var n) && double.IsFinite(n),"Tower number must be finite.");if(key is not ("x" or "y"))Require(value.GetDouble()>=0 && !NegativeNonzero(value),"Negative tower dimension."); }
            }
            if(root.TryGetProperty("validation",out var validation))
            {
                Object(validation,["validator_version","rules_version","pass","failure_count","warning_count","failed_rules"]);
                Require(Integer(Required(validation,"validator_version"))>=1,"Validator version must be at least 1.");
                Text(Required(validation,"rules_version"));
                Require(Required(validation,"pass").ValueKind is JsonValueKind.True or JsonValueKind.False,"Validation pass must be boolean.");
                NonnegativeInteger(Required(validation,"failure_count")); NonnegativeInteger(Required(validation,"warning_count"));
                var rules=Required(validation,"failed_rules");Require(rules.ValueKind==JsonValueKind.Array,"Failed rules must be an array.");foreach(var rule in rules.EnumerateArray())Text(rule);
            }
            var wire = JsonSerializer.Deserialize(owned,Context.TcoHeaderWire)!;
            return new(ErrorCode.Success,new(wire,root.TryGetProperty("tower",out _),owned));
        }
        catch(UnsupportedHeader ex) { return new(ErrorCode.Unsupported,null,ex.Message); }
        catch(Exception ex) when(ex is JsonException or DecoderFallbackException or EncoderFallbackException or InvalidOperationException or FormatException)
        { return new(ErrorCode.ProtocolMismatch,null,ex.Message); }
    }
    private static void Require(bool test,string why) { if(!test)throw new JsonException(why); }
    private static JsonElement Required(JsonElement obj,string key) { Require(obj.TryGetProperty(key,out var value),"Missing header field: "+key);return value; }
    private static void Text(JsonElement value) { Require(value.ValueKind==JsonValueKind.String,"Header field must be string.");_ = Utf8.GetByteCount(value.GetString()!); }
    private static void Object(JsonElement value,string[] allowed)
    {
        Require(value.ValueKind==JsonValueKind.Object,"Header field must be object.");
        foreach(var p in value.EnumerateObject())if(!allowed.Contains(p.Name,StringComparer.Ordinal))throw new UnsupportedHeader("Unsupported header extension: "+p.Name);
    }
    private static bool NegativeNonzero(JsonElement n)
    { var raw=n.GetRawText();int e=raw.IndexOfAny(['e','E']);var m=e<0?raw:raw[..e];return raw[0]=='-'&&m.Any(c=>c is >= '1' and <= '9'); }
    internal static long Integer(JsonElement n)
    {
        Require(n.ValueKind==JsonValueKind.Number,"Header integer type.");
        // Never use floating/decimal rounding to establish JSON integer-ness:
        // 1e-100 is fractional even when a numeric conversion underflows to zero.
        string raw=n.GetRawText();int exponentAt=raw.IndexOfAny(['e','E']);
        var mantissa=exponentAt<0?raw:raw[..exponentAt];int exponent=0;
        if(exponentAt>=0 && !int.TryParse(raw[(exponentAt+1)..],NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out exponent))throw new UnsupportedHeader("Header integer exponent exceeds representation budget.");
        bool negative=mantissa[0]=='-';if(negative)mantissa=mantissa[1..];
        int point=mantissa.IndexOf('.');int fractional=point<0?0:mantissa.Length-point-1;
        string digits=mantissa.Replace(".","",StringComparison.Ordinal).TrimStart('0');if(digits.Length==0)return 0;
        long scale=(long)exponent-fractional;
        if(scale<0)
        {
            long remove=-scale;int trailing=digits.Length-digits.TrimEnd('0').Length;
            Require(remove<=trailing,"Header integer is fractional.");digits=digits[..(digits.Length-(int)remove)];scale=0;
        }
        if(digits.Length+scale>19)throw new UnsupportedHeader("Header integer representation exceeds Int64.");
        string whole=(negative?"-":"")+digits+new string('0',(int)scale);
        if(!long.TryParse(whole,NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var value))throw new UnsupportedHeader("Header integer representation exceeds Int64.");return value;
    }
    private static void NonnegativeInteger(JsonElement n) { Require(Integer(n)>=0 && !NegativeNonzero(n),"Negative header count."); }
    private static void Walk(JsonElement value,ref int nodes)
    {
        if(++nodes>MaximumNodes)throw new UnsupportedHeader("Header node budget.");
        if(value.ValueKind==JsonValueKind.Object)
        { var names=new HashSet<string>(StringComparer.Ordinal);foreach(var p in value.EnumerateObject()){Require(names.Add(p.Name),"Duplicate header property.");_ = Utf8.GetByteCount(p.Name);Walk(p.Value,ref nodes);} }
        else if(value.ValueKind==JsonValueKind.Array)foreach(var child in value.EnumerateArray())Walk(child,ref nodes);
        else if(value.ValueKind==JsonValueKind.String)Text(value);
        else if(value.ValueKind==JsonValueKind.Number)Require(value.TryGetDouble(out var n)&&double.IsFinite(n),"Nonfinite header number.");
    }
    private sealed class UnsupportedHeader(string message) : Exception(message);
}
