namespace Vela.Application;

public sealed partial class SceneDocument
{
    /// <summary>"New project": an empty, untitled, unmodified scene with no undo history. The configuration and, in model mode, the
    /// selected presets stay; an opened complete project leaves its configuration but no preset selection.</summary>
    internal void NewProject()
    {
        lock(sync)
        {
            var presets=current.ProjectAuthority is null?current.Presets:null;
            var nextRevision=checked(revision+1);var nextLocation=checked(locationGeneration+1);
            current=new(null,current.ConfigurationJson,Presets:presets,ContentKey:Guid.NewGuid(),PresetBaselineJson:current.PresetBaselineJson,Lineage:Guid.NewGuid());
            undo.Clear();redo.Clear();revision=nextRevision;loadGeneration++;
            savedLocation=null;savedContentKey=current.ContentKey;savedInputSha256=null;savedInputPath=null;locationGeneration=nextLocation;
            assemblyUnsaved=false;assemblyEdited=false;
        }
    }
}
