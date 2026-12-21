using Daunloader.Infrastructure;

namespace Daunloader.Tests;

internal sealed class TestDirectory : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("daunloader-");
    public UserPaths Paths => new(directory.FullName);
    public void Dispose() => directory.Delete(recursive: true);
}
