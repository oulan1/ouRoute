using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace ouRoute.App.Services;

/// <summary>
/// Registers a single system-wide Win32 hotkey (default Ctrl+Alt+O) to toggle bypass without focusing the window.
/// </summary>
public sealed class GlobalHotkeyService : IDisposable
{
    private const int HotkeyId = 0x51A7;
    private const int WM_HOTKEY = 0x0312;

    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint MOD_NOREPEAT = 0x4000;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    public static readonly string[] Presets = ["Ctrl+Alt+O", "Ctrl+Alt+Z", "Ctrl+Shift+O", "F9"];

    private HwndSource? _source;
    private IntPtr _hwnd;
    private bool _registered;

    public event Action? Pressed;

    public void Attach(Window window)
    {
        _hwnd = new WindowInteropHelper(window).Handle;
        if (_hwnd == IntPtr.Zero) return;
        _source = HwndSource.FromHwnd(_hwnd);
        _source?.AddHook(WndProc);
    }

    public bool Apply(bool enabled, string? gesture)
    {
        Unregister();
        if (!enabled || _hwnd == IntPtr.Zero)
            return true;

        var (mods, vk) = ParseGesture(gesture);
        if (vk == 0)
            return false;

        _registered = RegisterHotKey(_hwnd, HotkeyId, mods | MOD_NOREPEAT, vk);
        return _registered;
    }

    public void Unregister()
    {
        if (_registered && _hwnd != IntPtr.Zero)
        {
            try { UnregisterHotKey(_hwnd, HotkeyId); } catch { }
            _registered = false;
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && wParam.ToInt32() == HotkeyId)
        {
            handled = true;
            Pressed?.Invoke();
        }
        return IntPtr.Zero;
    }

    private static (uint Mods, uint Vk) ParseGesture(string? gesture)
    {
        string g = string.IsNullOrWhiteSpace(gesture) ? "Ctrl+Alt+O" : gesture.Trim();
        uint mods = 0;
        uint vk = 0;

        foreach (string part in g.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (part.ToUpperInvariant())
            {
                case "CTRL":
                case "CONTROL":
                    mods |= MOD_CONTROL;
                    break;
                case "ALT":
                    mods |= MOD_ALT;
                    break;
                case "SHIFT":
                    mods |= MOD_SHIFT;
                    break;
                case "F9":
                    vk = 0x78;
                    break;
                default:
                    if (part.Length == 1 && char.IsLetterOrDigit(part[0]))
                        vk = char.ToUpperInvariant(part[0]);
                    break;
            }
        }

        return (mods, vk);
    }

    public void Dispose()
    {
        Unregister();
        if (_source is not null)
        {
            try { _source.RemoveHook(WndProc); } catch { }
            _source = null;
        }
    }
}
