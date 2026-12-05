using System.Net;
using System.Text.Json;
using AiAgent.Integrations;

static class ShoppingChecks
{
    public static async Task Run(Action<bool, string> check, bool live)
    {
        var now = DateTimeOffset.UtcNow;
        var body = """{"resources":{"results":{"products":[{"title":"Mouse","url":"/products/mouse?q=x","price_min":"2.50","price_max":"5.00","available":true},{"title":"Bad link","url":"https://evil.example/steal","price":"1"},{"title":"Unknown","url":"/products/unknown","price":"not-confirmed"}]}}}""";
        var offers = ShopifyProductSource.Parse(body, new("https://store.example"), "one", "GBP", now);
        check(offers.Count == 2 && offers[0].PriceFrom == 2.50m && offers[0].PriceTo == 5m, "shop prices normalized as decimal variant range");
        check(offers[0].Url == "https://store.example/products/mouse" && offers[1].PriceFrom is null, "unsafe links removed and unknown price preserved");
        var search = new ShoppingSearch([new Source("one", offers), new Source("two", [offers[0] with { Store = "two", PriceFrom = 1m }]), new Source("down", null)]);
        var json = JsonSerializer.SerializeToElement(await search.SearchAsync("mouse", "GBP", 3, default));
        check(json.GetProperty("offers")[0].GetProperty("offer").GetProperty("Store").GetString() == "two", "same-currency offers sorted by price");
        check(json.GetProperty("sources")[2].GetProperty("status").GetString() == "unavailable_or_rate_limited", "one failed seller does not discard other offers");
        check(JsonSerializer.Serialize(await search.SearchAsync("mouse", "RUB", 3000, default)).Contains("currency_mismatch_no_conversion"), "no invented exchange rate or RUB price");
        var requests = 0;
        using var fake = new HttpClient(new TestHandler((r, _) =>
        { requests++; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(r.RequestUri!.AbsolutePath == "/cart.js" ? "{\"currency\":\"GBP\"}" : body) }); }));
        var provider = new ShopifyProductSource(fake, "one", new("https://store.example"), TimeProvider.System);
        await provider.SearchAsync("mouse", default); await provider.SearchAsync("mouse", default);
        check(requests == 2, "source results cached, no repeated scraping");
        try { await provider.SearchAsync("keyboard", default); throw new Exception("rate limit bypassed"); }
        catch (IntegrationException) { check(true, "per-source request rate bounded"); }
        if (!live) { Console.WriteLine("SKIP historical Shopify adapters: pass --live-legacy-shopping"); return; }
        using var publicHttp = PublicHttp.CreateClient();
        foreach (var (name, url) in new[] { ("Pimoroni", "https://shop.pimoroni.com/"), ("The Pi Hut", "https://thepihut.com/") })
        {
            var actual = await new ShopifyProductSource(publicHttp, name, new(url), TimeProvider.System).SearchAsync("mouse", default);
            check(actual.Count > 0 && actual.Any(o => o.PriceFrom > 0 && o.Currency is not null), "LIVE public API: " + name);
            Console.WriteLine($"LIVE {name}: {actual.Count} offers; currency {actual[0].Currency}; checked {actual[0].CheckedAt:O}");
        }
    }
    private sealed class Source(string name, IReadOnlyList<ProductOffer>? offers) : IProductSource
    { public string Name => name; public Task<IReadOnlyList<ProductOffer>> SearchAsync(string query, CancellationToken ct) => offers is null ? throw new HttpRequestException("private error") : Task.FromResult(offers); }
    private sealed class TestHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken); }
}
