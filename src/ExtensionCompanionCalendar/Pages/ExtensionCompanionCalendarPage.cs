// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Linq;
using System.Timers;
using Microsoft.CommandPalette.Extensions;
using Microsoft.CommandPalette.Extensions.Toolkit;

namespace ExtensionCompanionCalendar;

internal sealed partial class ExtensionCompanionCalendarPage : ListPage
{
    private readonly Timer _timer;
    private IListItem[] _agendaItems = [];

    public ExtensionCompanionCalendarPage()
    {
        Icon = IconHelpers.FromRelativePath("Assets\\CalendarIcon.png");
        Title = "M365 Companion Calendar";
        Name = "Open";

        RefreshAgenda();
        _timer = new Timer(60_000);
        _timer.Elapsed += (_, _) =>
        {
            RefreshAgenda();
            RaiseItemsChanged(_agendaItems.Length);
        };
        _timer.Start();
    }

    private void RefreshAgenda()
    {
        // Already sorted chronologically by the companion app (see AgendaWriter); the standalone
        // "next meeting" status (used on the Dock) is intentionally not mixed into this list - it
        // isn't itself a row in the day's timeline, and showing it first was confusing next to
        // the real chronological agenda below it.
        _agendaItems = NextMeetingStore.TryReadToday()
            .Select(m => (IListItem)new MeetingListItem(m))
            .ToArray();
    }

    public override IListItem[] GetItems()
    {
        if (_agendaItems.Length > 0)
        {
            return _agendaItems;
        }

        // No agenda data yet (companion app hasn't fetched today's calendar, or there's nothing
        // scheduled): still give the user something actionable instead of a blank list.
        return [new ListItem(new OpenCompanionCommand()) { Title = "Open calendar", Subtitle = "No meetings loaded yet - open the companion app to fetch today's agenda" }];
    }
}

