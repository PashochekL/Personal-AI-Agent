using System.Globalization;
using System.Text.Json;
using AiAgent.Shared;

namespace AiAgent.Integrations;

public sealed record ProductOffer(string Title, decimal? PriceFrom, decimal? PriceTo, string? Currency, string Store, string Url,
    bool? SomeVariantAvailable, DateTimeOffset CheckedAt, string Verification);
public sealed record ProductSourceResult(string Store, string Status, IReadOnlyList<ProductOffer> Offers);
public interface IProductSource
{
    string Name { get; }
    Task<IReadOnlyList<ProductOffer>> SearchAsync(string query, CancellationToken ct);
}

/// <summary>Shopify's documented read-only predictive search API, anonymous session only.</summary>
public sealed class ShopifyProductSource(HttpClient http, string name, Uri origin, TimeProvider clock) : IProductSource
{
    public string Name => name;
    private readonly SemaphoreSlim _gate = new(1);
    private DateTimeOffset? _lastCall;
    private readonly Dictionary<string, (DateTimeOffset At, IReadOnlyList<ProductOffer> Offers)> _cache = new(StringComparer.Ordinal);
    public async Task<IReadOnlyList<ProductOffer>> SearchAsync(string query, CancellationToken ct)
    {
        if (origin.Scheme != "https" || origin.AbsolutePath != "/" || origin.UserInfo.Length > 0 || !origin.IsDefaultPort || origin.Query.Length > 0 || origin.Fragment.Length > 0)
            throw new IntegrationException("Некорректный адрес продавца.");
        if (query.Length is < 2 or > 200 || query.Any(char.IsControl)) throw new IntegrationException("Поисковый запрос: 2–200 символов.");
        await _gate.WaitAsync(ct);
        try
        {
            var now = clock.GetUtcNow();
            if (_cache.TryGetValue(query, out var saved) && now - saved.At < TimeSpan.FromMinutes(5)) return saved.Offers;
            if (_lastCall is { } last && now - last < TimeSpan.FromSeconds(15)) throw new IntegrationException("Источник временно ограничен частотой запросов; повтори позже.");
            _lastCall = now;
            // Read currency from the same anonymous storefront. No cart mutation or checkout is performed.
            using var currencyResponse = await http.GetAsync(new Uri(origin, "cart.js"), HttpCompletionOption.ResponseHeadersRead, ct);
            if (!currencyResponse.IsSuccessStatusCode) throw new IntegrationException($"Источник недоступен или ограничил запросы (HTTP {(int)currencyResponse.StatusCode}).");
            using var currencyJson = JsonDocument.Parse(await IntegrationHttp.ReadAsync(currencyResponse, ct, 65536));
            var currency = currencyJson.RootElement.GetProperty("currency").GetString();
            if (currency is null || currency.Length != 3 || !currency.All(c => c is >= 'A' and <= 'Z')) throw new IntegrationException("Валюта источника не подтверждена.");
            using var response = await http.GetAsync(new Uri(origin, "search/suggest.json?q=" + Uri.EscapeDataString(query) + "&resources%5Btype%5D=product&resources%5Blimit%5D=5"), HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode) throw new IntegrationException("Источник недоступен или ограничил запросы.");
            var offers = Parse(await IntegrationHttp.ReadAsync(response, ct), origin, Name, currency, now);
            if (_cache.Count >= 30) _cache.Clear();
            _cache[query] = (now, offers); return offers;
        }
        finally { _gate.Release(); }
    }
    public static IReadOnlyList<ProductOffer> Parse(string json, Uri origin, string store, string currency, DateTimeOffset now)
    {
        using var document = JsonDocument.Parse(json);
        var offers = new List<ProductOffer>();
        foreach (var item in document.RootElement.GetProperty("resources").GetProperty("results").GetProperty("products").EnumerateArray().Take(10))
        {
            var title = item.GetProperty("title").GetString(); var path = item.GetProperty("url").GetString();
            if (string.IsNullOrWhiteSpace(title) || path is null || !Uri.TryCreate(origin, path, out var uri) || uri.Scheme != "https" || uri.Host != origin.Host || !uri.IsDefaultPort || uri.UserInfo.Length > 0 || !uri.AbsolutePath.StartsWith("/products/", StringComparison.Ordinal)) continue;
            decimal? Price(string key) => item.TryGetProperty(key, out var p) && decimal.TryParse(p.ValueKind == JsonValueKind.String ? p.GetString() : p.GetRawText(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n) && n is >= 0 and <= 1_000_000_000 ? n : null;
            var low = Price("price_min") ?? Price("price"); var high = Price("price_max") ?? low;
            if (high < low) { low = null; high = null; }
            bool? available = item.TryGetProperty("available", out var a) && a.ValueKind is JsonValueKind.True or JsonValueKind.False ? a.GetBoolean() : null;
            offers.Add(new(new string(title.Where(c => !char.IsControl(c)).Take(300).ToArray()), low, high, currency, store,
                uri.GetLeftPart(UriPartial.Path), available, now, low is null ? "price_unknown" : "storefront_api_variant_range"));
        }
        return offers.DistinctBy(o => o.Url).ToArray();
    }
}

public sealed class ShoppingSearch(IReadOnlyList<IProductSource> sources)
{
    public IEnumerable<ITool> Tools()
    {
        yield return new IntegrationTool("shopping.search", "Compare products across independent public storefronts (default Pimoroni and The Pi Hut, electronics; English catalog queries). Send query, currency and optional maximum_price as a decimal string. Prices are observed variant ranges, availability may apply only to some variants. Different currencies are NEVER converted or compared. No purchase, no guarantee of delivery. Report source failures and uncertain price/availability explicitly.",
            """{"type":"object","properties":{"query":{"type":"string","maxLength":200},"currency":{"type":"string","pattern":"^[A-Z]{3}$"},"maximum_price":{"type":"string"}},"required":["query","currency"],"additionalProperties":false}""",
            async (a, ct) =>
            {
                var currency = a.Required("currency", 3);
                if (currency.Length != 3 || !currency.All(c => c is >= 'A' and <= 'Z')) throw new IntegrationException("Нужен код валюты ISO из трёх букв.");
                decimal? maximum = null;
                if (a.Optional("maximum_price", 20) is { } text)
                { if (!decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n) || n <= 0 || n > 1_000_000_000) throw new IntegrationException("Некорректная максимальная цена."); maximum = n; }
                return await SearchAsync(a.Required("query", 200), currency, maximum, ct);
            });
    }
    public async Task<object> SearchAsync(string query, string currency, decimal? maximum, CancellationToken ct)
    {
        var results = await Task.WhenAll(sources.Select(async source =>
        {
            try { return new ProductSourceResult(source.Name, "ok", await source.SearchAsync(query, ct)); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception e) when (e is IntegrationException or HttpRequestException or JsonException or IOException or KeyNotFoundException or InvalidOperationException or OperationCanceledException)
            { return new ProductSourceResult(source.Name, "unavailable_or_rate_limited", []); }
        }));
        var all = results.SelectMany(s => s.Offers).ToArray();
        return new
        {
            sources = results.Select(s => new { store = s.Store, status = s.Status, count = s.Offers.Count }),
            requested_currency = currency, maximum_price = maximum,
            offers = all.OrderBy(o => o.Currency, StringComparer.Ordinal).ThenBy(o => o.PriceFrom ?? decimal.MaxValue).Select(o => new
            {
                offer = o, budget_status = o.Currency != currency ? "currency_mismatch_no_conversion" : o.PriceFrom is null ? "price_unknown" : maximum is null ? "no_limit" : o.PriceFrom <= maximum ? "some_variants_may_fit" : "above_budget"
            }),
            warning = "Цены и наличие наблюдались в API на checked_at. Диапазон относится к вариантам товара; итоговая цена, доставка и наличие конкретного варианта требуют проверки ссылки. Не сравнивай разные валюты и разные комплектации как одинаковые товары."
        };
    }
}
