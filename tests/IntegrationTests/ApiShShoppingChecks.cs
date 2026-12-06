using System.Net;
using System.Text.Json;
using AiAgent.Integrations;

static class ApiShShoppingChecks
{
    public static async Task Run(Action<bool, string> check, bool live)
    {
        var body = """{"success":true,"products":[{"title":"Example headphones","link":"https://www.ozon.ru/product/example-123/","price":3490,"old_price":4990,"available":true,"color":"black"},{"name":"Unsafe","url":"https://evil.example/item","price":1}]}""";
        using var http = new HttpClient(new Handler((request, _) =>
        {
            check(request.Headers.TryGetValues("x-api-key", out var key) && key.Single() == "synthetic-key", "API.SH key sent only as request header");
            check(request.RequestUri!.Host == "api.api.sh" && request.RequestUri.AbsolutePath == "/ozon/v1/search" && request.RequestUri.Query.Contains("q=headphones"), "API.SH request uses documented Ozon search endpoint");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }));
        var source = new ApiShMarketplaceSource(http, "ozon", "Ozon", "synthetic-key", TimeProvider.System);
        var offers = await source.SearchAsync("headphones", default);
        check(offers.Count == 1 && offers[0].PriceFrom == 3490m && offers[0].Currency == "RUB" && offers[0].SomeVariantAvailable == true, "API.SH result normalized and unsafe URL discarded");
        check(offers[0].Verification == "apish_api_public_catalog" && offers[0].PriceCondition is not null, "API.SH provenance and discount condition preserved");
        var parsed = ApiShMarketplaceSource.Parse(JsonSerializer.Deserialize<JsonElement>("""{"data":{"products":[{"name":"WB item","url":"https://www.wildberries.ru/catalog/123/detail.aspx","price":"1000","in_stock":true}]}}"""), "Wildberries", DateTimeOffset.UtcNow);
        check(parsed.Count == 1 && parsed[0].PriceFrom == 1000m, "nested API.SH product response supported");
        var attempts = 0;
        using var retryHttp = new HttpClient(new Handler((request, _) =>
        {
            attempts++;
            if (attempts == 1)
            {
                var unavailable = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                unavailable.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero);
                return Task.FromResult(unavailable);
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }));
        var retried = await new ApiShMarketplaceSource(retryHttp, "wildberries", "Wildberries", "synthetic-key", TimeProvider.System).SearchAsync("headphones", default);
        check(attempts == 2 && retried.Count == 0, "temporary Wildberries provider failure is retried without accepting Ozon links");
        using var noKeyHttp = new HttpClient(new Handler((_, _) => throw new InvalidOperationException("HTTP must not be called")));
        try { await new ApiShMarketplaceSource(noKeyHttp, "ozon", "Ozon", "", TimeProvider.System).SearchAsync("headphones", default); throw new Exception("missing API key accepted"); }
        catch (IntegrationException) { check(true, "missing API.SH key fails before HTTP"); }
        if (!live) { Console.WriteLine("SKIP live API.SH marketplaces: pass --live-apish-shopping"); return; }
        var liveKey = Environment.GetEnvironmentVariable("APISH_API_KEY");
        if (string.IsNullOrWhiteSpace(liveKey)) { Console.WriteLine("SKIP live API.SH marketplaces: APISH_API_KEY is not set"); return; }
        using var liveHttp = new HttpClient();
        foreach (var (id, name) in new[] { ("ozon", "Ozon"), ("wildberries", "Wildberries") })
        {
            var liveOffers = await new ApiShMarketplaceSource(liveHttp, id, name, liveKey, TimeProvider.System).SearchAsync("беспроводные наушники", default);
            check(liveOffers.Count > 0 && liveOffers.All(o => o.Currency == "RUB" && o.Url.StartsWith("https://", StringComparison.Ordinal)), "LIVE API.SH " + name + " search");
        }
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken); }
}
