using Daunloader.Core;
using Daunloader.Infrastructure;

namespace Daunloader.Tests;

public sealed class TorrentTests
{
    [Theory]
    [InlineData("urn:btih:1234567890abcdef1234567890ABCDEF12345678")]
    [InlineData("urn:btih:ABCDEFGHIJKLMNOPQRSTUVWXYZ234567")]
    [InlineData("urn%3Abtih%3AABCDEFGHIJKLMNOPQRSTUVWXYZ234567")]
    [InlineData("urn:btmh:12200123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    [InlineData("urn:btih:ABCDEFGHIJKLMNOPQRSTUVWXYZ234567&xt=urn:btmh:12200123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    public void ValidTopicsPreserveTheOriginalLinkAndHideTrackerDetails(string topic)
    {
        var magnet = $"magnet:?dn=Review+File&xt={topic}&tr=https%3A%2F%2Fexample.invalid%2Fprivate";
        Assert.True(TorrentTarget.Recognizes(magnet));
        var parsed = Assert.IsType<TorrentTarget>(TorrentTarget.Parse(magnet));
        Assert.True(parsed.IsMagnet);
        Assert.Contains("Review File", parsed.Label);
        Assert.DoesNotContain("private", parsed.Label);
        var start = TorrentLauncher.StartInfo(parsed, null);
        Assert.Equal(magnet, start.FileName);
        Assert.True(start.UseShellExecute);
        Assert.Empty(start.ArgumentList);
    }

    [Theory]
    [InlineData("magnet:?xt=urn:btih:xyz")]
    [InlineData("magnet:?xt=urn:btih:ABCDEFGHIJKLMNOPQRSTUVWXYZ234568")]
    [InlineData("magnet:?xt=urn:btih:ABCDEFGHIJKLMNOPQRSTUVWXYZ234567&dn=%0A")]
    [InlineData("magnet:?xt=urn:btih:ABCDEFGHIJKLMNOPQRSTUVWXYZ234567&dn=\" --flag")]
    [InlineData("magnet:?xt=urn:btih:ABCDEFGHIJKLMNOPQRSTUVWXYZ234567&dn=%xx")]
    [InlineData("magnet:?dn=NoTopic")]
    [InlineData("magnet:?xt=urn:btmh:1220abc")]
    [InlineData("https://example.invalid/archive.torrent")]
    [InlineData(@"\\server\share\remote.torrent")]
    [InlineData("file://server/remote.torrent")]
    [InlineData("relative.torrent")]
    [InlineData("file:///tmp/not.torrent.exe")]
    public void InvalidInputCannotStartAnExternalProgram(string value) => Assert.Null(TorrentTarget.Parse(value));

    [Fact]
    public void PreferredClientReceivesExactlyOneArgumentAndMissingProgramsFail()
    {
        using var temp = new TestDirectory();
        var file = Path.Combine(temp.Paths.Root, "test & review.torrent");
        var client = Path.Combine(temp.Paths.Root, "client fixture.exe");
        File.WriteAllText(file, "fixture");
        var item = Assert.IsType<TorrentTarget>(TorrentTarget.Parse($"\"{file}\""));
        Assert.False(item.IsMagnet);
        Assert.Equal(file, TorrentTarget.Parse(new Uri(file).AbsoluteUri)?.Value);
        Assert.Throws<InvalidOperationException>(() => TorrentLauncher.StartInfo(item, client));
        File.WriteAllText(client, "fixture");
        var start = TorrentLauncher.StartInfo(item, client);
        Assert.False(start.UseShellExecute);
        Assert.Equal(client, start.FileName);
        Assert.Equal(file, Assert.Single(start.ArgumentList));
        File.Delete(file);
        Assert.Throws<FileNotFoundException>(() => TorrentLauncher.StartInfo(item, client));
    }
}
