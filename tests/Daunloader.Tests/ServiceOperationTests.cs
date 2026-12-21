// Exercises both ends of a typed operation using an offline service.
using Daunloader.PluginContracts;

namespace Daunloader.Tests;

public sealed class ServiceOperationTests
{
    private sealed record Question(string Title, int Year);
    private sealed record Reply(string Label);

    private static readonly ServiceOperation<Question, Reply> Format = new("org.example.caption", "format");

    private sealed class Captions : PluginService
    {
        internal Captions() : base(Format.ServiceId)
        {
            Register(Format, (query, _) => Task.FromResult(new Reply($"{query.Title} ({query.Year})")));
        }
    }

    private sealed class LocalBus(IPluginService service) : IPluginServices
    {
        public bool Available(string id) => service.Id == id;
        public Task<string> CallAsync(string id, string operation, string text, CancellationToken cancellationToken) =>
            service.InvokeAsync(operation, text, cancellationToken);
    }

    [Fact]
    public async Task CallsAreTypedAndServiceErrorsRemainStructured()
    {
        var service = new Captions();
        var bus = new LocalBus(service);
        var token = TestContext.Current.CancellationToken;
        var question = new Question("Orbit", 2026);
        Assert.Equal("Orbit (2026)", (await Format.CallAsync(bus, question, token)).Label);
        var absent = Format with { ServiceId = "org.example.missing" };
        var unknown = Format with { Name = "unregistered" };
        var missing = await Assert.ThrowsAsync<PluginFailureException>(() => absent.CallAsync(bus, question, token));
        Assert.Equal(PluginFailure.DependencyUnavailable, missing.Reason);
        var badName = await Assert.ThrowsAsync<PluginFailureException>(() => unknown.CallAsync(bus, question, token));
        Assert.Equal(PluginFailure.NotFound, badName.Reason);
        foreach (var malformed in new[] { "null", "{}", "{invalid", new string('x', 65537) })
        {
            var error = await Assert.ThrowsAsync<PluginFailureException>(() => service.InvokeAsync("format", malformed, token));
            Assert.Equal(PluginFailure.InvalidResponse, error.Reason);
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Format.CallAsync(bus, question, new CancellationToken(true)));
    }
}
