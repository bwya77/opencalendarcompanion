using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;

namespace Companion;

// The borderless popup, like the original companion apps. It lives on the taskbar:
// "hidden" means minimized, so its taskbar button (pinnable) is always there. Clicking the
// button restores it right above the button; clicking it again or clicking away minimizes it.
public sealed class PopupForm : Form
{
    const int HotkeyId = 1;
    const int WM_SYSCOMMAND = 0x0112, SC_MINIMIZE = 0xF020, SC_RESTORE = 0xF120;
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    readonly WebView2 view = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(0x1F, 0x1F, 0x1F) };
    readonly AppInfo app;
    DateTime lastHidden;
    bool restoring;

    // Fallback for "click away to collapse" when the popup was shown via a cross-process signal
    // (e.g. the Command Palette Dock) rather than a click inside this process. Windows can
    // silently refuse to grant real OS foreground/active status to a background-thread-triggered
    // Activate() call, so Deactivate never fires in that case. Rather than fight the OS over
    // foreground ownership (tried AttachThreadInput/SetForegroundWindow - it worked but then
    // fought with the Dock's own focus handling, causing a rapid show/hide flicker), a low-level
    // mouse hook just watches where clicks land, independent of which window currently has focus.
    IntPtr mouseHook;
    NativeMethods.LowLevelMouseProc? mouseProc; // field: keeps the delegate alive for the hook's lifetime

    // Handles the app's own web messages (anything the shared host doesn't): (type, message).
    public Func<string, JsonElement, Task>? AppMessage;

    public PopupForm(AppInfo app)
    {
        this.app = app;
        Text = app.Name;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = true;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.FromArgb(0x1F, 0x1F, 0x1F);
        Icon = AppIcon.Get();
        Controls.Add(view);
        if (Environment.GetEnvironmentVariable("OCC_PIN") != "1") Deactivate += (_, _) => HidePopup();
        // Closing the window (Alt+F4, or "Close window" from its taskbar button) just hides it,
        // the same as clicking away - the app keeps running in the tray and stays reachable from
        // the Command Palette Dock/tray icon/hotkey. Only "Exit" in the tray menu truly quits.
        FormClosing += (_, e) =>
        {
            if (e.CloseReason != CloseReason.UserClosing) return;
            e.Cancel = true;
            HidePopup();
        };
    }

    // WS_MINIMIZEBOX | WS_SYSMENU let the taskbar button minimize and restore a borderless window.
    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            // WS_MINIMIZEBOX | WS_SYSMENU let the taskbar button minimize/restore this borderless
            // window, but per Win32 docs WS_SYSMENU is only meant to be combined with WS_CAPTION -
            // on some Windows builds the OS compensates by drawing a minimal caption (with visible
            // minimize/maximize/close buttons) anyway, which is exactly the stray title bar this
            // is meant to avoid. Explicitly clearing WS_CAPTION (and WS_BORDER/WS_DLGFRAME, which
            // compose it) after adding the other bits keeps it truly borderless regardless.
            cp.Style = (cp.Style | 0x00020000 | 0x00080000) & ~0x00C00000;
            return cp;
        }
    }

    public bool IsOpen => Visible && WindowState != FormWindowState.Minimized;

    public async Task InitAsync(CoreWebView2Environment env)
    {
        Opacity = 0;
        Location = new Point(-20000, -20000);
        Size = new Size(420, 720);
        Show();
        await view.EnsureCoreWebView2Async(env);
        var cw = view.CoreWebView2;
        cw.AddWebResourceRequestedFilter($"https://{app.VirtualHost}/*", CoreWebView2WebResourceContext.All);
        cw.WebResourceRequested += (_, e) => e.Response = ServeEmbedded(env, app, e.Request.Uri);
        cw.Settings.AreDefaultContextMenusEnabled = false;
        cw.Settings.IsStatusBarEnabled = false;
        cw.Settings.AreDevToolsEnabled = Debugger.IsAttached || Environment.GetEnvironmentVariable("OCC_DEVTOOLS") == "1";
        cw.Settings.IsZoomControlEnabled = false;
        cw.WebMessageReceived += OnMessage;
        cw.NewWindowRequested += (_, e) => { e.Handled = true; OpenUrl(e.Uri); };
        cw.Navigate($"https://{app.VirtualHost}/index.html");
        WindowState = FormWindowState.Minimized;
        Opacity = 1;

        var corner = 2; // DWMWCP_ROUND
        DwmSetWindowAttribute(Handle, 33, ref corner, sizeof(int));
        RegisterHotKey(Handle, HotkeyId, 0x0001 | 0x0002 | 0x4000, (uint)app.Hotkey); // Ctrl+Alt+key, no repeat
    }

    static CoreWebView2WebResourceResponse ServeEmbedded(CoreWebView2Environment env, AppInfo app, string url)
    {
        var path = new Uri(url).AbsolutePath.TrimStart('/');
        var stream = app.Resources.GetManifestResourceStream("wwwroot/" + path);
        if (stream == null) return env.CreateWebResourceResponse(null, 404, "Not Found", "");
        var type = Path.GetExtension(path) switch
        {
            ".html" => "text/html", ".css" => "text/css", ".js" => "text/javascript",
            ".svg" => "image/svg+xml", ".png" => "image/png", _ => "application/octet-stream",
        };
        return env.CreateWebResourceResponse(stream, 200, "OK", $"Content-Type: {type}; charset=utf-8");
    }

    public void Toggle(Point? at = null)
    {
        if (IsOpen) { HidePopup(); return; }
        // Clicking the tray icon deactivates (minimizes) us first; don't immediately re-show.
        if ((DateTime.UtcNow - lastHidden).TotalMilliseconds < 300) return;
        ShowPopup(at ?? Cursor.Position);
    }

    Point? lastAnchor;

    // anchor: where the user clicked (taskbar button, tray icon, a pinned launcher, or a Dock
    // item - the Command Palette Dock isn't an OS-registered appbar, so it can sit on any edge
    // independent of the real taskbar). With no anchor, the popup falls back to a screen corner.
    public void ShowPopup(Point? anchor = null)
    {
        var screen = Screen.FromPoint(anchor ?? lastAnchor ?? Cursor.Position);
        var wa = screen.WorkingArea;
        var scale = DeviceDpi / 96.0;
        var margin = (int)(12 * scale);
        var w = (int)(420 * scale);
        var h = Math.Min((int)(720 * scale), wa.Height - margin * 2);

        // Fallback corner (used only when there's no anchor, e.g. the hotkey): dock to whichever
        // edge has the *larger* OS working-area inset, not merely "any inset at all". A plain
        // nonzero-inset check wrongly treats any sliver of top-of-screen chrome (an RDP/AVD
        // connection bar, a corporate overlay, etc.) as if the taskbar were docked to the top,
        // pinning the popup there even when the real (and much larger) taskbar inset is on the
        // bottom. Comparing magnitudes picks the edge the taskbar is actually on.
        var leftInset = wa.Left - screen.Bounds.Left;
        var topInset = wa.Top - screen.Bounds.Top;
        var rightInset = screen.Bounds.Right - wa.Right;
        var bottomInset = screen.Bounds.Bottom - wa.Bottom;
        var x = leftInset > rightInset ? wa.Left + margin : wa.Right - w - margin;
        var y = topInset > bottomInset ? wa.Top + margin : wa.Bottom - h - margin;

        if (anchor is { } a && screen.Bounds.Contains(a)) lastAnchor = a;
        else if (anchor != null) lastAnchor = null;
        if (lastAnchor is { } p && screen.Bounds.Contains(p))
        {
            // Open right where the user clicked (both axes), clamped so it stays fully on screen.
            // Not restricted to clicks literally inside the OS taskbar strip: a Dock pinned to a
            // different edge than the taskbar (e.g. top Dock, bottom taskbar) still anchors here.
            x = Math.Clamp(p.X - w / 2, wa.Left + margin, wa.Right - w - margin);
            y = Math.Clamp(p.Y - h / 2, wa.Top + margin, wa.Bottom - h - margin);
        }

        // Cloak while restoring so the window doesn't flash at its old spot or play the restore animation.
        Cloak(true);
        restoring = true;
        if (!Visible) Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Bounds = new Rectangle(x, y, w, h);
        restoring = false;
        Cloak(false);
        Activate();
        view.Focus();
        InstallMouseHook();
        Post(new { type = "shown" });
    }

    // Installed only while the popup is open; watches for a left/right click landing outside the
    // popup's bounds and hides it, regardless of which window the OS currently considers active -
    // sidesteps the foreground-ownership fight entirely instead of trying to win it.
    void InstallMouseHook()
    {
        if (mouseHook != IntPtr.Zero) return;
        mouseProc = HookCallback;
        using var curModule = System.Diagnostics.Process.GetCurrentProcess().MainModule!;
        mouseHook = NativeMethods.SetWindowsHookEx(NativeMethods.WH_MOUSE_LL, mouseProc, NativeMethods.GetModuleHandle(curModule.ModuleName), 0);
    }

    void RemoveMouseHook()
    {
        if (mouseHook == IntPtr.Zero) return;
        NativeMethods.UnhookWindowsHookEx(mouseHook);
        mouseHook = IntPtr.Zero;
        mouseProc = null;
    }

    IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && (wParam == NativeMethods.WM_LBUTTONDOWN || wParam == NativeMethods.WM_RBUTTONDOWN))
        {
            var data = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
            var pt = new Point(data.pt.x, data.pt.y);
            if (IsOpen && !Bounds.Contains(pt)) BeginInvoke(HidePopup);
        }
        return NativeMethods.CallNextHookEx(mouseHook, nCode, wParam, lParam);
    }

    public void HidePopup()
    {
        if (!IsOpen) return;
        // Minimizing only disappears cleanly when there's a taskbar button to collapse into. With
        // "Hide from taskbar" on, there's nothing to animate into, so WindowState = Minimized can
        // instead leave the window sitting rendered in a corner of the desktop. Use a real Hide()
        // in that case; otherwise keep minimizing (so the taskbar button, when present, behaves
        // the normal way).
        if (ShowInTaskbar) WindowState = FormWindowState.Minimized;
        else Hide();
        lastHidden = DateTime.UtcNow;
        RemoveMouseHook();
    }

    // Applies a new "show its own taskbar button" preference. If the popup is currently hidden,
    // normalizes however it was hidden under the old mode (Minimized vs. simply not Visible) to
    // match the new one, so toggling the setting mid-session can't leave a minimized-but-taskbar-
    // less window stuck visible (see HidePopup above for why that happens).
    public void ApplyTaskbarVisibility(bool showInTaskbar)
    {
        if (IsOpen)
        {
            ShowInTaskbar = showInTaskbar;
            return;
        }

        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        ShowInTaskbar = showInTaskbar;
        Hide();
    }

    void Cloak(bool on)
    {
        var v = on ? 1 : 0;
        DwmSetWindowAttribute(Handle, 13, ref v, sizeof(int)); // DWMWA_CLOAK
    }

    FormWindowState lastState;

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        // Restored by something other than WM_SYSCOMMAND (e.g. Alt+Tab): put it in the right place.
        if (!restoring && lastState == FormWindowState.Minimized && WindowState == FormWindowState.Normal)
            BeginInvoke(() => ShowPopup());
        lastState = WindowState;
    }

    public void RequestRefresh() => Post(new { type = "refresh" });

    public void Post(object message)
    {
        if (view.CoreWebView2 != null) view.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(message, Json));
    }

    public static string Str(JsonElement m, string name) =>
        m.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    async void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        using var doc = JsonDocument.Parse(e.WebMessageAsJson);
        var m = doc.RootElement;
        var type = Str(m, "type");
        switch (type)
        {
            case "join": Join(Str(m, "url")); break;
            case "open": OpenUrl(Str(m, "url")); break;
            case "copy":
                try { if (Str(m, "text").Length > 0) Clipboard.SetText(Str(m, "text")); }
                catch (ExternalException) { } // clipboard held by another app
                break;
            case "mail": OpenUrl(MailtoUrl(Str(m, "to"), Str(m, "subject"))); break;
            case "hide": HidePopup(); break;
            default:
                if (AppMessage != null) await AppMessage(type, m.Clone());
                break;
        }
    }

    // Replies to a {type, id} request with {type:"data", id, ...result} or {type:"error", id, message}.
    public async Task ReplyAsync(JsonElement m, Func<Task<object>> work)
    {
        var id = m.TryGetProperty("id", out var v) ? v.GetInt32() : 0;
        try { Post(new { type = "data", id, data = await work() }); }
        catch (Exception ex) { Post(new { type = "error", id, message = ex.Message }); }
    }

    public static void Join(string url)
    {
        // Prefer the Teams desktop client when it's installed; otherwise the browser handles it.
        if (url.StartsWith("https://teams.microsoft.com/", StringComparison.OrdinalIgnoreCase) && Registry.ClassesRoot.OpenSubKey("msteams") != null)
            url = "msteams:" + url["https:".Length..];
        OpenUrl(url);
    }

    internal static string MailtoUrl(string to, string subject) =>
        "mailto:" + Uri.EscapeDataString(to).Replace("%40", "@", StringComparison.OrdinalIgnoreCase) +
        "?subject=" + Uri.EscapeDataString(subject);

    public static void OpenUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http" or "mailto" or "msteams")) return;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x0312 && m.WParam == HotkeyId) { if (IsOpen) HidePopup(); else ShowPopup(); return; } // WM_HOTKEY
        if (m.Msg == WM_SYSCOMMAND)
        {
            var cmd = (int)m.WParam & 0xFFF0;
            if (cmd == SC_MINIMIZE) { HidePopup(); return; }
            if (cmd == SC_RESTORE && WindowState == FormWindowState.Minimized)
            {
                // Clicking our taskbar button while open first deactivates (minimizes) us,
                // then the taskbar asks to restore. Treat that pair as "close".
                if ((DateTime.UtcNow - lastHidden).TotalMilliseconds >= 300) ShowPopup(Cursor.Position);
                return;
            }
        }
        base.WndProc(ref m);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        RemoveMouseHook();
        UnregisterHotKey(Handle, HotkeyId);
        base.OnFormClosed(e);
    }

    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
}

// Low-level mouse hook plumbing for PopupForm's "click outside collapses it" behavior.
static class NativeMethods
{
    public delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

    public const int WH_MOUSE_LL = 14;
    public static readonly IntPtr WM_LBUTTONDOWN = 0x0201;
    public static readonly IntPtr WM_RBUTTONDOWN = 0x0204;

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT { public int x; public int y; }

    [StructLayout(LayoutKind.Sequential)]
    public struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    public static extern IntPtr GetModuleHandle(string? lpModuleName);
}
