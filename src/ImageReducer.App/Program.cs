using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Velopack;

namespace ImageReducer.App;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        VelopackApp.Build().SetAutoApplyOnStartup(false).Run();
        ApplicationUpdates.WaitForSetup();
        AppBuilder.Configure<DesktopApp>().UsePlatformDetect().LogToTrace().StartWithClassicDesktopLifetime(args);
    }
}

internal sealed class DesktopApp : Application
{
    public override void Initialize()
    {
        var theme = new FluentTheme();
        theme.Palettes[ThemeVariant.Light] = new ColorPaletteResources { Accent = MainWindow.LightAccent };
        theme.Palettes[ThemeVariant.Dark] = new ColorPaletteResources { Accent = MainWindow.DarkAccent };
        Styles.Add(theme);
        Resources["CheckBoxMinHeight"] = 30d;
        Styles.Add(new Style(selector => selector.OfType<CheckBox>().Class("compact").Template().OfType<Border>().Name("NormalRectangle"))
        {
            Setters = { new Setter(Border.WidthProperty, 17d), new Setter(Border.HeightProperty, 17d) }
        });
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new MainWindow();
        base.OnFrameworkInitializationCompleted();
    }
}
