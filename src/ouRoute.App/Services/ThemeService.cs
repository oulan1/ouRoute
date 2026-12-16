using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using ouRoute.Shared.Models;
using Color = System.Windows.Media.Color;

namespace ouRoute.App.Services;

/// <summary>
/// Builds a Material Design 3 semantic tonal palette from Windows Accent + Theme (Dark/Light/System)
/// and enables Windows 11 Mica/Acrylic backdrop with safe opaque fallback on Windows 10.
/// </summary>
public static class ThemeService
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
    private const int DWMSBT_MAINWINDOW = 2; // Mica

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("dwmapi.dll", PreserveSig = false)]
    private static extern void DwmGetColorizationColor(out uint pcrColorization, [MarshalAs(UnmanagedType.Bool)] out bool pfOpaqueBlend);

    public static bool IsSystemDarkTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", false);
            var val = key?.GetValue("AppsUseLightTheme");
            if (val is int i)
                return i == 0;
        }
        catch
        {
            // Default to dark
        }

        return true;
    }

    public static Color GetSystemAccentColor()
    {
        try
        {
            DwmGetColorizationColor(out uint argb, out _);
            byte r = (byte)((argb >> 16) & 0xFF);
            byte g = (byte)((argb >> 8) & 0xFF);
            byte b = (byte)(argb & 0xFF);
            var candidate = Color.FromRgb(r, g, b);
            // Guard against near-achromatic or invalid black/white accent reads
            if (GetSaturation(candidate) >= 0.12)
                return candidate;
        }
        catch
        {
            // Fallback below
        }

        return Color.FromRgb(139, 92, 246); // Violet-silver ouForge fallback
    }

    public static bool IsWindows11OrNewer =>
        Environment.OSVersion.Version.Major >= 10 && Environment.OSVersion.Version.Build >= 22000;

    public static bool IsTransparencyEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", false);
            var val = key?.GetValue("EnableTransparency");
            return val is int i ? i == 1 : true;
        }
        catch
        {
            return false;
        }
    }

    public static void ApplyTheme(ThemePreference preference, Window? window = null)
    {
        bool isDark = preference switch
        {
            ThemePreference.Dark => true,
            ThemePreference.Light => false,
            _ => IsSystemDarkTheme()
        };

        var accent = GetSystemAccentColor();
        var (hue, sat, _) = RgbToHsl(accent);
        sat = Math.Clamp(sat, 0.35, 0.78);

        var res = System.Windows.Application.Current.Resources;

        // Material Design 3 semantic tokens
        Color primary = isDark
            ? HslToRgb(hue, Math.Min(0.75, sat), 0.74)
            : HslToRgb(hue, Math.Min(0.80, sat), 0.42);
        Color onPrimary = EnsureContrastText(primary);

        Color primaryContainer = isDark
            ? HslToRgb(hue, sat * 0.65, 0.24)
            : HslToRgb(hue, sat * 0.55, 0.90);
        Color onPrimaryContainer = isDark
            ? HslToRgb(hue, sat * 0.70, 0.92)
            : HslToRgb(hue, sat * 0.75, 0.16);

        bool canUseMica = window is not null && IsWindows11OrNewer && IsTransparencyEnabled();

        // Subtle neutral ramp tinted slightly toward accent (per unslop + M3)
        Color surface = isDark
            ? Color.FromArgb((byte)(canUseMica ? 216 : 255), 11, 11, 14)
            : Color.FromArgb((byte)(canUseMica ? 226 : 255), 247, 247, 250);

        Color surfaceSolid = isDark ? Color.FromRgb(14, 14, 18) : Color.FromRgb(248, 248, 251);
        Color surfaceContainerLow = isDark ? Color.FromRgb(18, 18, 22) : Color.FromRgb(255, 255, 255);
        Color surfaceContainer = isDark ? Color.FromRgb(23, 23, 29) : Color.FromRgb(241, 242, 246);
        Color surfaceContainerHigh = isDark ? Color.FromRgb(31, 31, 39) : Color.FromRgb(233, 234, 240);

        Color onSurface = isDark ? Color.FromRgb(244, 244, 247) : Color.FromRgb(20, 20, 26);
        Color onSurfaceVariant = isDark ? Color.FromRgb(166, 166, 179) : Color.FromRgb(86, 88, 102);
        Color mutedText = isDark ? Color.FromRgb(116, 116, 130) : Color.FromRgb(126, 128, 142);

        Color outlineVariant = isDark
            ? Color.FromArgb(26, 255, 255, 255)   // ~10% hairline
            : Color.FromArgb(22, 16, 16, 24);    // ~8.5% hairline

        Color hoverOverlay = isDark
            ? Color.FromArgb(18, 255, 255, 255)
            : Color.FromArgb(14, 0, 0, 0);

        SetBrush(res, "MdSurfaceBrush", surface);
        SetBrush(res, "MdSurfaceSolidBrush", surfaceSolid);
        SetBrush(res, "MdSurfaceLowBrush", surfaceContainerLow);
        SetBrush(res, "MdSurfaceContainerBrush", surfaceContainer);
        SetBrush(res, "MdSurfaceHighBrush", surfaceContainerHigh);
        SetBrush(res, "MdOnSurfaceBrush", onSurface);
        SetBrush(res, "MdOnSurfaceVariantBrush", onSurfaceVariant);
        SetBrush(res, "MdMutedBrush", mutedText);
        SetBrush(res, "MdPrimaryBrush", primary);
        SetBrush(res, "MdOnPrimaryBrush", onPrimary);
        SetBrush(res, "MdPrimaryContainerBrush", primaryContainer);
        SetBrush(res, "MdOnPrimaryContainerBrush", onPrimaryContainer);
        SetBrush(res, "MdOutlineVariantBrush", outlineVariant);
        SetBrush(res, "MdHoverOverlayBrush", hoverOverlay);

        // Semantic status colors (WCAG readable in both themes)
        SetBrush(res, "MdSuccessBrush", isDark ? Color.FromRgb(74, 222, 128) : Color.FromRgb(22, 163, 74));
        SetBrush(res, "MdWarningBrush", isDark ? Color.FromRgb(250, 204, 21) : Color.FromRgb(202, 138, 4));
        SetBrush(res, "MdErrorBrush", isDark ? Color.FromRgb(248, 113, 113) : Color.FromRgb(220, 38, 38));
        SetBrush(res, "MdErrorContainerBrush", isDark ? Color.FromRgb(56, 24, 28) : Color.FromRgb(254, 226, 226));
        SetBrush(res, "MdBlackDotStrokeBrush", isDark ? Color.FromRgb(210, 210, 220) : Color.FromRgb(24, 24, 28));

        res["IsDarkTheme"] = isDark;

        if (window is not null)
            ApplyWindowBackdrop(window, isDark, canUseMica);
    }

    public static void ApplyWindowBackdrop(Window window, bool isDark, bool useMica)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
            return;

        try
        {
            int darkVal = isDark ? 1 : 0;
            _ = DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkVal, sizeof(int));

            if (IsWindows11OrNewer)
            {
                int backdrop = useMica ? DWMSBT_MAINWINDOW : 1; // 1 = None (opaque fallback)
                _ = DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int));
            }
        }
        catch
        {
            // Safe fallback to opaque surface brush
        }
    }

    private static void SetBrush(ResourceDictionary res, string key, Color color)
    {
        res[key] = new SolidColorBrush(color);
    }

    private static Color EnsureContrastText(Color bg)
    {
        double luminance = (0.2126 * bg.R + 0.7152 * bg.G + 0.0722 * bg.B) / 255.0;
        return luminance > 0.54 ? Color.FromRgb(12, 12, 16) : Color.FromRgb(250, 250, 252);
    }

    private static double GetSaturation(Color c) => RgbToHsl(c).S;

    private static (double H, double S, double L) RgbToHsl(Color c)
    {
        double r = c.R / 255.0;
        double g = c.G / 255.0;
        double b = c.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        double l = (max + min) / 2.0;
        if (Math.Abs(max - min) < 1e-6)
            return (0, 0, l);

        double d = max - min;
        double s = l > 0.5 ? d / (2.0 - max - min) : d / (max + min);
        double h = max == r ? (g - b) / d + (g < b ? 6 : 0)
                 : max == g ? (b - r) / d + 2
                 : (r - g) / d + 4;
        return (h / 6.0, s, l);
    }

    private static Color HslToRgb(double h, double s, double l)
    {
        double q = l < 0.5 ? l * (1 + s) : l + s - l * s;
        double p = 2 * l - q;
        byte r = (byte)Math.Round(Hue2Rgb(p, q, h + 1.0 / 3.0) * 255);
        byte g = (byte)Math.Round(Hue2Rgb(p, q, h) * 255);
        byte b = (byte)Math.Round(Hue2Rgb(p, q, h - 1.0 / 3.0) * 255);
        return Color.FromRgb(r, g, b);
    }

    private static double Hue2Rgb(double p, double q, double t)
    {
        if (t < 0) t += 1;
        if (t > 1) t -= 1;
        if (t < 1.0 / 6.0) return p + (q - p) * 6 * t;
        if (t < 1.0 / 2.0) return q;
        if (t < 2.0 / 3.0) return p + (q - p) * (2.0 / 3.0 - t) * 6;
        return p;
    }
}
