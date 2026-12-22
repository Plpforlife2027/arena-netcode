using System.Net;
using Microsoft.AspNetCore.Http;

namespace Arena.Tests;

/// <summary>
/// Online, every request reaches the web service through the HTTPS proxy, which
/// says who the visitor is (X-Forwarded-For). Only the proxy may be believed.
/// </summary>
[Collection(RealNetworkCollection.Name)]
public sealed class ProxyTests : IDisposable
{
    private const string Proxy = "172.30.0.2";
    private const int Limit = 3;
    private readonly ApiFactory _api = new(requestsPerMinute: Limit, extraSettings: new() { ["Proxy:Address"] = Proxy });

    public void Dispose() => _api.Dispose();

    /// <summary>Sends an empty log-in from this address; true if the rate limit stopped it.</summary>
    private async Task<bool> IsLimited(string from, string? forwardedFor)
    {
        var context = await _api.Server.SendAsync(c =>
        {
            c.Connection.RemoteIpAddress = IPAddress.Parse(from);
            c.Request.Method = "POST";
            c.Request.Path = "/sessions";
            c.Request.ContentType = "application/json";
            if (forwardedFor is not null)
                c.Request.Headers["X-Forwarded-For"] = forwardedFor;
        });
        return context.Response.StatusCode == StatusCodes.Status429TooManyRequests;
    }

    [Fact]
    public async Task EachVisitorBehindTheProxy_HasTheirOwnLimit()
    {
        for (int i = 0; i < Limit; i++)
            Assert.False(await IsLimited(Proxy, "203.0.113.1"));

        Assert.True(await IsLimited(Proxy, "203.0.113.1"));
        Assert.False(await IsLimited(Proxy, "203.0.113.2"));
    }

    [Fact]
    public async Task AnyoneElse_CannotPretendToBeSomeoneNewEachTime()
    {
        for (int i = 0; i < Limit; i++)
            Assert.False(await IsLimited("198.51.100.7", $"203.0.113.{i}"));

        Assert.True(await IsLimited("198.51.100.7", "203.0.113.99"));
    }

    [Fact]
    public async Task OnlyTheAddressTheProxyAddedCounts()
    {
        // A visitor can send the header too; the proxy's own entry is the last one.
        for (int i = 0; i < Limit; i++)
            Assert.False(await IsLimited(Proxy, $"10.0.0.{i}, 203.0.113.1"));

        Assert.True(await IsLimited(Proxy, "10.0.0.99, 203.0.113.1"));
    }
}
