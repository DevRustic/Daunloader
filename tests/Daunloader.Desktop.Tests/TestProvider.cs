using System.Globalization;
using Daunloader.Core;
using Daunloader.Infrastructure;
using Daunloader.PluginContracts;

namespace Daunloader.Desktop.Tests;

internal class TestProvider : IGameProvider
{
    private readonly GameCatalog fixture = TestGames.Create(ReleaseCoverage.WeekStart(
        DateOnly.FromDateTime(DateTime.Today), CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek));
    public string Id => "fixture";
    public string IdPrefix => "igdb";
    public IReadOnlyList<PluginSetting> Settings => [];
    public string? Validate(IReadOnlyDictionary<string, string> values) => null;
    public void Configure(IReadOnlyDictionary<string, string> values) { }
    public Task TestAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task<IReadOnlyList<Game>> SearchAsync(string query, bool suggestions, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<Game>>(fixture.Search(query).ToArray());
    public virtual Task<Game?> DetailsAsync(uint id, bool steam, CancellationToken cancellationToken) => Task.FromResult(fixture.Find(id));
    public Task<IReadOnlyList<Game>> PopularAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<Game>>(fixture.Popular.ToArray());
    public virtual Task<IReadOnlyList<Game>> WeekAsync(DateOnly start, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<Game>>(fixture.Week(start).ToArray());
}
