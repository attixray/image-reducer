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
    private (bool Dark, Color? Seed, string Intensity)? _appliedPalette;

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
            if (_accentPlatformSettings is not null && _state.AccentTheme == "system") ApplyAccentTheme();
        }
        if (Dispatcher.UIThread.CheckAccess()) ApplyIfFollowing();
        else Dispatcher.UIThread.Post(ApplyIfFollowing);
    }

    private Color? AccentSeed(string key) => key switch
    {
        "orange" => Color.Parse("#D47A3D"),
        "blue" => Color.Parse("#487FE3"),
        "teal" => Color.Parse("#30998F"),
        "purple" => Color.Parse("#8A63C5"),
        "rose" => Color.Parse("#CE6384"),
        "gray" => Color.Parse("#808080"),
        "system" => (_accentPlatformSettings ?? PlatformSettings)?.GetColorValues().AccentColor1,
        _ => null
    };

    private Color AccentPreview(string accentKey)
    {
        bool dark = ActualThemeVariant == ThemeVariant.Dark;
        return AccentSeed(accentKey) is { } seed
            ? PrimaryAccent(new HslColor(seed), dark)
            : dark ? DarkAccent : LightAccent;
    }

    private void ApplyAccentTheme()
    {
        bool dark = ActualThemeVariant == ThemeVariant.Dark;
        var seed = AccentSeed(_state.AccentTheme);
        var intensity = _state.ColorIntensity;
        if (_appliedPalette == (dark, seed, intensity)) return;
        bool updateFluentPalette = _appliedPalette is not { } previous || previous.Seed != seed || previous.Intensity != intensity;
        _appliedPalette = (dark, seed, intensity);
        HslColor? hue = seed is { } color ? new HslColor(color) : null;
        _colors.Apply(dark, hue, intensity);
        if (updateFluentPalette && Application.Current is { } app)
        {
            foreach (var fluent in app.Styles.OfType<FluentTheme>())
            {
                SetFluentAccent(fluent, ThemeVariant.Light, WithIntensity(hue is { } light ? PrimaryAccent(light, false) : LightAccent, intensity));
                SetFluentAccent(fluent, ThemeVariant.Dark, WithIntensity(hue is { } night ? PrimaryAccent(night, true) : DarkAccent, intensity));
            }
        }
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
        if (intensity == "high") return color;
        double chroma = intensity == "low" ? .22 : .61;
        double gray = Luminance(color);

        // Mixing in linear RGB preserves the luminance and contrast of the original palette.
        byte Channel(byte channel)
        {
            double linear = gray + chroma * (Linear(channel) - gray);
            double srgb = linear <= .0031308 ? 12.92 * linear : 1.055 * Math.Pow(linear, 1 / 2.4) - .055;
            return (byte)Math.Round(srgb * 255);
        }
        return Color.FromArgb(color.A, Channel(color.R), Channel(color.G), Channel(color.B));
    }

    private sealed partial class Palette
    {
        private Dictionary<IBrush, Color> AccentTints(HslColor source, bool dark)
        {
            Color Tone(double light, double night, double saturation = 1) => Tint(source, dark ? night : light, saturation);
            Color neutral = dark ? Colors.White : Colors.Black;
            Color canvas = Tone(.945, .105, .20);
            Color surface = Tone(.989, .155, .25);
            Color subtle = Tone(.960, .125, .26);
            Color hover = Tone(.915, .245, .30);
            Color pressed = Tone(.868, .296, .33);
            Color active = Tone(.915, .255, .53);
            Color activeHover = Tone(.880, .284, .58);
            Color activePressed = Tone(.835, .310, .60);
            Color[] backgrounds = [canvas, surface, subtle, hover, pressed, active, activeHover, activePressed];
            Color accent = PrimaryAccent(source, dark);
            Color onAccent = dark ? Tint(source, .10, .45) : Colors.White;
            Color band = Tint(source, dark ? .115 : .155, .64);
            Color bandTrack = Tint(source, .305, .48);
            Color onBand = Readable(Tint(source, .965, .22), Colors.White, 4.7, band, bandTrack);
            Color onLime = Tint(source, .10, .48);
            Color lime = Readable(Tint(source, .76), Colors.White, 6, onLime);

            return new()
            {
                [Canvas] = canvas,
                [Surface] = surface,
                [Subtle] = subtle,
                [Line] = Tone(.830, .324, .28),
                [Text] = Readable(Tone(.135, .943, .27), neutral, 4.7, backgrounds),
                [Muted] = Readable(Tone(.365, .780, .30), neutral, 4.65, backgrounds),
                [ButtonHover] = hover,
                [ButtonPressed] = pressed,
                [Accent] = accent,
                [AccentHover] = Readable(Blend(accent, Colors.White, .12), neutral, 4.7, onAccent),
                [AccentPressed] = Readable(Blend(accent, Colors.Black, .12), neutral, 4.7, onAccent),
                [OnAccent] = onAccent,
                [Active] = active,
                [ActiveHover] = activeHover,
                [ActivePressed] = activePressed,
                [ActiveInk] = Readable(Tone(.255, .836, .68), neutral, 4.7, backgrounds),
                [Band] = band,
                [OnBand] = onBand,
                [BandMuted] = Readable(Tint(source, .805, .38), Colors.White, 4.65, band, bandTrack),
                [BandTrack] = bandTrack,
                [Lime] = lime,
                [OnLime] = onLime,
                [LimeHover] = Blend(lime, Colors.White, .23),
                [LimePressed] = Readable(Blend(lime, Colors.Black, .11), Colors.White, 4.7, onLime)
            };
        }
    }
}
