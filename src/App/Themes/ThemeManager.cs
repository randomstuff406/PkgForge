using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace PkgForge.App.Themes;

/// <summary>One selectable look.</summary>
public sealed class ThemeInfo
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Description { get; init; }
    public bool IsDark { get; init; } = true;
    // Window backdrop: a three-stop diagonal gradient
    public required string Bg1 { get; init; }
    public required string Bg2 { get; init; }
    public required string Bg3 { get; init; }
    /// <summary>Soft light blobs painted behind the content.</summary>
    public required string GlowA { get; init; }
    public required string GlowB { get; init; }
    public required string Surface { get; init; }
    public required string Surface2 { get; init; }
    public required string Hover { get; init; }
    public required string Border { get; init; }
    public required string Text { get; init; }
    public required string Muted { get; init; }
    public required string Faint { get; init; }
    public required string Accent { get; init; }
    public required string AccentHover { get; init; }
    public required string OnAccent { get; init; }
    public required string Input { get; init; }
    public required string Popup { get; init; }
    public string Danger { get; init; } = "#FF5C6C";
    public string Success { get; init; } = "#3DDC97";
    public string Warning { get; init; } = "#FFC857";

    public Brush Swatch1 => ThemeManager.Brush(Bg2);
    public Brush Swatch2 => ThemeManager.Brush(Accent);
    public Brush Swatch3 => ThemeManager.Brush(Text);
}

/// <summary>Builds and swaps the application-wide brush set. Views reference brushes with DynamicResource.</summary>
public static class ThemeManager
{
    public const string Auto = "auto";

    public static readonly IReadOnlyList<ThemeInfo> Themes = new[]
    {
        new ThemeInfo
        {
            Id = "ps5-dark", Name = "Console Dark", Description = "Deep black with cool white light, like a PS5 home screen at night",
            Bg1 = "#07080C", Bg2 = "#0E1220", Bg3 = "#06070A", GlowA = "#552F7DF6", GlowB = "#3038B6FF",
            Surface = "#12FFFFFF", Surface2 = "#1CFFFFFF", Hover = "#2AFFFFFF", Border = "#26FFFFFF",
            Text = "#FFFFFF", Muted = "#C2C7D3", Faint = "#858B9B",
            Accent = "#2F7DF6", AccentHover = "#5B9BFF", OnAccent = "#FFFFFF", Input = "#1AFFFFFF", Popup = "#171A24",
        },
        new ThemeInfo
        {
            Id = "ps5-light", Name = "Console White", Description = "Bright and clean, after the white console shell", IsDark = false,
            Bg1 = "#F6F8FC", Bg2 = "#E8EDF6", Bg3 = "#F2F4F9", GlowA = "#402F7DF6", GlowB = "#30A9C8FF",
            Surface = "#C8FFFFFF", Surface2 = "#F0FFFFFF", Hover = "#12000000", Border = "#1F0B1220",
            Text = "#0E1218", Muted = "#48505E", Faint = "#7B8494",
            Accent = "#0B5ED7", AccentHover = "#2F7DF6", OnAccent = "#FFFFFF", Input = "#FFFFFFFF", Popup = "#FFFFFF",
            Danger = "#D92D3A", Success = "#168A55", Warning = "#A8690C",
        },
        new ThemeInfo
        {
            Id = "ps4-blue", Name = "Dynamic Blue", Description = "The flowing blue of the PS4 dynamic menu",
            Bg1 = "#061A4A", Bg2 = "#0F3D9C", Bg3 = "#07255F", GlowA = "#5C4FC3F7", GlowB = "#40FFFFFF",
            Surface = "#1AFFFFFF", Surface2 = "#26FFFFFF", Hover = "#36FFFFFF", Border = "#33FFFFFF",
            Text = "#FFFFFF", Muted = "#D2DEF8", Faint = "#9DB2E3",
            Accent = "#5CC8FA", AccentHover = "#8EDBFF", OnAccent = "#041B4D", Input = "#22FFFFFF", Popup = "#0C2C74",
        },
        new ThemeInfo
        {
            Id = "oled", Name = "OLED Black", Description = "True black with a violet edge, easy on OLED panels",
            Bg1 = "#000000", Bg2 = "#000000", Bg3 = "#000000", GlowA = "#338B5CF6", GlowB = "#1AEC4899",
            Surface = "#0FFFFFFF", Surface2 = "#17FFFFFF", Hover = "#24FFFFFF", Border = "#22FFFFFF",
            Text = "#F4F4F5", Muted = "#B4B4BC", Faint = "#7A7A85",
            Accent = "#8B5CF6", AccentHover = "#A78BFA", OnAccent = "#FFFFFF", Input = "#14FFFFFF", Popup = "#0E0E12",
        },
        new ThemeInfo
        {
            Id = "ember", Name = "Ember", Description = "Warm dusk tones with an orange spark",
            Bg1 = "#140A12", Bg2 = "#2A1320", Bg3 = "#100810", GlowA = "#55FF7A45", GlowB = "#33FF3D71",
            Surface = "#12FFFFFF", Surface2 = "#1CFFFFFF", Hover = "#2AFFFFFF", Border = "#26FFFFFF",
            Text = "#FFF7F2", Muted = "#D9C6C0", Faint = "#9A8580",
            Accent = "#FF7A45", AccentHover = "#FF9A70", OnAccent = "#1A0A05", Input = "#1AFFFFFF", Popup = "#22121B",
        },
        new ThemeInfo
        {
            Id = "aurora", Name = "Aurora", Description = "Teal and green light over a dark sky",
            Bg1 = "#04121A", Bg2 = "#0A2A33", Bg3 = "#050F16", GlowA = "#552DD4BF", GlowB = "#3360A5FA",
            Surface = "#12FFFFFF", Surface2 = "#1CFFFFFF", Hover = "#2AFFFFFF", Border = "#26FFFFFF",
            Text = "#F1FFFC", Muted = "#BFD9D4", Faint = "#7F9C97",
            Accent = "#2DD4BF", AccentHover = "#5EEAD4", OnAccent = "#04221E", Input = "#1AFFFFFF", Popup = "#0B2229",
        },
    };

    public static string CurrentId { get; private set; } = "ps5-dark";
    public static ThemeInfo Current { get; private set; } = Themes[0];
    public static event Action? Changed;

    /// <summary>Applies a theme by ID; "auto" follows the Windows light/dark setting.</summary>
    public static void Apply(string? id)
    {
        id = string.IsNullOrWhiteSpace(id) ? Auto : id;
        CurrentId = id;
        string resolved = id == Auto ? (WindowsPrefersLight() ? "ps5-light" : "ps5-dark") : id;
        var theme = Themes.FirstOrDefault(t => t.Id == resolved) ?? Themes[0];
        Current = theme;
        var app = Application.Current;
        if (app == null) return;
        var r = app.Resources;

        var bg = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
        bg.GradientStops.Add(new GradientStop(Color(theme.Bg1), 0));
        bg.GradientStops.Add(new GradientStop(Color(theme.Bg2), 0.55));
        bg.GradientStops.Add(new GradientStop(Color(theme.Bg3), 1));
        bg.Freeze();
        r["WindowBg"] = bg;
        r["GlowABrush"] = Radial(theme.GlowA);
        r["GlowBBrush"] = Radial(theme.GlowB);

        Set(r, "Surface", theme.Surface);
        Set(r, "Surface2", theme.Surface2);
        Set(r, "Hover", theme.Hover);
        Set(r, "Border", theme.Border);
        Set(r, "Text", theme.Text);
        Set(r, "Muted", theme.Muted);
        Set(r, "Faint", theme.Faint);
        Set(r, "Accent", theme.Accent);
        Set(r, "AccentHover", theme.AccentHover);
        Set(r, "OnAccent", theme.OnAccent);
        Set(r, "Input", theme.Input);
        Set(r, "Popup", theme.Popup);
        Set(r, "Danger", theme.Danger);
        Set(r, "Success", theme.Success);
        Set(r, "Warning", theme.Warning);

        var accent = Color(theme.Accent);
        r["AccentSoftBrush"] = Frozen(System.Windows.Media.Color.FromArgb(0x33, accent.R, accent.G, accent.B));
        r["AccentFaintBrush"] = Frozen(System.Windows.Media.Color.FromArgb(0x1A, accent.R, accent.G, accent.B));
        var danger = Color(theme.Danger);
        r["DangerSoftBrush"] = Frozen(System.Windows.Media.Color.FromArgb(0x26, danger.R, danger.G, danger.B));
        var warning = Color(theme.Warning);
        r["WarningSoftBrush"] = Frozen(System.Windows.Media.Color.FromArgb(0x26, warning.R, warning.G, warning.B));
        var success = Color(theme.Success);
        r["SuccessSoftBrush"] = Frozen(System.Windows.Media.Color.FromArgb(0x26, success.R, success.G, success.B));

        // Fades the hero artwork into the panel below it
        var hero = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        var b2 = Color(theme.Bg2);
        hero.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0x30, b2.R, b2.G, b2.B), 0));
        hero.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0xB0, b2.R, b2.G, b2.B), 0.6));
        hero.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0xF2, b2.R, b2.G, b2.B), 1));
        hero.Freeze();
        r["HeroFade"] = hero;
        r["IsDarkTheme"] = theme.IsDark;
        Changed?.Invoke();
    }

    private static void Set(ResourceDictionary r, string name, string hex)
    {
        var c = Color(hex);
        r[name + "Color"] = c;
        r[name + "Brush"] = Frozen(c);
    }

    private static Brush Radial(string hex)
    {
        var c = Color(hex);
        var b = new RadialGradientBrush();
        b.GradientStops.Add(new GradientStop(c, 0));
        b.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb((byte)(c.A / 3), c.R, c.G, c.B), 0.5));
        b.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0, c.R, c.G, c.B), 1));
        b.Freeze();
        return b;
    }

    public static Color Color(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    public static Brush Brush(string hex) => Frozen(Color(hex));

    private static SolidColorBrush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static bool WindowsPrefersLight()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int v && v != 0;
        }
        catch
        {
            return false;
        }
    }
}
