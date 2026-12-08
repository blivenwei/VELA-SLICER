using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Avalonia.Controls;
using Avalonia.Media;
namespace Vela.Desktop.FirstRunParity;
internal static class OriginalGuideIcons
{
    internal static Control Create(FirstRunResourceCatalog catalog,string icon,IBrush color)
    {
        if(icon is not("sidebar" or "search" or "layout-list" or "layout-compact" or "layout-cover"))throw new ArgumentOutOfRangeException(nameof(icon));
        var css=File.ReadAllText(catalog.AssetPath("web/include/global.css"));
        var match=Regex.Match(css,"--icon-"+Regex.Escape(icon)+@":\s*url\('data:image/svg\+xml;utf8,(?<svg>.*?)'\)",RegexOptions.Singleline);
        if(!match.Success)throw new InvalidDataException("Original guide icon is missing.");
        using var input=new StringReader(match.Groups["svg"].Value);
        using var reader=XmlReader.Create(input,new XmlReaderSettings{DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null,MaxCharactersInDocument=32*1024});
        var svg=XDocument.Load(reader);var canvas=new Canvas{Width=16,Height=16};
        foreach(var item in svg.Descendants().Where(x=>x.Name.LocalName=="path"))
        {
            var style=(string?)item.Attribute("style")??"";var outlined=style.Contains("fill:none",StringComparison.Ordinal);
            canvas.Children.Add(new Avalonia.Controls.Shapes.Path{Data=Geometry.Parse((string?)item.Attribute("d")??throw new InvalidDataException("Original icon path is missing.")),
                Fill=outlined?null:color,Stroke=outlined?color:null,StrokeThickness=outlined?1:0,StrokeLineCap=PenLineCap.Square});
        }
        return canvas;
    }
}
