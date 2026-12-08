using System.Globalization;
using System.Security.Cryptography;
using System.Text;
namespace Vela.Contracts;

public sealed record ResourceFileIdentity(string RelativePath, long ByteLength, string Sha256);
public sealed record ResourceFingerprint(string Sha256, int FileCount, long TotalBytes, IReadOnlyList<ResourceFileIdentity> Files);
public enum ResourceFingerprintPhase { Enumeration,Hashing }
public static class ResourceTreeFingerprint
{
    public const string HashRule = "orca-tree-sha256-v1";
    public static string HashFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }
    public static ResourceFingerprint Calculate(string directory, CancellationToken ct = default,Action<ResourceFingerprintPhase,bool>? diagnostics=null)
    {
        directory = Path.GetFullPath(directory);
        if (!Directory.Exists(directory)) throw new DirectoryNotFoundException("Engine resource directory missing.");
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Resource root cannot be a reparse point.");
        var stack = new Stack<string>(); stack.Push(directory);
        var paths = new List<(string Relative, string Full)>();
        diagnostics?.Invoke(ResourceFingerprintPhase.Enumeration,false);
        while (stack.TryPop(out var folder))
        {
            ct.ThrowIfCancellationRequested();
            foreach (var path in Directory.EnumerateFileSystemEntries(folder))
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Resource reparse points are unsupported.");
                if ((attributes & FileAttributes.Directory) != 0) { stack.Push(path); continue; }
                string relative = Path.GetRelativePath(directory, path).Replace(Path.DirectorySeparatorChar, '/');
                if (relative.IndexOfAny(['\t', '\r', '\n']) >= 0) throw new InvalidDataException("Invalid resource manifest path.");
                paths.Add((relative, path));
            }
        }
        diagnostics?.Invoke(ResourceFingerprintPhase.Enumeration,true);
        paths.Sort((a, b) => StringComparer.Ordinal.Compare(a.Relative, b.Relative));
        diagnostics?.Invoke(ResourceFingerprintPhase.Hashing,false);
        var files = new ResourceFileIdentity[paths.Count];
        using var tree = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long total = 0;
        for (int i = 0; i < paths.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var item = paths[i];
            using var stream = new FileStream(item.Full, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
            long length = stream.Length;
            string hash = Convert.ToHexStringLower(SHA256.HashData(stream));
            total = checked(total + length);
            files[i] = new(item.Relative, length, hash);
            string row = item.Relative + "\t" + length.ToString(CultureInfo.InvariantCulture) + "\t" + hash + "\n";
            tree.AppendData(Encoding.UTF8.GetBytes(row));
        }
        var result=new ResourceFingerprint(Convert.ToHexStringLower(tree.GetHashAndReset()), paths.Count, total, Array.AsReadOnly(files));
        diagnostics?.Invoke(ResourceFingerprintPhase.Hashing,true);
        return result;
    }
}
