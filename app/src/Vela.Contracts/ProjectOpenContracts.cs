namespace Vela.Contracts;

public enum ProjectOpenIntent { OpenProject, ImportGeometry, ReopenOriginal }
public enum ProjectOpenOrigin { Menu, DragDrop, RecentFile, FileAssociation, CommandLine }
public enum ProjectInputKind { NativeFile, Geometry3Mf, DeclaredU1Project, ForeignPrinterProject, OtherProject }
public sealed record ProjectOpenRequest(Guid SessionId, Guid RequestId, long ExpectedRevision, string SourcePath,
    ProjectOpenIntent Intent = ProjectOpenIntent.OpenProject, ProjectOpenOrigin Origin = ProjectOpenOrigin.Menu,
    bool EnableU1Conversion = true);
public sealed record ProjectPipelineIdentity(Guid SessionId, Guid RequestId, long SceneRevision, string SourceSha256);
public sealed record ArchiveEntryManifest(string Path, long Length, long CompressedLength, uint Crc32, string Sha256, bool IsDirectory);
public sealed record ProjectInputMetadata(ProjectInputKind Kind, string? DeclaredPrinterModel = null,
    bool HasTrailingSettingsContent = false);

/// <summary>Explicit portable input budgets; these are limits, not performance promises.</summary>
public sealed record ProjectInputLimits(long MaximumFileBytes = 8L << 30, int MaximumEntries = 10000,
    long MaximumEntryBytes = 2L << 30, long MaximumExpandedBytes = 4L << 30,
    long MaximumCentralDirectoryBytes = 16L << 20, long RatioCheckMinimumBytes = 10L << 20,
    double MaximumCompressionRatio = 100, int MaximumSettingsBytes = 4 << 20);
