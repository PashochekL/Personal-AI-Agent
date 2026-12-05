using System.Net;
using System.Text.Json;
using AiAgent.Integrations;

static class RussianShoppingChecks
{
    public static async Task Run(Action<bool, string> check, bool live)
    {
        var card = new Uri("https://www.wildberries.ru/catalog/123/detail.aspx");
        var now = DateTimeOffset.Parse("2026-12-05T00:00Z");
        const string html = """<script type="application/ld+json">{"@type":"Product","name":"Мышь M185","sku":"grey","color":"серый","offers":{"@type":"Offer","price":"1499.90","priceCurrency":"RUB","availability":"https://schema.org/InStock"}}</script>""";
        var parsed = RussianMarketplaceSource.Parse(html, card, "Wildberries", now).Single();
        check(parsed.PriceFrom == 1499.90m && parsed.Currency == "RUB" && parsed.SomeVariantAvailable == true && parsed.Variant!.Contains("серый"), "Russian card preserves verified RUB price, variant, availability and check time");
        check(RussianMarketplaceSource.Parse(html + " с Ozon картой", card, "Wildberries", now).Single().PriceCondition is not null, "bank-card/subscription price conditions flagged separately");
        check(RussianMarketplaceSource.Parse(html.Replace("RUB", "USD"), card, "Wildberries", now).Count == 0, "foreign currency never invented as RUB");
        check(RussianMarketplaceSource.Parse(html.Replace("1499.90", "unknown"), card, "Wildberries", now).Count == 0, "unconfirmed card price omitted");
        check(RussianMarketplaceSource.Parse("<script type='application/ld+json'>{\"@type\":\"BreadcrumbList\",\"price\":99}</script>", card, "Wildberries", now).Count == 0, "breadcrumbs and unrelated numbers cannot become prices");
        check(RussianMarketplaceSource.Parse(html.Replace("\"sku\":", "\"url\":\"https://evil.example/product\",\"sku\":"), card, "Wildberries", now).Count == 0, "unrelated product in JSON-LD rejected");
        check(RussianMarketplaceSource.IsCard(card, "wildberries.ru") && !RussianMarketplaceSource.IsCard(new("https://wildberries.ru.evil.example/catalog/123/detail.aspx"), "wildberries.ru") &&
            !RussianMarketplaceSource.IsCard(new("https://www.wildberries.ru/catalog/0/search.aspx"), "wildberries.ru"), "only expected marketplace card URLs accepted");
        using var searchHttp = new HttpClient(new Handler((_, _) => Task.FromResult(Reply("""{"results":[{"title":"Мышь","url":"https://www.wildberries.ru/catalog/123/detail.aspx","snippet":"Цена 100 рублей"},{"url":"http://127.0.0.1/secret"}]}"""))));
        var cardCalls = 0;
        using var blocked = new HttpClient(new Handler((_, _) => { cardCalls++; return Task.FromResult(new HttpResponseMessage((HttpStatusCode)498)); }));
        var source = new RussianMarketplaceSource(searchHttp, blocked, new("http://search:8080"), "Wildberries", "wildberries.ru", TimeProvider.System);
        var found = (await source.SearchAsync("мышь", default)).Single();
        check(found.PriceFrom is null && found.SomeVariantAvailable is null && found.Verification == "search_link_only_http_498", "HTTP 498 not bypassed and snippet price never becomes verified price");
        await source.SearchAsync("мышь", default);
        check(cardCalls == 1, "Russian marketplace results cached without request overhead");
        var result = JsonSerializer.SerializeToElement(await new ShoppingSearch([source]).SearchAsync("мышь", "RUB", 2000, default));
        check(result.GetProperty("sources")[0].GetProperty("status").GetString() == "unverified_links_only", "links-only search explicitly incomplete");
        if (!live) { Console.WriteLine("SKIP live Russian marketplaces: pass --live-shopping"); return; }
        using var wire = IntegrationHttp.CreateClient();
        using var publicHttp = PublicHttp.CreateClient();
        using var discovery = new HttpClient(new Handler(async (request, ct) =>
            Reply(JsonSerializer.Serialize(await new SearchProvider(wire).SearchAsync(Uri.UnescapeDataString(request.RequestUri!.Query[3..]), ct), new JsonSerializerOptions(JsonSerializerDefaults.Web)))));
        foreach (var query in new[] { "Logitech M185", "беспроводные наушники до 5000 рублей" })
        {
            var sources = new[] { ("Ozon", "ozon.ru"), ("Wildberries", "wildberries.ru"), ("Яндекс Маркет", "market.yandex.ru") }
                .Select(s => (IProductSource)new RussianMarketplaceSource(discovery, publicHttp, new("http://search:8080"), s.Item1, s.Item2, TimeProvider.System)).ToArray();
            var actual = JsonSerializer.SerializeToElement(await new ShoppingSearch(sources).SearchAsync(query, "RUB", 5000, default));
            Console.WriteLine($"LIVE Russian marketplaces query={query}: {actual.GetProperty("sources")}");
            // Availability is external, never turn an access block into a passing full-comparison claim.
            Console.WriteLine($"LIVE verified prices: {actual.GetProperty("offers").EnumerateArray().Count(o => o.GetProperty("offer").GetProperty("PriceFrom").ValueKind == JsonValueKind.Number)}");
        }
    }
    private static HttpResponseMessage Reply(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken); }
}
