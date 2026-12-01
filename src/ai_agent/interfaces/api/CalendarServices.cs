using System.Text.Json;
using AiAgent.Integrations;

namespace AiAgent.Api;

public sealed class CalendarServices : IDisposable
{
    private readonly HttpClient _googleHttp = IntegrationHttp.CreateClient();
    private readonly HttpClient _externalHttp = PublicHttp.CreateClient();
    public GoogleCalendar Google { get; }
    public ExternalCalendar External { get; }
    public ShoppingSearch Shopping { get; }
    public CalendarServices(BackendOptions options)
    {
        GoogleAuthorization? auth = null;
        var path = Environment.GetEnvironmentVariable("DAMIR_GOOGLE_AUTH_FILE");
        if (!string.IsNullOrWhiteSpace(path))
        {
            // A secret outside the model-readable workspace, mounted read-only. Never echo file contents.
            try
            {
                var full = OAuthFiles.OutsideWorkspace(path, Environment.GetEnvironmentVariable("AGENT_WORKSPACE") ?? "/workspace");
                OAuthFiles.RequirePrivate(full);
                if (new FileInfo(full).Length > 32768) throw new ArgumentException("Google OAuth configuration too large.");
                auth = JsonSerializer.Deserialize<GoogleAuthorization>(File.ReadAllText(full)) ?? throw new ArgumentException("Empty Google OAuth configuration.");
                auth.Validate(options.Scope);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or IntegrationException)
            { throw new ArgumentException("Cannot load Google OAuth configuration for this owner/project."); }
        }
        Google = new GoogleCalendar(_googleHttp, auth, options.Scope, options.Clock);
        Shopping = new ShoppingSearch([
            new ShopifyProductSource(_externalHttp, "Pimoroni", new Uri("https://shop.pimoroni.com/"), options.Clock),
            new ShopifyProductSource(_externalHttp, "The Pi Hut", new Uri("https://thepihut.com/"), options.Clock)]);
        var url = Environment.GetEnvironmentVariable("DAMIR_EXTERNAL_CALENDAR_URL");
        External = new ExternalCalendar(_externalHttp, string.IsNullOrWhiteSpace(url) ? null : new Uri(url),
            TimeZoneInfo.FindSystemTimeZoneById(Environment.GetEnvironmentVariable("DAMIR_TIMEZONE") ?? "UTC"));
    }
    public void Dispose() { _googleHttp.Dispose(); _externalHttp.Dispose(); }
}
