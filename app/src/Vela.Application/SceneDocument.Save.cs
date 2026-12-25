using Vela.Contracts;
namespace Vela.Application;

public sealed partial class SceneDocument
{
    private string? savedLocation,savedInputSha256,savedInputPath;
    private Guid savedContentKey;
    private long locationGeneration;
    public ProjectSaveState SaveState
    {get{lock(sync)return new(savedLocation??current.ProjectPath,locationGeneration,current.ContentKey,
        savedContentKey,savedInputSha256,savedInputPath,!current.Transforms.IsEmpty,assemblyUnsaved);}}
    // The caller has already validated/reopened the staged bytes and owns the
    // input lease. All parsing/allocation happens before the disk commit boundary.
    internal bool TryCommitSave(long expectedRevision,Guid expectedContentKey,long expectedLocationGeneration,
        string location,string digest,string ownedInputPath,Action publish)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(location);
        ArgumentException.ThrowIfNullOrWhiteSpace(ownedInputPath);
        ArgumentNullException.ThrowIfNull(publish);
        if(!ProjectWorkerProtocol.ValidDigest(digest)||expectedContentKey==Guid.Empty)throw new ArgumentException("Invalid saved content identity.");
        var nextGeneration=checked(expectedLocationGeneration+1);
        lock(sync)
        {
            // The file holds the confirmed scene: with moves still pending it is not what is shown.
            if(revision!=expectedRevision||current.ContentKey!=expectedContentKey||locationGeneration!=expectedLocationGeneration||!current.Transforms.IsEmpty)return false;
            publish();
            savedLocation=location;savedContentKey=expectedContentKey;savedInputSha256=digest;savedInputPath=ownedInputPath;locationGeneration=nextGeneration;
            // The file holds the assembly model too (EditorSession puts the one the user last saw back before the save).
            assemblyUnsaved=false;
            return true;
        }
    }
    /// <summary>Moves the save location to <paramref name="location"/> without writing anything (another tab of the same file takes
    /// it over; this one keeps its content under a fresh copy of the file). Same rules as a save commit: only from
    /// <paramref name="expectedLocationGeneration"/>, and the generation moves on. Content and saved state stay.</summary>
    internal bool TryRelocate(long expectedLocationGeneration,string location)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(location);
        var nextGeneration=checked(expectedLocationGeneration+1);
        lock(sync)
        {
            if(locationGeneration!=expectedLocationGeneration)return false;
            savedLocation=location;locationGeneration=nextGeneration;
            return true;
        }
    }
}
