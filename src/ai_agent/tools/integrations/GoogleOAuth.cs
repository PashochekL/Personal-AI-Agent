using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AiAgent.Integrations;

public sealed record OAuthProof(string State, string Verifier, string Challenge)
{
    private static string Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    public static OAuthProof Create()
    {
        var verifier = Url(RandomNumberGenerator.GetBytes(32));
        return new(Url(RandomNumberGenerator.GetBytes(32)), verifier, Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))));
    }
    public bool Matches(string? state) => state is not null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(State), Encoding.UTF8.GetBytes(state));
    public string AuthorizationUrl(string clientId, string redirectUri) => "https://accounts.google.com/o/oauth2/v2/auth?" +
        string.Join("&", new Dictionary<string, string>
        {
            ["client_id"] = clientId, ["redirect_uri"] = redirectUri, ["response_type"] = "code", ["state"] = State,
            ["scope"] = "https://www.googleapis.com/auth/calendar.events.owned", ["access_type"] = "offline", ["prompt"] = "consent",
            ["code_challenge"] = Challenge, ["code_challenge_method"] = "S256"
        }.Select(p => Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value)));
    public async Task<string> ExchangeAsync(HttpClient http, string clientId, string clientSecret, string redirectUri, string code, CancellationToken ct)
    {
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = clientId, ["client_secret"] = clientSecret, ["redirect_uri"] = redirectUri,
            ["code"] = code, ["code_verifier"] = Verifier, ["grant_type"] = "authorization_code"
        });
        using var response = await http.PostAsync("https://oauth2.googleapis.com/token", form, ct);
        if (!response.IsSuccessStatusCode) throw new IntegrationException("Google не выдал OAuth-доступ. Повтори вход и проверь Desktop OAuth client.");
        using var json = JsonDocument.Parse(await IntegrationHttp.ReadAsync(response, ct, 65536));
        return json.RootElement.TryGetProperty("refresh_token", out var refresh) && refresh.GetString() is { Length: > 0 } token
            ? token : throw new IntegrationException("Google не выдал refresh token. Отзови доступ приложения и повтори вход с consent.");
    }
}
