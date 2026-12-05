using System.Net;
using System.Text.Json;
using AiAgent.Integrations;

static class InTimeChecks
{
    public const string GroupUrl = "https://intime.tsu.ru/schedule/group/aa30cf34-6279-11e9-8107-005056bc52bb/a439f41a-2c83-11ee-8151-005056bc52bb";
    public static async Task Run(Action<bool, string> check, bool live)
    {
        const string fixture = """
        {"grid":[{"date":"2026-12-03","lessons":[
          {"type":"LESSON","id":"first","title":"First","starts":6300,"ends":12000,"groups":[{"name":"972301 (1)","isSubgroup":true}],"professor":{"fullName":"Test teacher"},"audience":{"name":"218 (2)","building":{"address":"Test address"}},"lessonType":"SEMINAR"},
          {"type":"EMPTY","starts":12900,"ends":18600},
          {"type":"LESSON","id":"track-a","title":"Track A","starts":19500,"ends":25200,"groups":[{"name":"972301 (М11)"}],"professor":null,"audience":{"name":"Онлайн","building":null}},
          {"type":"LESSON","id":"track-b","title":"Track B","starts":19500,"ends":27900,"groups":[{"name":"972301 (М12)"}],"audience":null},
          {"type":"LESSON","id":"late","title":"Late","starts":27900,"ends":33600,"groups":[]}
        ]},{"date":"2026-12-04","lessons":[]}]}
        """;
        var start = DateTimeOffset.Parse("2026-12-03T00:00:00+07:00"); var end = start.AddDays(2);
        var events = TsuInTime.Parse(fixture, start, end);
        check(events.Count == 4 && events[0].Start == DateTimeOffset.Parse("2026-12-03T08:45:00+07:00") && events[0].Start.Offset == TimeSpan.FromHours(7), "InTime API UTC seconds rendered as Tomsk local time");
        check(events[0].Groups!.Single() == "972301 (1)" && events[0].Teacher == "Test teacher" && events[0].Location!.Contains("Test address"), "InTime subgroup, teacher, room and address retained");
        check(events.Count(e => e.Start.Hour == 12) == 2 && events.Select(e => e.Id).Distinct().Count() == 4, "simultaneous InTime subgroup lessons retained separately");
        check(events.Single(e => e.Summary == "Track A").Location == "Онлайн" && events.Single(e => e.Summary == "Track B").Teacher is null, "online and missing InTime metadata are not invented");
        var windows = TsuInTime.Windows(events);
        check(windows.Count == 1 && windows[0].Start.Hour == 10 && windows[0].End.Hour == 12, "whole-group windows use union of overlapping lessons, no false overlap window");
        check(TsuInTime.Parse(fixture, start.AddDays(1), end).Count == 0, "InTime empty day");
        check(TsuInTime.Parse(fixture, events[0].End, end).Count == 3, "ended lesson excluded at exact boundary for next-lesson query");
        var requests = new List<Uri>();
        using var http = new HttpClient(new InTimeHandler(r => { requests.Add(r.RequestUri!); return new(HttpStatusCode.OK) { Content = new StringContent(fixture) }; }));
        var calendar = new ExternalCalendar(http, new(GroupUrl), TimeZoneInfo.FindSystemTimeZoneById("Europe/Moscow"));
        var listed = JsonSerializer.SerializeToElement(await calendar.ListAsync(start, end, default));
        check(listed.GetProperty("time_zone").GetString() == "Asia/Tomsk" && requests.Single().Query.Contains("dateFrom=2026-12-03&dateTo=2026-12-04"), "InTime selected through unchanged external calendar tool with date-only inclusive API boundaries");
        await calendar.ListAsync(start, start.AddDays(10), default);
        check(requests.Count == 3 && requests[2].Query.Contains("dateFrom=2026-12-10&dateTo=2026-12-12"), "long InTime query split into bounded weeks");
        await calendar.ListAsync(start, end, default);
        check(requests.Count == 4, "fresh InTime fetch available before creating a lesson reminder");
        using var down = new HttpClient(new InTimeHandler(_ => new(HttpStatusCode.ServiceUnavailable)));
        var failed = await new ExternalCalendar(down, new(GroupUrl), TimeZoneInfo.Utc).Tools().Single().ExecuteAsync(
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"start":"2026-12-03T00:00:00+07:00","end":"2026-12-04T00:00:00+07:00"}""")!);
        check(!failed.Success && failed.Error!.Contains("503"), "unavailable InTime never reported as an empty schedule");
        if (!live) { Console.WriteLine("SKIP live InTime: pass --live-tsu"); return; }
        using var publicHttp = PublicHttp.CreateClient();
        var actual = JsonSerializer.SerializeToElement(await new ExternalCalendar(publicHttp, new(GroupUrl), TimeZoneInfo.Utc)
            .ListAsync(DateTimeOffset.Parse("2026-11-30T00:00:00+07:00"), DateTimeOffset.Parse("2026-12-06T00:00:00+07:00"), default));
        check(actual.GetProperty("events").GetArrayLength() > 0 && actual.GetProperty("time_zone").GetString() == "Asia/Tomsk", "LIVE InTime group 972301 week retrieved");
        Console.WriteLine($"LIVE InTime: {actual.GetProperty("events").GetArrayLength()} lessons, Asia/Tomsk; whole group, checked {actual.GetProperty("checked_at")}");
    }
    private sealed class InTimeHandler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(send(request)); }
}
