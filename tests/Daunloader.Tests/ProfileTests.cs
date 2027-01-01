// Review updates must never open the production profile or its credential namespace.
using Daunloader.Infrastructure;

namespace Daunloader.Tests;

public sealed class ProfileTests
{
    [Fact]
    public void ReviewBuildsKeepStateCacheAndSecretsSeparate()
    {
        var live = UserPaths.Current();
        var review = UserPaths.Current(review: true);
        Assert.Equal("Daunloader", Path.GetFileName(live.Root));
        Assert.Equal("Daunloader-Review", Path.GetFileName(review.Root));
        Assert.NotEqual(live.Database, review.Database);
        Assert.NotEqual(live.Plugins, review.Plugins);
        Assert.NotEqual(live.Cache, review.Cache);
        Assert.NotEqual(live.CredentialScope, review.CredentialScope);
        Assert.False(review.CredentialScope.StartsWith(live.CredentialScope + "/", StringComparison.Ordinal));
    }
}
