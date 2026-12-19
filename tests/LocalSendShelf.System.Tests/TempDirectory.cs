using System.IO;

namespace LocalSendShelf.System.Tests;

internal sealed class TempDirectory : IDisposable
{
    public string Root { get; } = Directory.CreateTempSubdirectory("LocalSendShelf-").FullName;
    public string FilePath(string name) => Path.Combine(Root, name);

    public string CreateFile(string name)
    {
        var path = FilePath(name);
        File.WriteAllBytes(path, [1, 2, 3]);
        return path;
    }

    public void Dispose() => Directory.Delete(Root, recursive: true);
}
