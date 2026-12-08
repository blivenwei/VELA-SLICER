using Vela.Contracts;

namespace Vela.Application;

public sealed partial class ProjectSessionManager
{
    public string? GuideResourcesPath => GetGuideResourcesPath().Value;

    public KernelResult<string> GetGuideResourcesPath()
    {
        var path = options.ResourcesPath;
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            return new(ErrorCode.InvalidArgument, null, "Guide requires an absolute accepted Worker resource path.");
        try { return new(ErrorCode.Success, Path.GetFullPath(path)); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        { return new(ErrorCode.InvalidArgument, null, ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return new(ErrorCode.IoError, null, ex.Message); }
    }
}
