// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using Microsoft.CommandPalette.Extensions;
using Microsoft.CommandPalette.Extensions.Toolkit;

namespace ExtensionCompanionCalendar;

// Opens the taskbar companion app. If it's already running, the companion app's own single-
// instance logic brings its popup to the front instead of starting a second copy.
internal sealed partial class OpenCompanionCommand : InvokableCommand
{
    public OpenCompanionCommand()
    {
        Id = "com.microsoft.extensioncompanioncalendar.open";
        Name = "Open M365 Companion Calendar";
        Icon = IconHelpers.FromRelativePath("Assets\\CalendarIcon.png");
    }

    public override CommandResult Invoke()
    {
        return CompanionLauncher.TryOpen(out var error)
            ? CommandResult.Dismiss()
            : CommandResult.ShowToast(error ?? "Couldn't open the companion app.");
    }
}
