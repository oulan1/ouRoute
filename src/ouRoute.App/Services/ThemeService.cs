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
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_ROUND = 2;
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

    public static (Color Primary, Color Secondary) GetPalettePreviewColors(ThemePalette palette) => palette switch
    {
        ThemePalette.Lavender => (Color.FromRgb(184, 156, 255), Color.FromRgb(64, 48, 108)),
        ThemePalette.Sage => (Color.FromRgb(118, 214, 156), Color.FromRgb(32, 74, 52)),
        ThemePalette.Ocean => (Color.FromRgb(110, 198, 255), Color.FromRgb(28, 66, 98)),
        ThemePalette.Terracotta => (Color.FromRgb(255, 158, 128), Color.FromRgb(94, 45, 34)),
        ThemePalette.Monochrome => (Color.FromRgb(228, 228, 236), Color.FromRgb(56, 56, 66)),
        _ => GetSystemSwatchPair()
    };

    private static (Color Primary, Color Secondary) GetSystemSwatchPair()
    {
        var accent = GetSystemAccentColor();
        var (h, s, _) = RgbToHsl(accent);
        s = Math.Clamp(s, 0.35, 0.78);
        return (HslToRgb(h, s, 0.72), HslToRgb(h, s * 0.60, 0.28));
    }

    public static void ApplyTheme(
        ThemePreference preference,
        Window? window = null,
        ThemePalette palette = ThemePalette.System)
    {
        bool isDark = preference switch
        {
            ThemePreference.Dark => true,
            ThemePreference.Light => false,
            _ => IsSystemDarkTheme()
        };

        var res = System.Windows.Application.Current.Resources;

        bool isMonochrome = palette == ThemePalette.Monochrome;
        Color seed = palette switch
        {
            ThemePalette.Lavender => Color.FromRgb(155, 123, 255),
            ThemePalette.Sage => Color.FromRgb(77, 184, 122),
            ThemePalette.Ocean => Color.FromRgb(59, 164, 232),
            ThemePalette.Terracotta => Color.FromRgb(232, 120, 85),
            ThemePalette.Monochrome => Color.FromRgb(160, 160, 168),
            _ => GetSystemAccentColor()
        };

        var (hue, sat, _) = RgbToHsl(seed);
        sat = isMonochrome ? 0.0 : Math.Clamp(sat, 0.38, 0.78);

        // Material You (M3) semantic tokens
        Color primary = isMonochrome
            ? (isDark ? Color.FromRgb(232, 232, 238) : Color.FromRgb(32, 32, 38))
            : (isDark ? HslToRgb(hue, Math.Min(0.78, sat), 0.76) : HslToRgb(hue, Math.Min(0.82, sat), 0.41));
        Color onPrimary = EnsureContrastText(primary);

        Color primaryContainer = isMonochrome
            ? (isDark ? Color.FromRgb(52, 52, 60) : Color.FromRgb(220, 220, 228))
            : (isDark ? HslToRgb(hue, sat * 0.62, 0.24) : HslToRgb(hue, sat * 0.58, 0.90));
        Color onPrimaryContainer = isMonochrome
            ? (isDark ? Color.FromRgb(242, 242, 247) : Color.FromRgb(20, 20, 26))
            : (isDark ? HslToRgb(hue, sat * 0.70, 0.93) : HslToRgb(hue, sat * 0.75, 0.16));

        bool canUseMica = window is not null && IsWindows11OrNewer && IsTransparencyEnabled();

        // Tonal neutral ramp subtly tinted toward palette hue (pure graphite/paper in Monochrome)
        double neutralSat = isMonochrome ? 0.0 : Math.Min(0.14, sat * 0.18);
        Color surfaceSolid = isDark ? HslToRgb(hue, neutralSat, 0.060) : HslToRgb(hue, neutralSat, 0.975);
        Color surface = Color.FromArgb(
            (byte)(canUseMica ? (isDark ? 216 : 226) : 255),
            surfaceSolid.R, surfaceSolid.G, surfaceSolid.B);

        Color surfaceContainerLow = isDark ? HslToRgb(hue, neutralSat, 0.082) : Color.FromRgb(255, 255, 255);
        Color surfaceContainer = isDark ? HslToRgb(hue, neutralSat, 0.105) : HslToRgb(hue, neutralSat, 0.945);
        Color surfaceContainerHigh = isDark ? HslToRgb(hue, neutralSat, 0.142) : HslToRgb(hue, neutralSat, 0.910);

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
                int cornerPref = DWMWCP_ROUND;
                _ = DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPref, sizeof(int));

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
        static double Linearize(byte c)
        {
            double s = c / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        double luminance = 0.2126 * Linearize(bg.R) + 0.7152 * Linearize(bg.G) + 0.0722 * Linearize(bg.B);
        return luminance > 0.179 ? Color.FromRgb(16, 14, 24) : Color.FromRgb(250, 250, 252);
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
