using System.Globalization;
using System.Net;
using System.Text.Json;

namespace AiAgent.Integrations;

/// <summary>Read-only public catalog search through the documented API.SH JSON API.</summary>
public sealed class ApiShMarketplaceSource(HttpClient http, string marketplace, string store,
    string apiKey, TimeProvider clock) : IProductSource
{
    private static readonly Uri Endpoint = new("https://api.api.sh");
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, (DateTimeOffset At, IReadOnlyList<ProductOffer> Offers)> _cache = new(StringComparer.Ordinal);
    private DateTimeOffset? _lastCall;

    public string Name => store;

    public async Task<IReadOnlyList<ProductOffer>> SearchAsync(string query, CancellationToken ct)
    {
        Validate(query);
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new IntegrationException("API.SH не настроен: отсутствует APISH_API_KEY.");

        await _gate.WaitAsync(ct);
        try
        {
            var now = clock.GetUtcNow();
            if (_cache.TryGetValue(query, out var saved) && now - saved.At < TimeSpan.FromMinutes(5)) return saved.Offers;
            if (_lastCall is { } last && now - last < TimeSpan.FromSeconds(1))
                throw new IntegrationException("API.SH временно ограничил частоту запросов.");

            _lastCall = now;
            var path = marketplace switch
            {
                "ozon" => "/ozon/v1/search",
                "wildberries" => "/wildberries/v1/search",
                _ => throw new IntegrationException("Неподдерживаемая площадка API.SH.")
            };
            using var response = await SendWithRetryAsync(new Uri(Endpoint, path + "?q=" + Uri.EscapeDataString(query) + "&page=1"), ct);
            using var document = JsonDocument.Parse(await IntegrationHttp.ReadAsync(response, ct, 1_000_000));
            var offers = Parse(document.RootElement, store, clock.GetUtcNow());
            if (_cache.Count >= 30) _cache.Clear();
            _cache[query] = (now, offers);
            return offers;
        }
        finally { _gate.Release(); }
    }

    private async Task<HttpResponseMessage> SendWithRetryAsync(Uri uri, CancellationToken ct)
    {
        const int maxAttempts = 3;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Add("x-api-key", apiKey);
            var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.IsSuccessStatusCode) return response;

            var retryable = response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or
                HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;
            if (!retryable || attempt == maxAttempts)
            {
                var status = (int)response.StatusCode;
                response.Dispose();
                throw new IntegrationException($"API.SH недоступен (HTTP {status}).");
            }

            var delay = RetryAfter(response) ?? TimeSpan.FromSeconds(Math.Pow(2, attempt - 1));
            response.Dispose();
            await Task.Delay(delay, ct);
        }
        throw new IntegrationException("API.SH недоступен после повторных попыток.");
    }

    private static TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter?.Delta is { } delta && delta >= TimeSpan.Zero && delta <= TimeSpan.FromSeconds(10)) return delta;
        return null;
    }

    public static IReadOnlyList<ProductOffer> Parse(JsonElement root, string store, DateTimeOffset checkedAt)
    {
        if (root.ValueKind != JsonValueKind.Object || (root.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.False))
            throw new IntegrationException("API.SH вернул ошибку поиска.");
        var products = FindArray(root, "products") ?? FindArray(root, "items") ?? FindArray(root, "results");
        if (products is null) return [];
        var offers = new List<ProductOffer>();
        foreach (var product in products.Value.EnumerateArray().Take(20))
        {
            if (product.ValueKind != JsonValueKind.Object) continue;
            var title = Text(product, "title") ?? Text(product, "name") ?? Text(product, "product_name");
            var rawUrl = Text(product, "link") ?? Text(product, "url") ?? Text(product, "product_url");
            if (string.IsNullOrWhiteSpace(title) || !TryMarketplaceUrl(rawUrl, store, out var url)) continue;
            var price = Number(product, "price") ?? Number(product, "current_price") ?? Number(product, "price_current") ?? Number(product, "price_min");
            var oldPrice = Number(product, "old_price") ?? Number(product, "price_before_discount") ?? Number(product, "price_without_discount");
            var variant = string.Join(", ", new[] { Text(product, "color"), Text(product, "colors"), Text(product, "size"), Text(product, "sizes") }.Where(value => !string.IsNullOrWhiteSpace(value)));
            var available = Bool(product, "available") ?? Bool(product, "in_stock") ?? Bool(product, "on_stock");
            var condition = oldPrice is not null && price is not null && oldPrice > price ? $"Скидка API.SH; старая цена {oldPrice.Value.ToString(CultureInfo.InvariantCulture)} RUB." : null;
            offers.Add(new(Clean(title, 300), price, price, "RUB", store, url!, available, checkedAt, "apish_api_public_catalog",
                string.IsNullOrWhiteSpace(variant) ? null : Clean(variant, 300), condition));
        }
        return offers.DistinctBy(o => (o.Url, o.Variant, o.PriceFrom)).ToArray();
    }

    private static JsonElement? FindArray(JsonElement root, string name)
    {
        if (root.TryGetProperty(name, out var direct) && direct.ValueKind == JsonValueKind.Array) return direct;
        foreach (var containerName in new[] { "data", "results" })
            if (root.TryGetProperty(containerName, out var container) && container.ValueKind == JsonValueKind.Object && container.TryGetProperty(name, out var nested) && nested.ValueKind == JsonValueKind.Array) return nested;
        return null;
    }
    private static bool TryMarketplaceUrl(string? raw, string store, out string? url)
    {
        url = null;
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var candidate) || candidate.Scheme != "https" || candidate.UserInfo.Length != 0 || !candidate.IsDefaultPort) return false;
        var accepted = store switch { "Ozon" => candidate.Host is "ozon.ru" or "www.ozon.ru", "Wildberries" => candidate.Host is "wildberries.ru" or "www.wildberries.ru", _ => false };
        if (!accepted) return false;
        url = candidate.GetLeftPart(UriPartial.Path); return true;
    }
    private static string? Text(JsonElement obj, string name) => obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static bool? Bool(JsonElement obj, string name) => obj.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null;
    private static decimal? Number(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Object) return Number(value, "value") ?? Number(value, "amount") ?? Number(value, "current");
        var text = value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText();
        return decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number) && number is > 0 and <= 1_000_000_000 ? number : null;
    }
    private static string Clean(string value, int max) => new(WebUtility.HtmlDecode(value).Where(c => !char.IsControl(c)).Take(max).ToArray());
    private static void Validate(string query)
    { if (query.Length is < 2 or > 200 || query.Any(char.IsControl)) throw new IntegrationException("Поисковый запрос должен содержать от 2 до 200 символов."); }
}
