using Daunloader.Infrastructure;

namespace Daunloader.Tests;

public sealed class ExtractionBudgetTests
{
    [Fact]
    public void LargeArchivesCanExceed128GiBWithinAvailableSpace()
    {
        const long gib = 1L << 30;
        Assert.Equal(32 * gib, ArchiveExtractor.Budget(500 * gib, false));
        Assert.Equal(499 * gib, ArchiveExtractor.Budget(500 * gib, true));
        Assert.Equal(gib, ArchiveExtractor.Budget(2 * gib, false));
        Assert.Throws<IOException>(() => ArchiveExtractor.Budget(gib, true));
        Assert.Throws<IOException>(() => ArchiveExtractor.Budget(null, true));
    }
}
