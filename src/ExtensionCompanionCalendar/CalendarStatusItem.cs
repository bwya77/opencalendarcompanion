// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Timers;
using Microsoft.CommandPalette.Extensions.Toolkit;

namespace ExtensionCompanionCalendar;

// A list item that stays current: it shows the next upcoming meeting (from the companion app's
// NextMeetingStore snapshot) and refreshes itself periodically, same pattern as the "Live-Updating
// Dock Band" example in the add-dock-band skill, but backed by an actionable command (clicking it
// opens/collapses the companion app) instead of a NoOpCommand.
internal sealed partial class CalendarStatusItem : ListItem
{
    private readonly Timer _timer;

    public CalendarStatusItem()
        : base(new OpenCompanionCommand())
    {
        Icon = IconHelpers.FromRelativePath("Assets\\CalendarIcon.png");
        Refresh();

        _timer = new Timer(60_000);
        _timer.Elapsed += (_, _) => Refresh();
        _timer.Start();
    }

    private void Refresh()
    {
        var status = NextMeetingStore.Describe(NextMeetingStore.TryRead(), "M365 Companion Calendar");
        Title = status.Title;
        Subtitle = status.Subtitle;
    }
}
