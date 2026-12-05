using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AiAgent.Integrations;

/// <summary>Discovers public cards via the existing search worker, then verifies structured card data.
/// Never treats a search snippet price as a current offer and never solves access challenges.</summary>
public sealed class RussianMarketplaceSource(HttpClient searchHttp, HttpClient publicHttp, Uri searchEndpoint,
    string name, string host, TimeProvider clock) : IProductSource
{
    public string Name => name;
    private readonly SemaphoreSlim _gate = new(1);
    private readonly Dictionary<string, (DateTimeOffset At, IReadOnlyList<ProductOffer> Offers)> _cache = new(StringComparer.Ordinal);
    private DateTimeOffset? _lastCall;

    public async Task<IReadOnlyList<ProductOffer>> SearchAsync(string query, CancellationToken ct)
    {
        if (query.Length is < 2 or > 200 || query.Any(char.IsControl)) throw new IntegrationException("Поисковый запрос: 2–200 символов.");
        await _gate.WaitAsync(ct);
        try
        {
            var now = clock.GetUtcNow();
            if (_cache.TryGetValue(query, out var cache) && now - cache.At < TimeSpan.FromMinutes(5)) return cache.Offers;
            if (_lastCall is { } last && now - last < TimeSpan.FromSeconds(15)) throw new IntegrationException("Источник временно ограничен частотой запросов.");
            _lastCall = now;
            using var response = await searchHttp.GetAsync(new Uri(searchEndpoint, "/search?q=" + Uri.EscapeDataString($"site:{host} {query}")), HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode) throw new IntegrationException("Сервис поиска карточек недоступен.");
            using var doc = JsonDocument.Parse(await IntegrationHttp.ReadAsync(response, ct, 64000));
            var results = doc.RootElement.GetProperty("results");
            if (results.ValueKind != JsonValueKind.Array) throw new IntegrationException("Некорректный ответ поиска карточек.");
            var offers = new List<ProductOffer>(); var visited = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in results.EnumerateArray().Take(20))
            {
                if (!Uri.TryCreate(Text(item, "url"), UriKind.Absolute, out var card) || !IsCard(card, host) || !visited.Add(card.GetLeftPart(UriPartial.Path))) continue;
                card = new Uri(card.GetLeftPart(UriPartial.Path));
                if (visited.Count > 3) break;
                IReadOnlyList<ProductOffer> verified = [];
                var status = "search_link_only_no_public_offer";
                try
                {
                    using var cardRequest = new HttpRequestMessage(HttpMethod.Get, card);
                    cardRequest.Headers.Accept.ParseAdd("text/html, application/xhtml+xml");
                    using var page = await publicHttp.SendAsync(cardRequest, HttpCompletionOption.ResponseHeadersRead, ct);
                    if (page.IsSuccessStatusCode)
                        verified = Parse(await IntegrationHttp.ReadAsync(page, ct), card, Name, clock.GetUtcNow());
                    else status = $"search_link_only_http_{(int)page.StatusCode}";
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception e) when (e is HttpRequestException or IOException or JsonException or IntegrationException or OperationCanceledException or RegexMatchTimeoutException)
                { status = "search_link_only_card_unavailable"; }
                if (verified.Count > 0) offers.AddRange(verified);
                else offers.Add(new(Clean(Text(item, "title") ?? "Карточка из поиска", 300), null, null, null, Name,
                    card.AbsoluteUri, null, clock.GetUtcNow(), status));
            }
            if (_cache.Count >= 30) _cache.Clear();
            _cache[query] = (now, offers); return offers;
        }
        finally { _gate.Release(); }
    }

    public static bool IsCard(Uri uri, string host)
    {
        if (uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
            !(uri.Host == host || uri.Host == "www." + host)) return false;
        var path = uri.AbsolutePath;
        return host switch
        {
            "ozon.ru" => Regex.IsMatch(path, @"^/product/[^/]+-\d+/?$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)),
            "wildberries.ru" => Regex.IsMatch(path, @"^/catalog/\d+/detail\.aspx$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)),
            "market.yandex.ru" => Regex.IsMatch(path, @"^/(card/[^/]+|product--[^/]+)/\d+/?$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)),
            _ => false
        };
    }

    public static IReadOnlyList<ProductOffer> Parse(string html, Uri card, string store, DateTimeOffset checkedAt)
    {
        if (html.Length > 2_000_000) throw new IntegrationException("Карточка слишком большая.");
        var offers = new List<ProductOffer>();
        // Only schema.org Product/Offer data. Breadcrumbs, site metadata and arbitrary page numbers are not prices.
        foreach (Match script in Regex.Matches(html, @"<script\b[^>]*\btype\s*=\s*[""']application/ld\+json[""'][^>]*>(.*?)</script\s*>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1)))
        {
            if (script.Groups[1].Length > 500_000) continue;
            JsonDocument doc;
            try { doc = JsonDocument.Parse(script.Groups[1].Value, new JsonDocumentOptions { MaxDepth = 32 }); }
            catch (JsonException) { continue; }
            using (doc)
            {
                var products = Products(doc.RootElement).Take(31).ToArray();
                foreach (var product in products.Take(30))
                {
                    var productUrl = Text(product, "url");
                    if (productUrl is null && products.Length != 1) continue;
                    if (productUrl is not null && (!Uri.TryCreate(card, productUrl, out var productUri) || productUri.Host != card.Host || productUri.AbsolutePath.TrimEnd('/') != card.AbsolutePath.TrimEnd('/'))) continue;
                    var title = Text(product, "name");
                    if (string.IsNullOrWhiteSpace(title) || !product.TryGetProperty("offers", out var rawOffers)) continue;
                    var variant = string.Join(", ", new[] { Text(product, "sku"), Text(product, "color"), Text(product, "size"), Text(product, "model") }.Where(s => !string.IsNullOrWhiteSpace(s)));
                    foreach (var offer in Elements(rawOffers).Take(20))
                    {
                        if (offer.ValueKind != JsonValueKind.Object) continue;
                        if (Text(offer, "url") is { } url && (!Uri.TryCreate(card, url, out var offerUri) || offerUri.Host != card.Host || offerUri.AbsolutePath.TrimEnd('/') != card.AbsolutePath.TrimEnd('/'))) continue;
                        var currency = Text(offer, "priceCurrency");
                        var low = Price(offer, "price") ?? Price(offer, "lowPrice");
                        var high = Price(offer, "highPrice") ?? low;
                        if (currency != "RUB" || low is null || high < low) continue;
                        if (DateTimeOffset.TryParse(Text(offer, "priceValidUntil"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var expiry) && expiry.Date < checkedAt.UtcDateTime.Date) continue;
                        var availability = Text(offer, "availability")?.Split('/').Last();
                        bool? available = availability == "InStock" ? true : availability is "OutOfStock" or "SoldOut" or "Discontinued" ? false : null;
                        var conditions = string.Join("; ", new[] { Text(offer, "description"), Text(offer, "eligibleCustomerType"), Text(offer, "acceptedPaymentMethod") }.Where(s => s is not null));
                        // Pages may advertise a bank-card/subscription price without encoding its conditions in Offer.
                        if (Regex.IsMatch(html, @"(?:по|с)\s+(?:Ozon\s+|Озон\s+|Яндекс\s+)?карт(?:е|ой)|(?:с|по)\s+(?:подписк|Плюс)|WB\s+кошел", RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(500)))
                            conditions = "На странице есть цена по карте/подписке; применимость условий к этому предложению требует проверки. " + conditions;
                        offers.Add(new(Clean(title, 300), low, high, "RUB", store, card.AbsoluteUri, available, checkedAt,
                            "public_card_structured_offer", string.IsNullOrEmpty(variant) ? null : Clean(variant, 300), string.IsNullOrEmpty(conditions) ? null : Clean(conditions, 500)));
                    }
                }
            }
        }
        return offers.DistinctBy(o => (o.Url, o.Variant, o.PriceFrom, o.PriceTo, o.PriceCondition)).Take(20).ToArray();
    }

    private static IEnumerable<JsonElement> Products(JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.Array) { foreach (var item in node.EnumerateArray()) foreach (var p in Products(item)) yield return p; }
        else if (node.ValueKind == JsonValueKind.Object)
        {
            if (node.TryGetProperty("@type", out var type) && Elements(type).Any(t => t.ValueKind == JsonValueKind.String && t.GetString() == "Product")) yield return node;
            foreach (var key in new[] { "@graph", "hasVariant" })
                if (node.TryGetProperty(key, out var nested)) foreach (var p in Products(nested)) yield return p;
        }
    }
    private static IEnumerable<JsonElement> Elements(JsonElement value) => value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : [value];
    private static string? Text(JsonElement value, string key) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static decimal? Price(JsonElement obj, string key) => obj.TryGetProperty(key, out var value) &&
        decimal.TryParse(value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n) && n is > 0 and <= 1_000_000_000 ? n : null;
    private static string Clean(string value, int max) => new(WebUtility.HtmlDecode(value).Where(c => !char.IsControl(c)).Take(max).ToArray());
}
