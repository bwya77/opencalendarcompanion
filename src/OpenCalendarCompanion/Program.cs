// Writes today's agenda (and which meeting is soonest/ongoing) to a known shared file after each
// successful calendar fetch (see AgendaWriter below). The Command Palette extension
// (src/ExtensionCompanionCalendar - a separate, lightweight process with no WebView2/OWA sign-in
// of its own) reads this to show live meeting status and a joinable list of today's meetings,
// without duplicating the sign-in/REST stack here.

using System.Reflection;
using System.Text.Json;
using Companion;

namespace OpenCalendarCompanion;

static class Program
{
    [STAThread]
    static void Main()
    {
        var app = new AppInfo("OpenCalendarCompanion", "Open Calendar Companion", "Open calendar",
            "https://outlook.office.com/calendar/view/day", Keys.C, Assembly.GetExecutingAssembly());
        CompanionApp.Run(app, (popup, tokens) =>
        {
            var source = new OutlookRestSource(tokens);
            popup.AppMessage = async (type, m) =>
            {
                switch (type)
                {
                    case "load":
                        var id = m.GetProperty("id").GetInt32();
                        try
                        {
                            var data = await source.GetAsync(DateTime.Parse(PopupForm.Str(m, "start")), DateTime.Parse(PopupForm.Str(m, "end")));
                            AgendaWriter.Write(data);
                            popup.Post(new { type = "data", id, data.Events, data.Categories });
                        }
                        catch (Exception ex)
                        {
                            popup.Post(new { type = "error", id, message = ex.Message });
                        }
                        break;
                    case "newEvent": PopupForm.OpenUrl("https://outlook.office.com/calendar/deeplink/compose"); break;
                }
            };
        });
    }
}

// Writes today's agenda (non-cancelled, non-declined, non-free, non-all-day meetings) plus which
// one is soonest/ongoing to %LOCALAPPDATA%\OpenCalendarCompanion\next-meeting.json. Best-effort:
// failures here must never break the calendar UI itself.
static class AgendaWriter
{
    public static void Write(CalendarData data)
    {
        try
        {
            var now = DateTime.Now;
            var todayStart = now.Date;
            var todayEnd = todayStart.AddDays(1);

            var today = data.Events
                .Where(e => !e.IsAllDay && !e.IsCancelled && e.Response != "Declined" && e.ShowAs != "Free")
                .Select(e => new { e.Subject, e.JoinUrl, e.WebLink, e.Location, Start = DateTime.Parse(e.Start), End = DateTime.Parse(e.End) })
                .Where(e => e.Start < todayEnd && e.End > todayStart)
                .OrderBy(e => e.Start)
                .ToList();

            var next = today.Where(e => e.End > now).OrderBy(e => e.Start).FirstOrDefault();

            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenCalendarCompanion");
            Directory.CreateDirectory(dir);
            var payload = new
            {
                writtenAt = DateTime.UtcNow.ToString("o"),
                next = next == null ? null : new
                {
                    subject = next.Subject,
                    start = next.Start.ToString("o"),
                    end = next.End.ToString("o"),
                    hasJoin = next.JoinUrl != null,
                },
                today = today.Select(e => new
                {
                    subject = e.Subject,
                    start = e.Start.ToString("o"),
                    end = e.End.ToString("o"),
                    joinUrl = e.JoinUrl,
                    webLink = e.WebLink,
                    location = e.Location,
                }).ToArray(),
            };
            File.WriteAllText(Path.Combine(dir, "next-meeting.json"), JsonSerializer.Serialize(payload));
        }
        catch
        {
            // Best-effort only; the extension falls back to generic text/an empty agenda if this file is missing or stale.
        }
    }
}

