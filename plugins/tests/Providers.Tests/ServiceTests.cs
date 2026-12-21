using System.Net;
using System.Text;
using Daunloader.PluginContracts;

namespace Providers.Tests;

public sealed partial class ServiceTests
{
    private sealed class Stub(Func<HttpRequestMessage, string, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var text = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            return reply(request, text);
        }
    }

    private static HttpResponseMessage Json(string value) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(value, Encoding.UTF8, "application/json")
    };

    [Fact]
    public async Task GateSeparatesStartsAcrossConcurrentCallsAndRetriesThrottling()
    {
        var times = new List<long>();
        using var http = new HttpClient(new Stub((_, _) =>
        {
            lock (times)
            {
                times.Add(Environment.TickCount64);
                return times.Count == 1 ? new(HttpStatusCode.TooManyRequests) : Json("[]");
            }
        }));
        static HttpRequestMessage Create() => new(HttpMethod.Get, "https://example.invalid/");
        var gate = new RequestGate();
        async Task Call(bool suggestion)
        {
            using var result = await gate.SendAsync(http, Create, suggestion, TestContext.Current.CancellationToken);
            Assert.True(result.IsSuccessStatusCode);
        }
        await Task.WhenAll(Call(true), Call(false), Call(false), Call(true));
        Assert.Equal(5, times.Count);
        Assert.True(times[1] - times[0] >= 950);
        Assert.True(times[^1] - times[0] >= 1000);
    }
}
