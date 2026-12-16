using System.Globalization;
using Vela.Contracts;
namespace Vela.Desktop.Cli;

/// <summary>An index list argument: "all", or indices and ranges separated by commas ("1,3,5-9"), each below the count; kept in the
/// order given, repeats dropped.</summary>
internal static class IndexList
{
    public static KernelResult<IReadOnlyList<int>> Parse(string text, int count, string name)
    {
        if (text.Trim() == "all")
            return count > 0 ? new(ErrorCode.Success, Enumerable.Range(0, count).ToArray()) : new(ErrorCode.InvalidArgument, null, name + ": there is nothing to list.");
        var result = new List<int>();
        foreach (var raw in text.Split(',', StringSplitOptions.TrimEntries))
        {
            if (raw.Length == 0) return new(ErrorCode.InvalidArgument, null, name + " has an empty entry.");
            var dash = raw.IndexOf('-', 1);
            int from, to;
            if (dash < 0)
            {
                if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out from)) return new(ErrorCode.InvalidArgument, null, name + ": " + raw + " is not an index.");
                to = from;
            }
            else if (!int.TryParse(raw[..dash], NumberStyles.None, CultureInfo.InvariantCulture, out from)
                || !int.TryParse(raw[(dash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out to) || to < from)
                return new(ErrorCode.InvalidArgument, null, name + ": " + raw + " is not a range A-B.");
            if (to >= count) return new(ErrorCode.InvalidArgument, null, name + ": " + to + " is beyond the last index " + (count - 1) + ".");
            for (var i = from; i <= to; i++) if (!result.Contains(i)) result.Add(i);
        }
        return new(ErrorCode.Success, result);
    }
}
