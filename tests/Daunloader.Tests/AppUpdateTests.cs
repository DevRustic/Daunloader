using System.Security.Cryptography;
using System.Text.Json;
using Daunloader.Infrastructure;

namespace Daunloader.Tests;

public sealed class AppUpdateTests : IDisposable
{
    private readonly TestDirectory temp = new();
    private readonly ECDsa signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly Version current = new(0, 3, 0);
    private SignedChannel Channel => new(temp.Paths.Root, signer.ExportSubjectPublicKeyInfo());
    private string Destination => Path.Combine(temp.Paths.Root, "stage");

    [Fact]
    public async Task ChecksReadOnlyMetadataAndStageOnlyAfterApproval()
    {
        var offered = Sign();
        Assert.Equal(offered, Channel.CheckForUpdate(current));
        Assert.Null(Channel.CheckForUpdate(new Version(0, 3, 1)));
        Assert.Null(Channel.CheckForUpdate(new Version(1, 0, 0)));
        var token = TestContext.Current.CancellationToken;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            Channel.StageAsync(offered, current, Destination, false, token));
        Assert.False(Directory.Exists(Destination));
        File.WriteAllBytes(Path.Combine(temp.Paths.Root, offered.FileName), [1, 2, 3]);
        var path = await Channel.StageAsync(offered, current, Destination, true, token);
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData("digest")]
    [InlineData("size")]
    [InlineData("version")]
    [InlineData("signature")]
    [InlineData("wrong-id")]
    public async Task ChangedOrInvalidUpdateLeavesStagedAndInstalledFilesUntouched(string problem)
    {
        var offered = Sign();
        Directory.CreateDirectory(Destination);
        var staged = Path.Combine(Destination, offered.FileName);
        File.WriteAllText(staged, "previous");
        File.WriteAllBytes(Path.Combine(temp.Paths.Root, offered.FileName), problem == "size" ? [1] : [3, 2, 1]);
        switch (problem)
        {
            case "version":
                Sign("0.3.2");
                break;
            case "wrong-id":
                Sign(id: "Other");
                break;
            case "signature":
                File.AppendAllText(Path.Combine(temp.Paths.Root, "app.json"), " ");
                break;
        }

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Channel.StageAsync(offered, current, Destination, true, TestContext.Current.CancellationToken));
        Assert.Equal("previous", File.ReadAllText(Assert.Single(Directory.GetFiles(Destination))));
    }

    [Fact]
    public async Task CancellationStopsBeforeStaging()
    {
        var offered = Sign();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Channel.StageAsync(offered, current, Destination, true, new CancellationToken(true)));
        Assert.False(Directory.Exists(Destination));
    }

    [Fact]
    public async Task GitHubChecksOnlySignedMetadataUntilApprovalAndRejectsChangedFiles()
    {
        var offered = Sign();
        var handler = new ReleaseHandler(temp.Paths.Root);
        using var client = new HttpClient(handler);
        var channel = new GitHubAppChannel(client, "https://github.com/example/fixture", signer.ExportSubjectPublicKeyInfo());
        var token = TestContext.Current.CancellationToken;
        Assert.Equal(offered, await channel.CheckAsync(current, token));
        Assert.Equal(["app.json", "app.json.sig"], handler.Names);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => channel.StageAsync(offered, current, Destination, false, token));
        Assert.Equal(2, handler.Names.Count);
        var asset = Path.Combine(temp.Paths.Root, offered.FileName);
        File.WriteAllBytes(asset, [1, 2, 3, 4]);
        await Assert.ThrowsAsync<InvalidDataException>(() => channel.StageAsync(offered, current, Destination, true, token));
        Assert.Empty(Directory.GetFiles(Destination));
        File.WriteAllBytes(asset, [3, 2, 1]);
        await Assert.ThrowsAsync<InvalidDataException>(() => channel.StageAsync(offered, current, Destination, true, token));
        File.WriteAllBytes(asset, [1, 2, 3]);
        var result = await channel.StageAsync(offered, current, Destination, true, token);
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(result));
        Sign("0.3.2");
        await Assert.ThrowsAsync<InvalidDataException>(() => channel.StageAsync(offered, current, Destination, true, token));
        File.WriteAllBytes(Path.Combine(temp.Paths.Root, "app.json.sig"), [0]);
        await Assert.ThrowsAsync<InvalidDataException>(() => channel.CheckAsync(current, token));
        Assert.Throws<ArgumentException>(() => new GitHubAppChannel(client, "https://github.com.evil.invalid/owner/app", []));
    }

    [Theory]
    [InlineData(AppPackage.AppImage, "Daunloader.Linux.AppImage", "app-linux-x64-appimage.json", "Daunloader-0.3.1-x86_64.AppImage")]
    [InlineData(AppPackage.Debian, "Daunloader.Linux.Debian", "app-linux-x64-deb.json", "daunloader_0.3.1_amd64.deb")]
    public async Task LinuxUpdatesRequireMatchingSignedPackages(AppPackage package, string id, string manifest, string name)
    {
        var handler = new ReleaseHandler(temp.Paths.Root);
        using var client = new HttpClient(handler);
        var channel = new GitHubAppChannel(client, "https://github.com/example/fixture", signer.ExportSubjectPublicKeyInfo(), package);
        var token = TestContext.Current.CancellationToken;
        Sign(file: manifest);
        await Assert.ThrowsAsync<InvalidDataException>(() => channel.CheckAsync(current, token));
        Assert.Equal([manifest, manifest + ".sig"], handler.Names);
        var release = Sign(id: id, file: manifest);
        Assert.Equal(name, release.FileName);
        Assert.Equal(release, await channel.CheckAsync(current, token));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => channel.StageAsync(release, current, Destination, false, token));
        File.WriteAllBytes(Path.Combine(temp.Paths.Root, name), [1, 2, 3]);
        Assert.Equal(Path.Combine(Destination, name), await channel.StageAsync(release, current, Destination, true, token));
    }

    private sealed class ReleaseHandler(string directory) : HttpMessageHandler
    {
        public List<string> Names { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (uri.Host == "api.github.com")
            {
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("""[{"tag_name":"plugins-v7.0.0","draft":false,"prerelease":false},{"tag_name":"app-v8.0.0","draft":true,"prerelease":false},{"tag_name":"app-v0.3.1","draft":false,"prerelease":false}]""")
                });
            }
            Assert.StartsWith("https://github.com/example/fixture/releases/download/app-v0.3.1/", uri.AbsoluteUri, StringComparison.Ordinal);
            var name = uri.Segments[^1];
            Names.Add(name);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(File.ReadAllBytes(Path.Combine(directory, name)))
            });
        }
    }

    private AppRelease Sign(string version = "0.3.1", string id = "Daunloader", string file = "app.json")
    {
        var release = new AppRelease(id, version, "Local notes", Convert.ToHexString(SHA256.HashData(new byte[] { 1, 2, 3 })), 3);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(release, JsonSerializerOptions.Web);
        var path = Path.Combine(temp.Paths.Root, file);
        File.WriteAllBytes(path, bytes);
        File.WriteAllBytes(path + ".sig", signer.SignData(bytes, HashAlgorithmName.SHA256));
        return release;
    }

    public void Dispose()
    {
        signer.Dispose();
        temp.Dispose();
    }
}
