// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using Microsoft.CommandPalette.Extensions;
using Microsoft.CommandPalette.Extensions.Toolkit;

namespace ExtensionCompanionCalendar;

// One row in today's agenda. Clicking it joins the meeting directly when a join link is
// available (falling back to opening it in Outlook on the web); "Join" and "Open in Outlook"
// are also available explicitly via the item's context menu.
internal sealed partial class MeetingListItem : ListItem
{
    public MeetingListItem(MeetingItem meeting)
        : base(PrimaryCommand(meeting))
    {
        Icon = IconHelpers.FromRelativePath("Assets\\CalendarIcon.png");
        Title = meeting.Subject;

        var now = DateTime.Now;
        var timeRange = $"{meeting.Start:h:mm tt} - {meeting.End:h:mm tt}";
        var location = meeting.Location is { Length: > 0 } loc ? $" · {loc}" : "";

        if (now >= meeting.End)
        {
            // Already over: keep it visible (so the day's full agenda stays in one place) but
            // visually de-emphasized, since there's nothing left to click Join on.
            Subtitle = $"{timeRange}{location}";
            Tags = [new Tag("Ended") { Foreground = ColorHelpers.FromRgb(0x61, 0x61, 0x61), Background = ColorHelpers.Transparent() }];
        }
        else if (now >= meeting.Start)
        {
            var minutesLeft = Math.Max(1, (int)Math.Ceiling((meeting.End - now).TotalMinutes));
            Subtitle = $"{timeRange} · ends in {minutesLeft}m{location}";
            Tags = [new Tag("Now") { Foreground = ColorHelpers.FromRgb(0xFF, 0xFF, 0xFF), Background = ColorHelpers.FromRgb(0xC5, 0x0F, 0x1F) }];
        }
        else
        {
            var minutesUntil = (int)Math.Round((meeting.Start - now).TotalMinutes);
            var soon = minutesUntil <= 60 ? $" · in {minutesUntil}m" : "";
            Subtitle = $"{timeRange}{soon}{location}";
        }

        var more = new List<CommandContextItem>();
        if (meeting.JoinUrl is { Length: > 0 } joinUrl)
        {
            more.Add(new CommandContextItem(new OpenUrlCommand(joinUrl)) { Title = "Join" });
        }

        if (meeting.WebLink is { Length: > 0 } webLink)
        {
            more.Add(new CommandContextItem(new OpenUrlCommand(webLink)) { Title = "Open in Outlook" });
        }

        MoreCommands = [.. more];
    }

    private static ICommand PrimaryCommand(MeetingItem meeting) => meeting switch
    {
        { JoinUrl: { Length: > 0 } join } => new OpenUrlCommand(join),
        { WebLink: { Length: > 0 } link } => new OpenUrlCommand(link),
        _ => new NoOpCommand(),
    };
}
