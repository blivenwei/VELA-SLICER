using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Vela.Contracts;
namespace Vela.Desktop.FirstRunParity;

/// <summary>Reads the original guide's own language table and files. No JavaScript is evaluated.</summary>
public sealed class FirstRunResourceCatalog
{
    private readonly Dictionary<string,Dictionary<string,string>> languages=new(StringComparer.Ordinal);
    public string ResourceRoot {get;}
    public IReadOnlyList<string> Languages {get;}
    public FirstRunResourceCatalog(string resourceRoot)
    {
        ResourceRoot=Path.GetFullPath(resourceRoot);
        var source=File.ReadAllText(Path.Combine(ResourceRoot,"web","data","text.js"));
        foreach(Match block in Regex.Matches(source,@"(?m)^\s*(?<locale>[A-Za-z_]+):\s*\{(?<body>.*?)^\s*\}",RegexOptions.Singleline))
        {
            var entries=new Dictionary<string,string>(StringComparer.Ordinal);
            foreach(Match entry in Regex.Matches(block.Groups["body"].Value,"(?m)^\\s*(?<key>[A-Za-z0-9_]+):\\s*(?<value>\"(?:\\\\.|[^\"\\\\])*\")\\s*,?\\s*$"))
                entries.Add(entry.Groups["key"].Value,JsonSerializer.Deserialize<string>(entry.Groups["value"].Value)!);
            if(!entries.ContainsKey("t1"))throw new InvalidDataException("Original guide language table is not supported.");
            languages.Add(block.Groups["locale"].Value,entries);
        }
        if(!languages.ContainsKey("en"))throw new InvalidDataException("Original guide English language table is missing.");
        Languages=Array.AsReadOnly(languages.Keys.ToArray());
    }
    // TranslatePage uses exact locale; an absent tid leaves that original DOM node unchanged.
    public string Text(string language,string tid,string originalMarkup)
    {
        language=FirstRunGuideLanguage.Resolve(language,Languages);
        var table=languages.TryGetValue(language,out var found)?found:languages["en"];
        return table.TryGetValue(tid,out var translated)?translated:originalMarkup;
    }
    public string PageText(int page,string language,string tid)
    {
        var html=File.ReadAllText(PagePath(page));
        var match=Regex.Match(html,"<(?<tag>[A-Za-z0-9]+)\\b[^>]*\\btid=\""+Regex.Escape(tid)+"\"[^>]*>(?<body>.*?)</\\k<tag>>",RegexOptions.Singleline);
        return Text(language,tid,match.Success?match.Groups["body"].Value:"");
    }
    public static string Plain(string markup)=>WebUtility.HtmlDecode(Regex.Replace(Regex.Replace(markup,@"<br\s*/?>|</br>","\n",RegexOptions.IgnoreCase),"<[^>]+>",""));
    public string PagePath(int page)
    {
        if(page is not(0 or 1 or 11 or 3 or 21 or 22 or 23 or 24))throw new ArgumentOutOfRangeException(nameof(page));
        return Path.Combine(ResourceRoot,"web","guide",page.ToString(System.Globalization.CultureInfo.InvariantCulture),"index.html");
    }
    public Uri InitialUri(int page,string language)
    {
        _=PagePath(page);
        language=FirstRunGuideLanguage.Resolve(language,Languages);
        return new Uri(new Uri(PagePath(0)).AbsoluteUri+"?target="+page+"&lang="+Uri.EscapeDataString(language));
    }
    public bool IsTrustedGuideDocument(Uri uri)=>uri.IsAbsoluteUri&&uri.IsFile&&new[]{0,1,11,3,21,22,23,24}.Any(page=>
        Path.GetFullPath(uri.LocalPath).Equals(PagePath(page),OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal));
    public string AssetPath(string relativePath)
    {
        string path;
        if(Uri.TryCreate(relativePath,UriKind.Absolute,out var uri))
        {if(!uri.IsFile)throw new ArgumentException("Guide assets must be local files.",nameof(relativePath));path=Path.GetFullPath(uri.LocalPath);}
        else path=Path.GetFullPath(Path.Combine(ResourceRoot,relativePath));
        if(!path.StartsWith(ResourceRoot.TrimEnd(Path.DirectorySeparatorChar)+Path.DirectorySeparatorChar,OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal))
            throw new ArgumentException("Asset is outside the guide resource package.",nameof(relativePath));
        return path;
    }
    public KernelResult<string> TryAssetPath(string originalPath)
    {
        try{return new(ErrorCode.Success,AssetPath(originalPath));}
        catch(Exception ex) when(ex is ArgumentException or NotSupportedException){return new(ErrorCode.InvalidArgument,null,ex.Message);}
    }
}
