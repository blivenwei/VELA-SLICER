using System.Security.Cryptography;
namespace Vela.Application.FullSave;

/// <summary>Reference-counted immutable saved bytes. Document must retain a lease before result disposal.</summary>
public sealed class FullSaveOwnedInput : IDisposable
{
    private sealed class Owner(string path,string sha256,long length,FileStream guard)
    {
        internal readonly object Gate=new();internal int References=1;
        internal readonly string Path=path,Sha256=sha256;internal readonly long Length=length;
        internal FileStream? Guard=guard;
    }
    private readonly Owner owner;
    private int disposed;
    public string Path=>owner.Path;
    public string Sha256=>owner.Sha256;
    public long Length=>owner.Length;
    public bool IsDisposed=>Volatile.Read(ref disposed)!=0;
    private FullSaveOwnedInput(Owner owner)=>this.owner=owner;
    internal static async Task<FullSaveOwnedInput> CreateAsync(string source,long maximumBytes,CancellationToken ct)
    {
        var path=Vela.Contracts.AppTemp.NewFilePath("vela-fullsave-", ".3mf");
        try
        {
            long length;
            await using(var input=new FileStream(source,FileMode.Open,FileAccess.Read,FileShare.Read,65536,FileOptions.Asynchronous))
            await using(var output=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,FileOptions.Asynchronous))
            {
                if(input.Length>maximumBytes)throw new InvalidDataException("Saved input exceeds byte budget.");
                length=input.Length;await input.CopyToAsync(output,65536,ct);await output.FlushAsync(ct);
                if(input.Length!=length||output.Length!=length)throw new InvalidDataException("Saved bytes changed while preparing immutable input.");
            }
            var guard=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
            try{var digest=Convert.ToHexStringLower(await SHA256.HashDataAsync(guard,ct));guard.Position=0;return new(new Owner(path,digest,length,guard));}
            catch{guard.Dispose();throw;}
        }
        catch{if(File.Exists(path))File.Delete(path);throw;}
    }
    public FullSaveOwnedInput Retain()
    {
        lock(owner.Gate){ObjectDisposedException.ThrowIf(IsDisposed||owner.References==0,this);var result=new FullSaveOwnedInput(owner);owner.References=checked(owner.References+1);return result;}
    }
    public void Dispose()
    {
        if(Interlocked.Exchange(ref disposed,1)!=0)return;
        lock(owner.Gate)
        {
            if(--owner.References!=0)return;
            owner.Guard!.Dispose();owner.Guard=null;
            try{File.Delete(owner.Path);}catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){System.Diagnostics.Trace.WriteLine("Owned full-save input cleanup: "+ex.Message);}
        }
    }
}
