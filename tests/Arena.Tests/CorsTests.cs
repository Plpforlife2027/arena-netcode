using System.Net;

namespace Arena.Tests;

/// <summary>Which websites a browser lets read the web service's answers.</summary>
[Collection(RealNetworkCollection.Name)]
public class CorsTests : IDisposable
{
    private const string Site = "http://localhost:5173";
    private readonly ApiFactory _api = new();

    public void Dispose() => _api.Dispose();

    private async Task<HttpResponseMessage> Send(HttpMethod method, string path, string origin, string? preflightFor = null)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Add("Origin", origin);
        if (preflightFor != null)
            request.Headers.Add("Access-Control-Request-Method", preflightFor);
        return await _api.CreateClient().SendAsync(request);
    }

    private static string? AllowedOrigin(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Access-Control-Allow-Origin", out var values) ? values.Single() : null;

    [Theory]
    [InlineData("/leaderboard")]
    [InlineData("/matches")]
    public async Task TheStatsSite_MayRead(string path)
    {
        var response = await Send(HttpMethod.Get, path, Site);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(Site, AllowedOrigin(response));
    }

    [Fact]
    public async Task OtherSites_AreNotAllowed()
    {
        var response = await Send(HttpMethod.Get, "/leaderboard", "https://evil.example");
        Assert.Null(AllowedOrigin(response)); // The browser hides the answer from that site.
    }

    [Fact]
    public async Task EvenTheStatsSite_MayNotPost()
    {
        // Before a POST from a web page, the browser asks first ("preflight").
        var preflight = await Send(HttpMethod.Options, "/accounts", Site, preflightFor: "POST");
        Assert.False(preflight.Headers.TryGetValues("Access-Control-Allow-Methods", out var methods) && methods.Any(m => m.Contains("POST")));
    }

    [Fact]
    public async Task OtherAddresses_CanBeAllowed_InSettings()
    {
        using var api = new ApiFactory(extraSettings: new() { ["Cors:AllowedOrigins:0"] = "https://stats.example.com" });
        var request = new HttpRequestMessage(HttpMethod.Get, "/leaderboard");
        request.Headers.Add("Origin", "https://stats.example.com");
        Assert.Equal("https://stats.example.com", AllowedOrigin(await api.CreateClient().SendAsync(request)));
    }
}
