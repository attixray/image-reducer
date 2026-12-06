using Avalonia;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;

namespace ImageReducer.App;

internal sealed partial class MainWindow
{
    private IPlatformSettings? _accentPlatformSettings;
    private (string Mode, string Accent, string Intensity)? _appearancePreview;
    private (string Mode, string Accent, string Intensity) Appearance =>
        _appearancePreview ?? (_state.Theme, _state.AccentTheme, _state.ColorIntensity);
    private event Action? AppearancePaletteChanged;
    private (bool Dark, string Theme, Color? SystemSeed, string Intensity)? _appliedPalette;

    private sealed record AccentTone(
        string Accent, string Hover, string Pressed, string OnAccent,
        string Active, string ActiveHover, string ActivePressed, string ActiveInk);

    private sealed record SchemeSpec(
        AccentTone Light, AccentTone Dark,
        string Cta, string CtaHover, string CtaPressed, string OnCta);

    private static readonly IReadOnlyDictionary<string, SchemeSpec> CuratedSchemes = new Dictionary<string, SchemeSpec>
    {
        ["orange"] = new(
            new("#C2410C", "#D95216", "#9A3412", "#FFFFFF", "#FFF1E8", "#FFE4D4", "#FFD6BE", "#C2410C"),
            new("#FB923C", "#FDBA74", "#EA580C", "#1F0D02", "#382012", "#452817", "#52301C", "#FDBA74"),
            "#FB923C", "#FDBA74", "#EA580C", "#1F0D02"),
        ["blue"] = new(
            new("#2563EB", "#3B82F6", "#1D4ED8", "#FFFFFF", "#EBF2FF", "#DBE7FE", "#C7DAFD", "#1D4ED8"),
            new("#60A5FA", "#93C5FD", "#3B82F6", "#08182E", "#16263D", "#1D314F", "#243C61", "#93C5FD"),
            "#60A5FA", "#93C5FD", "#3B82F6", "#08182E"),
        ["teal"] = new(
            new("#0F766E", "#148A81", "#115E59", "#FFFFFF", "#E6F7F5", "#D0EFEA", "#B8E5DE", "#0F766E"),
            new("#2DD4BF", "#5EEAD4", "#14B8A6", "#05201D", "#12312E", "#183E3A", "#1E4D48", "#5EEAD4"),
            "#2DD4BF", "#5EEAD4", "#14B8A6", "#05201D"),
        ["purple"] = new(
            new("#7C3AED", "#8B5CF6", "#6D28D9", "#FFFFFF", "#F2ECFE", "#E6DCFD", "#D8C7FC", "#6D28D9"),
            new("#A78BFA", "#C4B5FD", "#8B5CF6", "#150B2E", "#241C3D", "#2E244E", "#382C5E", "#C4B5FD"),
            "#C084FC", "#D8B4FE", "#A855F7", "#19092E"),
        ["rose"] = new(
            new("#BE123C", "#D91E4B", "#9F1239", "#FFFFFF", "#FDECF0", "#FAD8E0", "#F6C2CE", "#BE123C"),
            new("#FB7185", "#FDA4AF", "#F43F5E", "#26070E", "#381820", "#471F29", "#562632", "#FDA4AF"),
            "#FB7185", "#FDA4AF", "#F43F5E", "#26070E"),
        ["gray"] = new(
            new("#3F3F46", "#52525B", "#27272A", "#FFFFFF", "#EDEDEF", "#E2E2E6", "#D4D4D9", "#27272A"),
            new("#D4D4D8", "#E4E4E7", "#A1A1AA", "#141417", "#29292E", "#333339", "#3D3D45", "#E4E4E7"),
            "#E4E4E7", "#F4F4F5", "#D4D4D8", "#141417")
    };

    private void StartFollowingSystemAccent()
    {
        _accentPlatformSettings = PlatformSettings;
        if (_accentPlatformSettings is not null)
            _accentPlatformSettings.ColorValuesChanged += OnSystemColorsChanged;
    }

    private void StopFollowingSystemAccent()
    {
        if (_accentPlatformSettings is not null)
            _accentPlatformSettings.ColorValuesChanged -= OnSystemColorsChanged;
        _accentPlatformSettings = null;
    }

    private void OnSystemColorsChanged(object? sender, PlatformColorValues values)
    {
        void ApplyIfFollowing()
        {
            if (_accentPlatformSettings is not null && Appearance.Accent == "system") ApplyAccentTheme();
        }
        if (Dispatcher.UIThread.CheckAccess()) ApplyIfFollowing();
        else Dispatcher.UIThread.Post(ApplyIfFollowing);
    }

    private Color? SystemAccentSeed() => (_accentPlatformSettings ?? PlatformSettings)?.GetColorValues().AccentColor1;

    private Color AccentPreview(string accentKey)
    {
        bool dark = ActualThemeVariant == ThemeVariant.Dark;
        var color = CuratedSchemes.TryGetValue(accentKey, out var scheme)
            ? Color.Parse(dark ? scheme.Dark.Accent : scheme.Light.Accent)
            : accentKey == "system" && SystemAccentSeed() is { } seed
                ? PrimaryAccent(new HslColor(seed), dark)
                : dark ? DarkAccent : LightAccent;
        return WithIntensity(color, Appearance.Intensity);
    }

    private void ApplyAccentTheme()
    {
        bool dark = ActualThemeVariant == ThemeVariant.Dark;
        var (_, theme, intensity) = Appearance;
        var systemSeed = theme == "system" ? SystemAccentSeed() : null;
        if (_appliedPalette == (dark, theme, systemSeed, intensity)) return;
        bool updateFluentPalette = _appliedPalette is not { } previous || previous.Theme != theme || previous.SystemSeed != systemSeed || previous.Intensity != intensity;
        _appliedPalette = (dark, theme, systemSeed, intensity);
        HslColor? systemHue = systemSeed is { } color ? new HslColor(color) : null;
        _colors.Apply(dark, theme, systemHue, intensity);
        if (updateFluentPalette && Application.Current is { } app)
        {
            var (lightAccent, darkAccent) = CuratedSchemes.TryGetValue(theme, out var scheme)
                ? (Color.Parse(scheme.Light.Accent), Color.Parse(scheme.Dark.Accent))
                : systemHue is { } hue
                    ? (PrimaryAccent(hue, false), PrimaryAccent(hue, true))
                    : (LightAccent, DarkAccent);
            foreach (var fluent in app.Styles.OfType<FluentTheme>())
            {
                SetFluentAccent(fluent, ThemeVariant.Light, WithIntensity(lightAccent, intensity));
                SetFluentAccent(fluent, ThemeVariant.Dark, WithIntensity(darkAccent, intensity));
            }
        }
        AppearancePaletteChanged?.Invoke();
    }

    private static void SetFluentAccent(FluentTheme fluent, ThemeVariant variant, Color color)
    {
        if (fluent.Palettes.TryGetValue(variant, out var palette) && palette.Accent != color)
            palette.Accent = color;
    }

    private static Color PrimaryAccent(HslColor source, bool dark)
    {
        var ink = dark ? Tint(source, .10, .45) : Colors.White;
        return Readable(Tint(source, dark ? .72 : .34), dark ? Colors.White : Colors.Black, 6, ink);
    }

    private static Color Tint(HslColor source, double lightness, double saturationScale = 1)
    {
        double saturation = source.S < .025 ? 0 : Math.Clamp(source.S, .28, .85);
        return new HslColor(1, source.H, saturation * saturationScale, lightness).ToRgb();
    }

    private static Color Readable(Color color, Color toward, double target, params Color[] backgrounds)
    {
        var surfaces = backgrounds.Select(Luminance).ToArray();
        bool MeetsContrast(Color candidate)
        {
            var ink = Luminance(candidate);
            return surfaces.All(surface => (Math.Max(surface, ink) + .05) / (Math.Min(surface, ink) + .05) >= target);
        }
        if (MeetsContrast(color)) return color;

        // Mix toward the relevant neutral only as far as the least legible surface requires.
        double low = 0, high = 1;
        for (int step = 0; step < 10; step++)
        {
            double weight = (low + high) / 2;
            if (MeetsContrast(Blend(color, toward, weight))) high = weight;
            else low = weight;
        }
        return Blend(color, toward, high);
    }

    private static Color Blend(Color from, Color to, double weight)
    {
        byte Channel(byte a, byte b) => (byte)Math.Round(a + (b - a) * weight);
        return Color.FromRgb(Channel(from.R, to.R), Channel(from.G, to.G), Channel(from.B, to.B));
    }

    private static double Linear(byte channel)
    {
        var srgb = channel / 255.0;
        return srgb <= .04045 ? srgb / 12.92 : Math.Pow((srgb + .055) / 1.055, 2.4);
    }

    private static double Luminance(Color color) => .2126 * Linear(color.R) + .7152 * Linear(color.G) + .0722 * Linear(color.B);

    private static Color WithIntensity(Color color, string intensity)
    {
        if (intensity == "mid") return color;
        double chroma = intensity == "low" ? .42 : 1.22;
        double gray = Luminance(color);

        // Mixing in linear RGB preserves the luminance and contrast of the original palette.
        byte Channel(byte channel)
        {
            double linear = Math.Clamp(gray + chroma * (Linear(channel) - gray), 0, 1);
            double srgb = linear <= .0031308 ? 12.92 * linear : 1.055 * Math.Pow(linear, 1 / 2.4) - .055;
            return (byte)Math.Round(Math.Clamp(srgb, 0, 1) * 255);
        }
        return Color.FromArgb(color.A, Channel(color.R), Channel(color.G), Channel(color.B));
    }

    private sealed partial class Palette
    {
        private Dictionary<IBrush, Color>? ResolveTints(string accentTheme, HslColor? systemHue, bool dark)
        {
            if (CuratedSchemes.TryGetValue(accentTheme, out var scheme))
            {
                var tone = dark ? scheme.Dark : scheme.Light;
                return new()
                {
                    [Accent] = Color.Parse(tone.Accent),
                    [AccentHover] = Color.Parse(tone.Hover),
                    [AccentPressed] = Color.Parse(tone.Pressed),
                    [OnAccent] = Color.Parse(tone.OnAccent),
                    [Active] = Color.Parse(tone.Active),
                    [ActiveHover] = Color.Parse(tone.ActiveHover),
                    [ActivePressed] = Color.Parse(tone.ActivePressed),
                    [ActiveInk] = Color.Parse(tone.ActiveInk),
                    [Lime] = Color.Parse(scheme.Cta),
                    [LimeHover] = Color.Parse(scheme.CtaHover),
                    [LimePressed] = Color.Parse(scheme.CtaPressed),
                    [OnLime] = Color.Parse(scheme.OnCta)
                };
            }
            return systemHue is { } source ? AccentTints(source, dark) : null;
        }

        private Dictionary<IBrush, Color> AccentTints(HslColor source, bool dark)
        {
            Color Tone(double light, double night, double saturation = 1) => Tint(source, dark ? night : light, saturation);
            Color neutral = dark ? Colors.White : Colors.Black;
            Color canvas = dark ? Color.Parse("#141619") : Color.Parse("#F4F5F7");
            Color surface = dark ? Color.Parse("#1E2024") : Color.Parse("#FFFFFF");
            Color subtle = dark ? Color.Parse("#181A1E") : Color.Parse("#ECEEF2");
            Color active = Tone(.935, .175, .42);
            Color activeHover = Tone(.895, .215, .48);
            Color activePressed = Tone(.850, .255, .52);
            Color[] backgrounds = [canvas, surface, subtle, active, activeHover, activePressed];
            Color accent = PrimaryAccent(source, dark);
            Color onAccent = dark ? Tint(source, .08, .45) : Colors.White;
            Color onLime = Tint(source, .08, .45);
            Color lime = Readable(Tint(source, .72), Colors.White, 6, onLime);

            return new()
            {
                [Accent] = accent,
                [AccentHover] = Readable(Blend(accent, Colors.White, .14), neutral, 4.7, onAccent),
                [AccentPressed] = Readable(Blend(accent, Colors.Black, .14), neutral, 4.7, onAccent),
                [OnAccent] = onAccent,
                [Active] = active,
                [ActiveHover] = activeHover,
                [ActivePressed] = activePressed,
                [ActiveInk] = Readable(Tone(.34, .80, .85), neutral, 4.7, backgrounds),
                [Lime] = lime,
                [OnLime] = onLime,
                [LimeHover] = Blend(lime, Colors.White, .20),
                [LimePressed] = Readable(Blend(lime, Colors.Black, .12), Colors.White, 4.7, onLime)
            };
        }
    }
}
