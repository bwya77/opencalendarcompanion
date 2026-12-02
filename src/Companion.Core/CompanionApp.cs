// Fix: a click on the taskbar button, tray icon, or a pinned-icon relaunch that arrived while the
// companion window was still starting up (WebView2/OWA sign-in still initializing) used to be
// silently dropped by "popup?.ShowPopup(...)" because popup was still null at that point - the app
// never appeared to open. Such requests are now queued and replayed once the popup finishes
// initializing. See RequestShow/showQueued/queuedShowAt below.
//
// Second fix: a relaunch from a pinned taskbar icon or the Command Palette Dock runs as a brand
// new, short-lived process (see the "!first" branch below) that just signals the already-running
// instance and exits - it never itself shows a window. That new process's Cursor.Position, read
// right as it starts, is about as close to the original click as you can get; but it was being
// captured and then thrown away, and the ALREADY-RUNNING instance was re-reading Cursor.Position
// itself later, after the signal round-trip (process launch, mutex check, event set/wait,
// threadpool dispatch, UI thread marshal) - by which point the mouse may have moved, especially if
// that instance was slow to respond (e.g. still cold-starting). The position is now written to a
// small shared memory segment by the relaying process and read back by the running instance,
// instead of being re-sampled.

using System.IO.MemoryMappedFiles;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace Companion;

public static class CompanionApp
{
    // configure wires the app's own web messages onto the popup before it loads.
    public static void Run(AppInfo app, Action<PopupForm, OwaTokenProvider> configure)
    {
        // When launched from a pinned taskbar icon or the Dock, the cursor is still on/near
        // whatever was clicked; remember it so the popup opens there once it's ready.
        var launchPoint = Cursor.Position;
        using var mutex = new Mutex(true, $@"Local\{app.Id}", out var first);
        using var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\{app.Id}.Show");
        using var toggleSignal = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\{app.Id}.Toggle");
        using var showAtMap = ShowAtMap.Open(app.Id);
        if (!first)
        {
            // Relay the request to the already-running instance, then exit. --toggle is used by
            // command-driven launches (Command Palette list item / Dock) that have no native
            // taskbar window of their own to click, so "open it again" should collapse it if it's
            // already open - unlike a pinned taskbar icon relaunch, which should always show it.
            showAtMap.Write(launchPoint);
            if (Environment.GetCommandLineArgs().Contains("--toggle")) toggleSignal.Set();
            else showSignal.Set();
            return;
        }
        using var exitSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ExitSignalName(app.Id));
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        var background = Environment.GetCommandLineArgs().Contains("--background");
        Application.Run(new TrayContext(app, configure, showSignal, toggleSignal, exitSignal, showAtMap, background ? null : launchPoint));
    }

    // Lets the updater close a sibling app so its exe isn't locked while files are replaced.
    internal static string ExitSignalName(string id) => $@"Local\{id}.Exit";
}

// A tiny (8-byte) named shared memory segment carrying the single most recent cross-process
// "show/toggle at this point" request. Simpler than a pipe for passing two ints, and avoids the
// re-sampling problem described above.
sealed class ShowAtMap : IDisposable
{
    readonly MemoryMappedFile map;

    ShowAtMap(MemoryMappedFile map) => this.map = map;

    public static ShowAtMap Open(string appId) => new(MemoryMappedFile.CreateOrOpen($@"Local\{appId}.ShowAt", 8));

    public void Write(Point p)
    {
        using var accessor = map.CreateViewAccessor();
        accessor.Write(0, p.X);
        accessor.Write(4, p.Y);
    }

    public Point Read()
    {
        using var accessor = map.CreateViewAccessor();
        return new Point(accessor.ReadInt32(0), accessor.ReadInt32(4));
    }

    public void Dispose() => map.Dispose();
}

sealed class TrayContext : ApplicationContext
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string PrefsKey = @"Software\OpenCompanion\Preferences";

    readonly AppInfo app;
    readonly Action<PopupForm, OwaTokenProvider> configure;
    readonly NotifyIcon tray;
    readonly ShowAtMap showAtMap;
    OwaTokenProvider? tokens;
    PopupForm? popup;

    // A show request (tray click, taskbar relaunch signal, menu item) that arrived before
    // PopupForm finished initializing. Replayed once popup is ready; see StartAsync.
    bool showQueued;
    Point? queuedShowAt;

    public TrayContext(AppInfo app, Action<PopupForm, OwaTokenProvider> configure, EventWaitHandle showSignal, EventWaitHandle toggleSignal, EventWaitHandle exitSignal, ShowAtMap showAtMap, Point? showAt)
    {
        this.app = app;
        this.configure = configure;
        this.showAtMap = showAtMap;
        if (IsStartupEnabled()) SetStartup(true); // keep the Run entry pointing at this exe with --background
        var startup = new ToolStripMenuItem("Start with Windows") { Checked = IsStartupEnabled(), CheckOnClick = true };
        startup.CheckedChanged += (_, _) => SetStartup(startup.Checked);
        var hideFromTaskbar = new ToolStripMenuItem("Hide from taskbar")
        {
            Checked = IsHiddenFromTaskbar(),
            CheckOnClick = true,
            ToolTipText = "Keep it reachable from the tray icon and the Command Palette Dock, without its own taskbar button.",
        };
        hideFromTaskbar.CheckedChanged += (_, _) => SetHiddenFromTaskbar(hideFromTaskbar.Checked);
        var menu = new ContextMenuStrip();
        menu.Items.Add($"{app.OpenLabel}\tCtrl+Alt+{app.Hotkey}", null, (_, _) => RequestShow(Cursor.Position));
        menu.Items.Add("Refresh", null, (_, _) => popup?.RequestRefresh());
        menu.Items.Add("Sign in...", null, (_, _) => { tokens?.ShowForSignIn(); popup?.RequestRefresh(); });
        menu.Items.Add(startup);
        menu.Items.Add(hideFromTaskbar);
        menu.Items.Add("Switch account...", null, async (_, _) => { if (tokens != null) await tokens.SwitchAccountAsync(); popup?.RequestRefresh(); });
        menu.Items.Add("Check for updates...", null, async (_, _) => await Updater.CheckAsync(app, interactive: true));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitThread());

        tray = new NotifyIcon { Icon = AppIcon.Get(), Text = app.Name, ContextMenuStrip = menu, Visible = true };
        // Capture the cursor position right here, synchronously, at the moment of the click -
        // not later when the popup actually appears. If PopupForm isn't initialized yet (first
        // click after a long idle: cold WebView2/sign-in startup can take seconds), RequestShow
        // just queues this position; without capturing it now, the eventual ShowPopup would fall
        // back to re-reading Cursor.Position whenever it finally runs, which by then reflects
        // wherever the mouse has since moved to, not where the user actually clicked.
        tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) { var at = Cursor.Position; if (popup != null) popup.Toggle(at); else RequestShow(at); } };
        var sync = SynchronizationContext.Current!;
        // The point read here is whatever the relaying (second, short-lived) process wrote right
        // as it launched - i.e. close to the original click - not this (already-running)
        // instance's current Cursor.Position, which could be stale by the time it gets scheduled.
        ThreadPool.RegisterWaitForSingleObject(showSignal, (_, _) => { var at = this.showAtMap.Read(); sync.Post(_ => RequestShow(at), null); }, null, -1, false);
        ThreadPool.RegisterWaitForSingleObject(toggleSignal, (_, _) => { var at = this.showAtMap.Read(); sync.Post(_ => RequestToggle(at), null); }, null, -1, false);
        ThreadPool.RegisterWaitForSingleObject(exitSignal, (_, _) => sync.Post(_ => ExitThread(), null), null, -1, true);
        _ = StartAsync(showAt);
        _ = Updater.CheckAsync(app, interactive: false);
    }

    // Shows the popup now if it's ready, otherwise queues the request so a click that arrives
    // during startup (WebView2/OWA sign-in still initializing) isn't silently lost.
    void RequestShow(Point? at)
    {
        if (popup != null) { popup.ShowPopup(at); return; }
        showQueued = true;
        queuedShowAt = at;
    }

    // Hides the popup if it's currently open, shows it otherwise (used by command-driven
    // relaunches like the Command Palette Dock, which have no taskbar window to toggle natively).
    void RequestToggle(Point at)
    {
        if (popup != null) { popup.Toggle(at); return; }
        showQueued = true;
        queuedShowAt = at;
    }

    async Task StartAsync(Point? showAt)
    {
        try
        {
            var env = await CoreWebView2Environment.CreateAsync(null, app.DataFolder,
                new CoreWebView2EnvironmentOptions { AllowSingleSignOnUsingOSPrimaryAccount = true });
            tokens = new OwaTokenProvider(env, app);
            await tokens.InitAsync();
            popup = new PopupForm(app) { ShowInTaskbar = !IsHiddenFromTaskbar() };
            configure(popup, tokens);
            // PopupForm cancels user-initiated closes (see its FormClosing handler) and hides
            // instead, so FormClosed here only ever fires from an actual app-initiated exit
            // (e.g. Dispose() during ExitThreadCore) - nothing to wire up for that.
            await popup.InitAsync(env);
            if (showQueued) { popup.ShowPopup(queuedShowAt); showQueued = false; }
            else if (showAt != null) popup.ShowPopup(showAt);
        }
        catch (WebView2RuntimeNotFoundException)
        {
            MessageBox.Show($"{app.Name} needs the Microsoft Edge WebView2 Runtime.\n\nhttps://go.microsoft.com/fwlink/p/?LinkId=2124703", app.Name);
            ExitThread();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"{app.Name} couldn't start.\n\n" + ex.Message, app.Name);
            ExitThread();
        }
    }

    bool IsStartupEnabled() => Registry.CurrentUser.OpenSubKey(RunKey)?.GetValue(app.Id) != null;

    void SetStartup(bool on)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) key.SetValue(app.Id, $"\"{Environment.ProcessPath}\" --background");
        else key.DeleteValue(app.Id, false);
    }

    bool IsHiddenFromTaskbar() => (int?)Registry.CurrentUser.OpenSubKey(PrefsKey)?.GetValue($"{app.Id}.HideFromTaskbar") == 1;

    void SetHiddenFromTaskbar(bool hidden)
    {
        using var key = Registry.CurrentUser.CreateSubKey(PrefsKey);
        key.SetValue($"{app.Id}.HideFromTaskbar", hidden ? 1 : 0, RegistryValueKind.DWord);
        popup?.ApplyTaskbarVisibility(!hidden);
    }

    protected override void ExitThreadCore()
    {
        tray.Visible = false;
        tray.Dispose();
        popup?.Dispose();
        tokens?.Dispose();
        base.ExitThreadCore();
    }
}
