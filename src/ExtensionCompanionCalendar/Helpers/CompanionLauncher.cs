// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Diagnostics;
using System.IO;

namespace ExtensionCompanionCalendar;

// Launches (or, if it's already running, signals open/focus via its own single-instance mutex -
// see Companion.CompanionApp.Run) the OpenCalendarCompanion.exe taskbar companion app.
internal static class CompanionLauncher
{
    private const string ExeName = "OpenCalendarCompanion.exe";

    // Where the companion exe can be found, checked in order: next to this extension's own exe
    // (when published side-by-side), then the default portable install location documented in
    // the companion app's README.
    private static string[] CandidatePaths() =>
    [
        Path.Combine(AppContext.BaseDirectory, ExeName),
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs",
            "OpenCompanion",
            ExeName),
    ];

    public static bool TryOpen(out string? error)
    {
        foreach (var path in CandidatePaths())
        {
            if (!File.Exists(path))
            {
                continue;
            }

            try
            {
                // --toggle: if the companion is already running, collapse it instead of always
                // bringing it forward - the Command Palette list item/Dock have no native
                // taskbar window to click a second time, so this is how "click it again" works.
                Process.Start(new ProcessStartInfo(path, "--toggle") { UseShellExecute = true });
                error = null;
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        error = $"Couldn't find {ExeName}. Install it from https://github.com/shanselman/opencalendarcompanion or place it next to this extension.";
        return false;
    }
}
