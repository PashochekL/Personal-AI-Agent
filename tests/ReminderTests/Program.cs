using System.Text.Json;
using AiAgent.Core;
using AiAgent.Tools.Reminders;
using AiAgent.Shared;
using ReminderTesting;

var count = 0;
void Check(bool value, string name) { if (!value) throw new Exception("FAIL: " + name); count++; Console.WriteLine("PASS: " + name); }
void Reject(Action action, string name)
{
    try { action(); throw new Exception("Expected reminder validation failure"); }
    catch (ReminderException) { Check(true, name); }
}
ReminderSchedule Schedule(string local, string zone, string repeat = "none", string ambiguous = "ask") => new(ReminderSchedule.ParseLocal(local), zone, repeat, ambiguous);
var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Moscow");
var clock = new ManualClock(DateTimeOffset.Parse("2026-12-31T20:59:30Z"));
var service = new CaptureService();
var registry = new ToolRegistry(); registry.RegisterRange(ReminderTools.Create(service, clock, zone));
Task<ToolResult> Call(string name, string json) => registry.ExecuteAsync(new ToolCall { Id = Guid.NewGuid().ToString("N"), Name = "reminders." + name,
    Arguments = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)! });
Check(registry.Definitions().Count == 5, "five ITool definitions register with JSON Schema");
Check((await Call("create", """{"text":"synthetic","after_seconds":120}""")).Success && service.Due == DateTimeOffset.Parse("2026-12-31T21:01:30Z") && service.Schedule!.LocalTime == DateTime.Parse("2027-01-01T00:01:30"), "relative time crosses local date and year using controlled clock");
Check((await Call("create", """{"text":"synthetic","local_time":"2027-01-01T15:00:00"}""")).Success && service.Due == DateTimeOffset.Parse("2027-01-01T12:00Z"), "absolute time defaults to configured zone");
Check((await Call("create", """{"text":"synthetic","local_time":"2027-01-01T15:00:00","time_zone":"Asia/Kathmandu"}""")).Success && service.Due == DateTimeOffset.Parse("2027-01-01T09:15Z"), "non-hour timezone offsets");
foreach (var json in new[]
{
    """{"text":"synthetic"}""", """{"text":" ","after_seconds":60}""", """{"text":"synthetic","after_seconds":0}""",
    """{"text":"synthetic","after_seconds":-1}""", """{"text":"synthetic","after_seconds":1.2}""", """{"text":"synthetic","after_seconds":"60"}""",
    """{"text":"synthetic","after_seconds":60,"chat_id":1}""", """{"text":"synthetic","after_seconds":60,"owner_id":"foreign"}""",
    """{"text":"synthetic","after_seconds":60,"repeat":"daily"}""", """{"text":"synthetic","after_seconds":60,"local_time":"2027-01-01T10:00"}""",
    """{"text":"synthetic","after_seconds":120,"local_time":""}""",
    """{"text":"synthetic","local_time":"2026-01-01T00:00"}""", """{"text":"synthetic","local_time":"2027-01-01T10:00Z"}""",
    """{"text":"synthetic","after_seconds":60,"time_zone":"invalid/time-zone"}"""
}) Check(!(await Call("create", json)).Success, "invalid create rejected without side effects");
Check(!(await Call("update", """{"id":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}""")).Success, "empty update rejected");
Check(!(await Call("cancel", """{"id":"not-an-id"}""")).Success, "invalid id rejected by schema");
Check((await Call("list", "{}")).Success, "list tool");
Check((await Call("cancel", """{"id":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}""")).Success, "cancel tool");
Check((await Call("update", """{"id":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","text":"edited"}""")).Success && service.Text == "edited", "text-only update");
Check((await Call("update", """{"id":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","local_time":"2027-01-04T10:00","repeat":"weekly"}""")).Success && service.Schedule!.Repeat == "weekly", "weekly schedule update");
Reject(() => Schedule("2027-03-14T02:30", "America/New_York").First(), "nonexistent DST time asks for clarification");
Reject(() => Schedule("2027-11-07T01:30", "America/New_York").First(), "ambiguous DST time asks for clarification");
var early = Schedule("2027-11-07T01:30", "America/New_York", ambiguous: "earlier").First();
var late = Schedule("2027-11-07T01:30", "America/New_York", ambiguous: "later").First();
Check(late - early == TimeSpan.FromHours(1), "explicit overlap choice determines the instant");
var daily = Schedule("2027-03-13T10:00", "America/New_York", "daily");
Check(daily.NextAfter(daily.First()) - daily.First() == TimeSpan.FromHours(23), "daily recurrence preserves wall time through spring DST");
var weekly = Schedule("2027-11-01T10:00", "America/New_York", "weekly");
Check(weekly.NextAfter(weekly.First()) - weekly.First() == TimeSpan.FromHours(169), "weekly recurrence preserves weekday through autumn DST");
Check(Schedule("2026-01-05T10:00", "UTC", "weekly").NextAfter(DateTimeOffset.Parse("2026-12-31T23:59Z")) == DateTimeOffset.Parse("2027-01-04T10:00Z"), "missed recurrences coalesce to the next future calendar occurrence");
Check(Schedule("2027-01-01T10:00", "UTC").NextAfter(clock.GetUtcNow()) is null, "one-time schedule has no next occurrence");
Reject(() => Schedule("2027-03-13T02:30", "America/New_York", "daily").NextAfter(DateTimeOffset.Parse("2027-03-13T07:30Z")), "future gap pauses recurrence rather than silently changing time");
Check(Schedule("2027-11-06T01:30", "America/New_York", "daily", "earlier").NextAfter(DateTimeOffset.Parse("2027-11-07T06:15Z")) == DateTimeOffset.Parse("2027-11-08T06:30Z"), "fall-back next occurrence is strictly in the future");
foreach (var repeat in new[] { "daily", "weekly" })
{
    var laterSchedule = Schedule("2027-10-31T01:30", "America/New_York", repeat, "later");
    Check(laterSchedule.NextAfter(DateTimeOffset.Parse("2027-11-07T05:45Z")) == DateTimeOffset.Parse("2027-11-07T06:30Z"), $"{repeat} retains the future second overlap occurrence even when its wall time has passed");
    var nextDate = repeat == "daily" ? "2027-11-08T06:30Z" : "2027-11-14T06:30Z";
    Check(laterSchedule.NextAfter(DateTimeOffset.Parse("2027-11-07T06:30Z")) == DateTimeOffset.Parse(nextDate), $"{repeat} does not repeat an overlap occurrence already delivered");
}
Check(Schedule("2027-03-13T02:30", "America/New_York", "daily").NextAfter(DateTimeOffset.Parse("2027-03-14T08:00Z")) == DateTimeOffset.Parse("2027-03-15T06:30Z"), "a missed spring gap does not pause future recurrence");
Reject(() => Schedule("2027-11-06T01:30", "America/New_York", "daily").NextAfter(DateTimeOffset.Parse("2027-11-07T05:45Z")), "unresolved overlap asks while its second occurrence is still in the future");
Check(Schedule("2027-11-06T01:30", "America/New_York", "daily").NextAfter(DateTimeOffset.Parse("2027-11-07T06:45Z")) == DateTimeOffset.Parse("2027-11-08T06:30Z"), "fully elapsed unresolved overlap does not pause future recurrence");
var overlapClock = new ManualClock(DateTimeOffset.Parse("2027-11-07T05:59Z"));
var relative = ReminderTools.Create(service, overlapClock, TimeZoneInfo.FindSystemTimeZoneById("America/New_York")).First(t => t.Name == "reminders.create");
Check((await relative.ExecuteAsync(JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"text":"relative","after_seconds":120}""")!)).Success && service.Due == DateTimeOffset.Parse("2027-11-07T06:01Z"), "relative time remains exact across DST overlap");
var database = Environment.GetEnvironmentVariable("DAMIR_REMINDER_TEST_DATABASE_URL") ?? Environment.GetEnvironmentVariable("DAMIR_BACKEND_TEST_DATABASE_URL");
var weekdays = Schedule("2026-12-04T09:00", "Europe/Moscow", "weekdays");
Check(weekdays.NextAfter(weekdays.First()) == DateTimeOffset.Parse("2026-12-07T09:00+03:00"), "weekdays skip Saturday and Sunday");
Check(weekdays.NextAfter(DateTimeOffset.Parse("2027-01-02T10:00+03:00")) == DateTimeOffset.Parse("2027-01-04T09:00+03:00"), "weekdays coalesce long downtime over year boundary");
Reject(() => Schedule("2026-12-05T09:00", "UTC", "weekdays").First(), "weekdays first occurrence cannot silently fall on weekend");
var intervalSchedule = Schedule("2027-03-14T01:59", "America/New_York", "interval") with { IntervalSeconds = 300 };
Check(intervalSchedule.NextAfter(intervalSchedule.First()) == intervalSchedule.First().AddMinutes(5), "interval is exact elapsed seconds through DST gap");
Check(intervalSchedule.NextAfter(intervalSchedule.First().AddDays(40).AddSeconds(1)) == intervalSchedule.First().AddDays(40).AddMinutes(5), "interval coalesces missed occurrences without drifting anchor");
Check((await Call("create", """{"text":"every five minutes","after_seconds":300,"repeat":"interval","interval_seconds":300}""")).Success && service.Schedule!.IntervalSeconds == 300, "interval tool accepts explicit start and repeat period");
foreach (var invalid in new[] { """{"text":"x","after_seconds":60,"repeat":"interval"}""", """{"text":"x","after_seconds":60,"repeat":"interval","interval_seconds":59}""", """{"text":"x","after_seconds":60,"interval_seconds":300}""" })
    Check(!(await Call("create", invalid)).Success, "inconsistent interval rejected before persistence");
var anchor = service.Schedule;
Check((await Call("snooze", """{"id":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","after_seconds":600}""")).Success && service.Schedule == anchor, "snooze tool preserves schedule");
Check(!(await Call("snooze", """{"id":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","after_seconds":0}""")).Success, "zero snooze rejected");
if (string.IsNullOrWhiteSpace(database)) Console.WriteLine("SKIP: PostgreSQL reminder integration; set DAMIR_REMINDER_TEST_DATABASE_URL or run tests/ReminderTests/run-integration.sh.");
else count += await IntegrationChecks.RunAsync(database);
Console.WriteLine($"Reminder checks passed: {count}");

sealed class CaptureService : IReminderService
{
    public string? Text; public ReminderSchedule? Schedule; public DateTimeOffset Due;
    private Reminder Record => new(new string('a', 32), Text ?? "synthetic", "active", Due, Schedule ?? new(new(2027, 1, 1), "UTC", "none"), null, null);
    public Task<Reminder> CreateAsync(string text, ReminderSchedule schedule, DateTimeOffset due, CancellationToken ct) { Text = text; Schedule = schedule; Due = due; return Task.FromResult(Record); }
    public Task<ReminderPage> ListAsync(bool includeInactive, string? afterId, CancellationToken ct) => Task.FromResult(new ReminderPage([Record], null));
    public Task<Reminder> UpdateAsync(string id, string? text, ReminderSchedule? schedule, DateTimeOffset? due, CancellationToken ct) { Text = text; Schedule = schedule; if (due is { } d) Due = d; return Task.FromResult(Record); }
    public Task<Reminder> CancelAsync(string id, CancellationToken ct) => Task.FromResult(Record with { Status = "cancelled" });
    public Task<Reminder> SnoozeAsync(string id, int seconds, CancellationToken ct) { Due = Due.AddSeconds(seconds); return Task.FromResult(Record); }
}
