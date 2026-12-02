// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace ExtensionCompanionCalendar;

internal sealed record NextMeetingInfo(string? Subject, DateTime? Start, DateTime? End, bool HasJoin);

// One entry in today's agenda, as written by OpenCalendarCompanion's AgendaWriter.
internal sealed record MeetingItem(string Subject, DateTime Start, DateTime End, string? JoinUrl, string? WebLink, string? Location);

// A compact status to show on the Dock (very little horizontal space) and in the list item
// (plenty of room for the full subject).
internal readonly record struct MeetingStatus(string Title, string Subtitle);

// Reads the small agenda snapshot that OpenCalendarCompanion.exe writes after each successful
// calendar fetch (see AgendaWriter in OpenCalendarCompanion's Program.cs). This lets the extension
// show live calendar status and a joinable agenda without duplicating the companion app's
// WebView2/OWA sign-in stack.
internal static class NextMeetingStore
{
    private const string FileName = "next-meeting.json";
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(30);

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "OpenCalendarCompanion",
        FileName);

    private static JsonElement? TryReadRoot()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(FilePath));
            var root = doc.RootElement.Clone();

            var writtenAt = root.TryGetProperty("writtenAt", out var w) && DateTime.TryParse(w.GetString(), out var wa)
                ? wa.ToUniversalTime()
                : DateTime.MinValue;

            // Stale data (companion app not running, or hasn't refreshed recently) is treated as
            // unknown rather than shown/acted on as if it were current.
            if (DateTime.UtcNow - writtenAt > StaleAfter)
            {
                return null;
            }

            return root;
        }
        catch
        {
            return null;
        }
    }

    public static NextMeetingInfo? TryRead()
    {
        if (TryReadRoot() is not { } root || !root.TryGetProperty("next", out var next) || next.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        string? subject = next.TryGetProperty("subject", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
        DateTime? start = next.TryGetProperty("start", out var st) && st.ValueKind == JsonValueKind.String && DateTime.TryParse(st.GetString(), out var sv) ? sv : null;
        DateTime? end = next.TryGetProperty("end", out var en) && en.ValueKind == JsonValueKind.String && DateTime.TryParse(en.GetString(), out var ev) ? ev : null;
        var hasJoin = next.TryGetProperty("hasJoin", out var hj) && hj.ValueKind == JsonValueKind.True;

        return new NextMeetingInfo(subject, start, end, hasJoin);
    }

    public static IReadOnlyList<MeetingItem> TryReadToday()
    {
        if (TryReadRoot() is not { } root || !root.TryGetProperty("today", out var today) || today.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var items = new List<MeetingItem>();
        foreach (var e in today.EnumerateArray())
        {
            var subject = e.TryGetProperty("subject", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
            if (string.IsNullOrEmpty(subject))
            {
                continue;
            }

            if (!(e.TryGetProperty("start", out var st) && st.ValueKind == JsonValueKind.String && DateTime.TryParse(st.GetString(), out var start)))
            {
                continue;
            }

            if (!(e.TryGetProperty("end", out var en) && en.ValueKind == JsonValueKind.String && DateTime.TryParse(en.GetString(), out var end)))
            {
                continue;
            }

            var joinUrl = e.TryGetProperty("joinUrl", out var j) && j.ValueKind == JsonValueKind.String ? j.GetString() : null;
            var webLink = e.TryGetProperty("webLink", out var wl) && wl.ValueKind == JsonValueKind.String ? wl.GetString() : null;
            var location = e.TryGetProperty("location", out var loc) && loc.ValueKind == JsonValueKind.String ? loc.GetString() : null;
            items.Add(new MeetingItem(subject, start, end, joinUrl, webLink, location));
        }

        return items;
    }

    // Produces a compact status for the current snapshot. The Dock has very little room, so the
    // Title is kept to a glance-able word or short time ("Now", "5m", "2:00 PM") with the full
    // subject moved to Subtitle (shown in the list item, and as a tooltip on the Dock button).
    public static MeetingStatus Describe(NextMeetingInfo? info, string fallbackTitle)
    {
        if (info?.Subject is not { Length: > 0 } subject || info.Start is not { } start || info.End is not { } end)
        {
            return new MeetingStatus(fallbackTitle, "No upcoming meetings");
        }

        var now = DateTime.Now;
        var joinHint = info.HasJoin ? " · Join available" : "";

        if (now >= start && now < end)
        {
            var minutesLeft = Math.Max(1, (int)Math.Ceiling((end - now).TotalMinutes));
            return new MeetingStatus("Now", $"{subject} · {minutesLeft}m left{joinHint}");
        }

        var untilStart = start - now;
        if (untilStart.TotalMinutes <= 60)
        {
            var minutes = Math.Max(0, (int)Math.Round(untilStart.TotalMinutes));
            var title = minutes == 0 ? "Now" : $"in {minutes}m";
            return new MeetingStatus(title, $"{subject}{joinHint}");
        }

        var shortTime = start.Date == now.Date ? start.ToString("h:mm tt")
            : start.Date == now.Date.AddDays(1) ? "Tomorrow"
            : start.ToString("ddd");
        return new MeetingStatus(shortTime, $"{subject}{joinHint}");
    }
}
