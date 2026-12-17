using System.Net.Http;
using System.Diagnostics;
using System.Runtime.InteropServices;
using LolAi.Core;
using LolAi.Recognition;

namespace LolAi.Windows;

// Locates the League game window and copies its client area from the screen (GDI BitBlt).
// Works for borderless/windowed mode; exclusive fullscreen may return black frames.
// Read-only: no input is sent to the game and its process is never opened for memory access.
internal static class GameWindow
{
    // LOLAI_GAME_PROCESS overrides the process name for development tests (e.g. a --fake-game window).
    static readonly string ProcessName = Environment.GetEnvironmentVariable("LOLAI_GAME_PROCESS") is { Length: > 0 } n ? n : "League of Legends";
    static IntPtr cached;

    public static IntPtr Find()
    {
        if (cached != IntPtr.Zero && IsWindow(cached)) return cached;
        cached = IntPtr.Zero;
        var self = Environment.ProcessId;
        foreach (var p in Process.GetProcessesByName(ProcessName))
        {
            using (p)
                if (p.Id != self && p.MainWindowHandle != IntPtr.Zero) { cached = p.MainWindowHandle; break; }
        }
        return cached;
    }

    public static bool TryGetClientRect(IntPtr hwnd, out PixelRect rect)
    {
        rect = default;
        if (hwnd == IntPtr.Zero || IsIconic(hwnd) || !GetClientRect(hwnd, out var r)) return false;
        var origin = new POINT();
        if (!ClientToScreen(hwnd, ref origin)) return false;
        rect = new PixelRect(origin.X, origin.Y, r.Right - r.Left, r.Bottom - r.Top);
        return rect.Width >= 320 && rect.Height >= 240;
    }

    public static bool IsForeground(IntPtr hwnd, IntPtr overlay) =>
        GetForegroundWindow() is var f && (f == hwnd || (overlay != IntPtr.Zero && f == overlay));

    public static PixelImage Capture(PixelRect r)
    {
        var screen = GetDC(IntPtr.Zero);
        var memory = CreateCompatibleDC(screen);
        var bitmap = CreateCompatibleBitmap(screen, r.Width, r.Height);
        var old = SelectObject(memory, bitmap);
        try
        {
            if (!BitBlt(memory, 0, 0, r.Width, r.Height, screen, r.X, r.Y, 0x00CC0020 /* SRCCOPY */))
                throw new InvalidOperationException("BitBlt failed.");
            var info = new BITMAPINFOHEADER
            {
                biSize = Marshal.SizeOf<BITMAPINFOHEADER>(), biWidth = r.Width, biHeight = -r.Height, // top-down
                biPlanes = 1, biBitCount = 32, biCompression = 0
            };
            var pixels = new byte[r.Width * r.Height * 4];
            SelectObject(memory, old);
            if (GetDIBits(memory, bitmap, 0, (uint)r.Height, pixels, ref info, 0) == 0)
                throw new InvalidOperationException("GetDIBits failed.");
            for (var i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
            return new PixelImage(r.Width, r.Height, pixels);
        }
        finally
        {
            DeleteObject(bitmap);
            DeleteDC(memory);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    struct BITMAPINFOHEADER
    {
        public int biSize, biWidth, biHeight;
        public short biPlanes, biBitCount;
        public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
    }

    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr hwnd, ref POINT point);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int w, int h);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int rop);
    [DllImport("gdi32.dll")] static extern int GetDIBits(IntPtr dc, IntPtr bitmap, uint start, uint lines, byte[] bits, ref BITMAPINFOHEADER info, uint usage);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
}

// Production live source: localhost Live Client API + game window capture.
internal sealed class LiveWindowSource(LiveClient client, Func<IntPtr> overlayHandle) : ILiveSource, IDisposable
{
    public string? LastError { get; private set; }

    // Development only: LOLAI_LIVE_FAKE_GAME=<ChampionKey> supplies a SYNTHETIC Mayhem game instead of the API.
    static readonly string? FakeChampion = Environment.GetEnvironmentVariable("LOLAI_LIVE_FAKE_GAME");
    readonly DateTime started = DateTime.UtcNow;

    public async Task<GameSession?> ReadGameAsync(CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(FakeChampion))
            return new GameSession("KIWI", (DateTime.UtcNow - started).TotalSeconds, 0,
                [new("synthetic", "game_character_displayname_" + FakeChampion, "ORDER", true, []),
                 new("synthetic", "game_character_displayname_Brand", "CHAOS", false, [])], 3, null, 0);
        try
        {
            var game = await client.ReadAsync(ct);
            LastError = null;
            return game;
        }
        catch (HttpRequestException e) when (e.InnerException is System.Security.Authentication.AuthenticationException)
        {
            LastError = "本地 API 证书校验失败；可设置 LOLAI_RIOT_TLS=unverified-loopback 后重启（仅本机回环）。";
            return null;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            LastError = null;
            return null;
        }
    }

    public Task<GameFrame?> CaptureAsync(CancellationToken ct)
    {
        var hwnd = GameWindow.Find();
        if (!GameWindow.TryGetClientRect(hwnd, out var rect)) return Task.FromResult<GameFrame?>(null);
        // Dev stand-in (LOLAI_LIVE_FAKE_GAME): Windows may refuse to focus a background-launched window.
        var foreground = GameWindow.IsForeground(hwnd, overlayHandle()) || !string.IsNullOrWhiteSpace(FakeChampion);
        // Only capture while the game is in front, so other windows are never captured.
        if (!foreground) return Task.FromResult<GameFrame?>(new GameFrame(new PixelImage(1, 1, [0, 0, 0, 255]), rect, false));
        return Task.FromResult<GameFrame?>(new GameFrame(GameWindow.Capture(rect), rect, true));
    }

    // Passive click watch: polls the primary button state and cursor position (no hooks, no input
    // sent) only while an augment selection screen is open.
    readonly object clickGate = new();
    readonly List<ScreenClick> clicks = [];
    Timer? clickTimer;
    bool wasDown;

    public void SetClickWatch(bool on)
    {
        lock (clickGate)
        {
            if (on && clickTimer is null) { wasDown = true; clickTimer = new Timer(_ => PollClick(), null, 0, 25); }
            else if (!on && clickTimer is not null) { clickTimer.Dispose(); clickTimer = null; }
        }
    }

    public IReadOnlyList<ScreenClick> TakeClicks()
    {
        lock (clickGate)
        {
            var taken = clicks.ToArray();
            clicks.Clear();
            return taken;
        }
    }

    void PollClick()
    {
        var button = GetSystemMetrics(23 /* SM_SWAPBUTTON */) != 0 ? 0x02 : 0x01;
        var down = (GetAsyncKeyState(button) & 0x8000) != 0;
        lock (clickGate)
        {
            if (down && !wasDown && GetCursorPos(out var p)) clicks.Add(new ScreenClick(p.X, p.Y, DateTimeOffset.UtcNow));
            wasDown = down;
        }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)] struct POINT { public int X, Y; }
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool GetCursorPos(out POINT point);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern int GetSystemMetrics(int index);

    public void Dispose()
    {
        SetClickWatch(false);
        client.Dispose();
    }
}
