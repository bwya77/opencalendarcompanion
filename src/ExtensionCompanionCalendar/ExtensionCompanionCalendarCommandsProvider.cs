// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using Microsoft.CommandPalette.Extensions;
using Microsoft.CommandPalette.Extensions.Toolkit;

namespace ExtensionCompanionCalendar;

public partial class ExtensionCompanionCalendarCommandsProvider : CommandProvider
{
    private readonly ICommandItem[] _commands;
    private readonly ICommandItem _dockBand;
    private readonly SettingsManager _settingsManager = new();
    private readonly CalendarStatusItem _dockStatusItem = new();

    public ExtensionCompanionCalendarCommandsProvider()
    {
        DisplayName = "M365 Companion Calendar";
        Icon = IconHelpers.FromRelativePath("Assets\\CalendarIcon.png");
        Id = "com.microsoft.extensioncompanioncalendar";

        _commands = [
            new CommandItem(new ExtensionCompanionCalendarPage())
            {
                Title = DisplayName,
                Icon = IconHelpers.FromRelativePath("Assets\\CalendarIcon.png"),
                MoreCommands = [new CommandContextItem(_settingsManager.Settings.SettingsPage)],
            },
        ];

        // Pinning this to the Command Palette Dock opens the same taskbar companion app the
        // "Open calendar" list item does, and its text live-updates with the next meeting.
        _dockBand = new WrappedDockItem(
            [_dockStatusItem],
            "com.microsoft.extensioncompanioncalendar.quicklinks",
            DisplayName);

        Settings = _settingsManager.Settings;
    }

    public override ICommandItem[] TopLevelCommands()
    {
        return _commands;
    }

    public override ICommandItem[]? GetDockBands()
    {
        return [_dockBand];
    }
}
