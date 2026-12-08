using System.IO;

namespace SlicerNet.Core.Support;

/// <summary>
/// The support table data file embedded in the engine. It is generated from the specs by scripts/gen-support-table.py and never
/// edited by hand; the engine reads only the embedded copy, never a file at run time.
/// </summary>
public static class SupportTableResource
{
    public const string ResourceName = "SlicerNet.Core.Support.support_table.json";

    /// <summary>The canonical bytes as embedded (their SHA-256 is <c>support.table_sha256</c>).</summary>
    public static byte[] ReadBytes()
    {
        using Stream? s = typeof(SupportTableResource).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidDataException("embedded resource missing: " + ResourceName);
        using var m = new MemoryStream();
        s.CopyTo(m);
        return m.ToArray();
    }
}
