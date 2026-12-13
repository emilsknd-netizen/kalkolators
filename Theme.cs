using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace Kalkolators;

/// <summary>What the user picked in Settings. Saved to %AppData%\Kalkolators\settings.json.</summary>
public sealed class AppSettings
{
    /// <summary>System, Dark, Light, Black or Midnight.</summary>
    public string Theme { get; set; } = "Dark";
    /// <summary>"#RRGGBB", or "Windows" to follow the Windows accent colour.</summary>
    public string Accent { get; set; } = "#4CC2FF";
    /// <summary>Colour of the boxes and answers drawn in Scan mode.</summary>
    public string ScanColor { get; set; } = "#FF2D2D";
    /// <summary>Keep the window visible in screenshots and screen sharing while in Scan mode.</summary>
    public bool ShowInCapture { get; set; } = true;
    /// <summary>Keep the window on top of other windows (Scan mode always is).</summary>
    public bool Pinned { get; set; }
    /// <summary>Keep the window on top in Scan mode (on by default: clicking the page behind would cover it).</summary>
    public bool ScanPinned { get; set; } = true;
}

/// <summary>
/// The app's colours. Every colour lives in the application resources under a fixed key, and
/// the XAML uses {DynamicResource …}, so switching theme or accent recolours everything at once.
/// Views that build content in code listen to <see cref="Changed"/> and rebuild it.
/// </summary>
public static class Theme
{
    public const string DefaultAccent = "#4CC2FF", DefaultScan = "#FF2D2D";

    public static readonly (string Name, string Label)[] Themes =
    {
        ("System", "Use Windows setting"), ("Dark", "Dark"), ("Light", "Light"), ("Black", "Black"), ("Midnight", "Midnight"),
    };

    public static readonly (string Name, string Hex)[] Accents =
    {
        ("Blue", "#4CC2FF"), ("Indigo", "#8C9EFF"), ("Purple", "#B388FF"), ("Pink", "#FF79C6"), ("Red", "#FF5C5C"),
        ("Orange", "#FF9F43"), ("Yellow", "#F2CC60"), ("Green", "#5BD982"), ("Teal", "#2ED3C6"),
    };

    public static readonly (string Name, string Hex)[] ScanColors =
    {
        ("Red", "#FF2D2D"), ("Orange", "#FF8C1A"), ("Yellow", "#FFD400"), ("Green", "#2EE65C"),
        ("Cyan", "#1AD9FF"), ("Blue", "#3D7BFF"), ("Magenta", "#FF33CC"),
    };

    public static AppSettings Settings { get; private set; } = Load();

    /// <summary>The theme actually in use ("System" resolved to Dark or Light).</summary>
    public static string Current { get; private set; } = "Dark";
    public static bool IsLight => Current == "Light";

    /// <summary>Raised after the colours change.</summary>
    public static event Action? Changed;

    // ---------- brushes for code ----------

    public static Brush B(string key) => (Brush)Application.Current.Resources[key];
    public static Color C(string key) => ((SolidColorBrush)Application.Current.Resources[key]).Color;

    // ---------- palettes ----------

    private static Dictionary<string, Color> Dark() => new()
    {
        ["WindowBg"] = Hex("#202020"), ["TitleBg"] = Hex("#1B1B1B"), ["TitleText"] = Hex("#E0E0E0"),
        ["FrameBorder"] = Hex("#3C3C3C"), ["Surface"] = Hex("#2B2B2B"),
        ["NumBtnBg"] = Hex("#3B3B3B"), ["OpBtnBg"] = Hex("#323232"),
        ["InputBg"] = Hex("#1C1C1C"), ["PlotBg"] = Hex("#1A1A1A"), ["LineBrush"] = Hex("#3A3A3A"),
        ["TextBrush"] = Hex("#FFFFFF"), ["TextSoft"] = Hex("#D0D0D0"), ["TextDim"] = Hex("#9A9A9A"), ["TextFaint"] = Hex("#6A6A6A"),
        ["ErrorBrush"] = Hex("#FF8A8A"), ["GoodBrush"] = Hex("#7EE787"),
        ["HoverOverlay"] = Hex("#FFFFFF"), ["HoverBg"] = Hex("#14FFFFFF"), ["CheckedBg"] = Hex("#1FFFFFFF"),
        ["CaptionHover"] = Hex("#2DFFFFFF"), ["CaptionPressed"] = Hex("#1AFFFFFF"),
        ["Thumb"] = Hex("#4A4A4A"), ["ThumbHover"] = Hex("#666666"), ["ThumbDrag"] = Hex("#7A7A7A"),
        ["GridMinor"] = Hex("#242424"), ["GridMajor"] = Hex("#333333"), ["AxisBrush"] = Hex("#8A8A8A"),
        ["TagBg"] = Hex("#E62B2B2B"), ["PillBg"] = Hex("#E6202020"), ["MarkFill"] = Hex("#FFFFFF"),
        ["NavBackdrop"] = Hex("#99000000"),
    };

    private static Dictionary<string, Color> Light() => new()
    {
        ["WindowBg"] = Hex("#F3F3F3"), ["TitleBg"] = Hex("#E8E8E8"), ["TitleText"] = Hex("#1A1A1A"),
        ["FrameBorder"] = Hex("#C4C4C4"), ["Surface"] = Hex("#FFFFFF"),
        ["NumBtnBg"] = Hex("#FFFFFF"), ["OpBtnBg"] = Hex("#E6E6E6"),
        ["InputBg"] = Hex("#F3F3F3"), ["PlotBg"] = Hex("#FBFBFB"), ["LineBrush"] = Hex("#DADADA"),
        ["TextBrush"] = Hex("#1A1A1A"), ["TextSoft"] = Hex("#333333"), ["TextDim"] = Hex("#6B6B6B"), ["TextFaint"] = Hex("#9E9E9E"),
        ["ErrorBrush"] = Hex("#C42B1C"), ["GoodBrush"] = Hex("#1A7F37"),
        ["HoverOverlay"] = Hex("#000000"), ["HoverBg"] = Hex("#0F000000"), ["CheckedBg"] = Hex("#17000000"),
        ["CaptionHover"] = Hex("#17000000"), ["CaptionPressed"] = Hex("#0D000000"),
        ["Thumb"] = Hex("#C2C2C2"), ["ThumbHover"] = Hex("#A8A8A8"), ["ThumbDrag"] = Hex("#8F8F8F"),
        ["GridMinor"] = Hex("#EFEFEF"), ["GridMajor"] = Hex("#DCDCDC"), ["AxisBrush"] = Hex("#707070"),
        ["TagBg"] = Hex("#F2FFFFFF"), ["PillBg"] = Hex("#F2F3F3F3"), ["MarkFill"] = Hex("#1A1A1A"),
        ["NavBackdrop"] = Hex("#59000000"),
    };

    private static Dictionary<string, Color> Black()
    {
        var p = Dark();
        p["WindowBg"] = Hex("#000000"); p["TitleBg"] = Hex("#000000"); p["FrameBorder"] = Hex("#2A2A2A");
        p["Surface"] = Hex("#121212"); p["NumBtnBg"] = Hex("#1E1E1E"); p["OpBtnBg"] = Hex("#171717");
        p["InputBg"] = Hex("#0A0A0A"); p["PlotBg"] = Hex("#0A0A0A"); p["LineBrush"] = Hex("#2A2A2A");
        p["GridMinor"] = Hex("#141414"); p["GridMajor"] = Hex("#242424");
        p["Thumb"] = Hex("#333333"); p["TagBg"] = Hex("#E6121212"); p["PillBg"] = Hex("#E6000000");
        return p;
    }

    private static Dictionary<string, Color> Midnight()
    {
        var p = Dark();
        p["WindowBg"] = Hex("#141A26"); p["TitleBg"] = Hex("#10151F"); p["TitleText"] = Hex("#DCE3EE");
        p["FrameBorder"] = Hex("#2A3346"); p["Surface"] = Hex("#1C2433");
        p["NumBtnBg"] = Hex("#2A3447"); p["OpBtnBg"] = Hex("#232C3D");
        p["InputBg"] = Hex("#131925"); p["PlotBg"] = Hex("#111722"); p["LineBrush"] = Hex("#2E3850");
        p["TextSoft"] = Hex("#D2DAE6"); p["TextDim"] = Hex("#8E9AB0"); p["TextFaint"] = Hex("#5E6A80");
        p["Thumb"] = Hex("#3A4660"); p["ThumbHover"] = Hex("#4E5C7A"); p["ThumbDrag"] = Hex("#617092");
        p["GridMinor"] = Hex("#19202D"); p["GridMajor"] = Hex("#263045"); p["AxisBrush"] = Hex("#7F8BA3");
        p["TagBg"] = Hex("#E61C2433"); p["PillBg"] = Hex("#E6141A26");
        return p;
    }

    /// <summary>The colours of a theme, for previews and for applying it.</summary>
    public static Dictionary<string, Color> Palette(string name) => name switch
    {
        "Light" => Light(),
        "Black" => Black(),
        "Midnight" => Midnight(),
        "System" => WindowsUsesLight() ? Light() : Dark(),
        _ => Dark(),
    };

    // ---------- applying ----------

    private static bool _listening;

    /// <summary>Puts the current settings' colours into the application resources.</summary>
    public static void Apply()
    {
        Current = Settings.Theme == "System" ? (WindowsUsesLight() ? "Light" : "Dark")
                : Themes.Any(t => t.Name == Settings.Theme) ? Settings.Theme : "Dark";
        var p = Palette(Current);

        var accent = AccentFor(Settings.Accent, IsLight);
        p["AccentBrush"] = accent;
        p["AccentText"] = Luminance(accent) > 0.45 ? Hex("#101010") : Colors.White;
        p["AccentFrame"] = Color.FromArgb(0x99, accent.R, accent.G, accent.B);
        p["AccentSoft"] = Color.FromArgb(0x33, accent.R, accent.G, accent.B);
        p["ScanMark"] = TryHex(Settings.ScanColor, out var scan) ? scan : Hex(DefaultScan);

        var res = Application.Current.Resources;
        foreach (var (key, color) in p)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            res[key] = brush;
        }

        if (!_listening)
        {
            // Follow Windows when it switches light/dark or changes its accent colour.
            _listening = true;
            SystemEvents.UserPreferenceChanged += (_, e) =>
            {
                if (e.Category != UserPreferenceCategory.General && e.Category != UserPreferenceCategory.Color) return;
                if (Settings.Theme == "System" || Settings.Accent == "Windows")
                    Application.Current.Dispatcher.BeginInvoke(Apply);
            };
        }
        Changed?.Invoke();
    }

    /// <summary>Changes a setting, saves it and recolours the app.</summary>
    public static void Update(Action<AppSettings> change)
    {
        change(Settings);
        Save();
        Apply();
    }

    public static void Reset() => Update(s =>
    {
        s.Theme = "Dark";
        s.Accent = DefaultAccent;
        s.ScanColor = DefaultScan;
        s.ShowInCapture = true;
        s.Pinned = false;
        s.ScanPinned = true;
    });

    /// <summary>
    /// The accent as shown: very light accents are darkened on the Light theme and very dark
    /// ones lightened on dark themes, so text in the accent colour stays readable.
    /// </summary>
    public static Color AccentFor(string setting, bool light)
    {
        if (setting == "Windows") return WindowsAccent(light);
        var c = TryHex(setting, out var parsed) ? parsed : Hex(DefaultAccent);
        double l = Luminance(c);
        // Darken until the luminance is about 0.2 (readable on white), lighten very dark ones on dark themes.
        if (light && l > 0.2) return Mix(c, Colors.Black, 1 - Math.Pow(0.2 / l, 1 / 2.2));
        if (!light && l < 0.12) return Mix(c, Colors.White, 0.4);
        return c;
    }

    // ---------- Windows ----------

    public static bool WindowsUsesLight()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int v && v != 0;
        }
        catch { return false; }
    }

    /// <summary>
    /// Windows' accent colour, in the shade Windows itself uses for the given background:
    /// a lighter one on dark themes, a darker one on light.
    /// </summary>
    public static Color WindowsAccent(bool light)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent");
            if (key?.GetValue("AccentPalette") is byte[] pal && pal.Length >= 32)
            {
                int i = light ? 4 : 1; // Dark1 on light backgrounds, Light2 on dark ones
                return Color.FromRgb(pal[i * 4], pal[i * 4 + 1], pal[i * 4 + 2]);
            }
        }
        catch { }
        var g = SystemParameters.WindowGlassColor;
        return Color.FromRgb(g.R, g.G, g.B);
    }

    // ---------- saving ----------

    private static string SettingsPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Kalkolators", "settings.json");

    private static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath)) ?? new AppSettings();
        }
        catch { /* a broken file just means default settings */ }
        return new AppSettings();
    }

    private static void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(Settings, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { /* settings still apply for this session */ }
    }

    // ---------- colour helpers ----------

    public static Color Hex(string s) => (Color)ColorConverter.ConvertFromString(s);

    public static bool TryHex(string? s, out Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(s)) return false;
        s = s.Trim();
        if (!s.StartsWith('#')) s = "#" + s;
        if (s.Length != 7 || !s[1..].All(Uri.IsHexDigit)) return false;
        color = Hex(s);
        return true;
    }

    public static string ToHex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    public static double Luminance(Color c)
    {
        static double Lin(byte v) { double x = v / 255.0; return x <= 0.04045 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4); }
        return 0.2126 * Lin(c.R) + 0.7152 * Lin(c.G) + 0.0722 * Lin(c.B);
    }

    private static Color Mix(Color a, Color b, double t) => Color.FromRgb(
        (byte)Math.Round(a.R + (b.R - a.R) * t), (byte)Math.Round(a.G + (b.G - a.G) * t), (byte)Math.Round(a.B + (b.B - a.B) * t));
}
