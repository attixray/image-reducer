using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;

namespace ImageReducer.App;

internal sealed partial class MainWindow
{
    private Control BuildAbout(Window owner)
    {
        var source = ActionButton(T("Source code on GitHub"), async () =>
        {
            if (!await owner.Launcher.LaunchUriAsync(new Uri(ApplicationUpdates.Repository)))
                await ShowMessageAsync(T("About"), T("The source repository could not be opened."), owner);
        }, icon: "link");
        source.HorizontalAlignment = HorizontalAlignment.Left;

        return Stack(0,
            PreferenceHeading(T("Image Reducer"), first: true),
            Hint(F("Installed version {0}", ApplicationUpdates.CurrentVersion)),
            new Border { Child = source, Margin = new Thickness(0, 10, 0, 0) },
            PreferenceHeading(T("Licenses")),
            PreferenceRow(T("Image Reducer license"), T("Mozilla Public License 2.0"),
                ActionButton(T("Read license"), () => ShowLicensesAsync(owner, thirdParty: false))),
            Divider(),
            PreferenceRow(T("Third-party licenses"), T("Licenses and notices for bundled components."),
                ActionButton(T("Browse licenses"), () => ShowLicensesAsync(owner, thirdParty: true))));
    }

    private async Task ShowLicensesAsync(Window owner, bool thirdParty)
    {
        var title = T(thirdParty ? "Third-party licenses" : "Image Reducer license");
        var folder = thirdParty ? Path.Combine(AppContext.BaseDirectory, "licenses") : AppContext.BaseDirectory;
        string[] paths;
        try { paths = await Task.Run(() => FindLicenseDocuments(folder, thirdParty)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (owner.IsVisible) await ShowMessageAsync(title, T("This license document could not be read."), owner);
            return;
        }

        if (!owner.IsVisible) return;
        if (paths.Length == 0)
        {
            await ShowMessageAsync(title, T("No license documents are available in this build."), owner);
            return;
        }

        var viewer = new TextBox
        {
            IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, FontSize = 13,
            Foreground = _colors.Text, Background = _colors.Subtle, BorderBrush = _colors.Line,
            Padding = new Thickness(11, 8)
        };
        AutomationProperties.SetName(viewer, T("License text"));
        ScrollViewer.SetVerticalScrollBarVisibility(viewer, ScrollBarVisibility.Auto);
        var loadVersion = 0;
        async Task ReadLicenseAsync(string path)
        {
            var version = ++loadVersion;
            viewer.Text = T("Loading license…");
            string text;
            try
            {
                text = await File.ReadAllTextAsync(path);
                if (thirdParty && path == Path.Combine(folder, "ThirdParty.md"))
                    text = FormatLicenseOverview(text);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                text = T("This license document could not be read.");
            }
            if (version != loadVersion) return;
            viewer.Text = text;
            viewer.CaretIndex = viewer.SelectionStart = viewer.SelectionEnd = 0;
        }

        string Caption(string path) => Path.GetRelativePath(folder, path).Replace('\\', '/') switch
        {
            "LICENSE" => T("Mozilla Public License 2.0"),
            "NOTICE.txt" => T("Application notice"),
            "ThirdParty.md" => T("Third-party overview"),
            var relative => relative
        };
        var label = Hint(T("License document"));
        var chooser = Select(T("License document"), paths[0], path => _ = ReadLicenseAsync(path),
            paths.Select(path => (path, Caption(path))).ToArray());
        AutomationProperties.SetLabeledBy(chooser, label);
        var content = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), RowSpacing = 9 };
        Put(content, Stack(4, label, chooser));
        Put(content, viewer, row: 1);

        var window = NewDialog(title, 800, 570);
        window.Content = DialogLayout(null, null, content, ActionButton(T("Close"), () => CloseAsync(window), primary: true));
        _ = ReadLicenseAsync(paths[0]);
        await window.ShowDialog(owner);
    }

    private static string FormatLicenseOverview(string markdown)
    {
        // The bundled overview uses headings, a two-column notice table, and inline references.
        var text = Regex.Replace(markdown, @"\[([^\]\r\n]+)\]\((https?://[^\s)]+)\)", "$1 ($2)").Replace("`", "");
        var lines = new List<string>();
        foreach (var line in text.ReplaceLineEndings("\n").Split('\n'))
        {
            if (line.StartsWith("| Component |", StringComparison.Ordinal) || line.StartsWith("| --- |", StringComparison.Ordinal))
                continue;
            if (line.StartsWith('|') && line.EndsWith('|') &&
                line.Trim('|').Split('|', StringSplitOptions.TrimEntries) is [var component, var location])
            {
                lines.Add($"• {component}\n  {location}");
                continue;
            }
            lines.Add(line.StartsWith('#') ? line.TrimStart('#').TrimStart() : line);
        }
        return string.Join('\n', lines);
    }

    private static string[] FindLicenseDocuments(string folder, bool thirdParty)
    {
        if (!thirdParty)
            return new[] { Path.Combine(folder, "LICENSE"), Path.Combine(folder, "NOTICE.txt") }.Where(File.Exists).ToArray();
        if (!Directory.Exists(folder)) return [];

        var enumeration = new EnumerationOptions
        {
            RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint
        };
        var overview = Path.Combine(folder, "ThirdParty.md");
        var indexedNotices = ReadNoticeIndex(folder);
        return Directory.EnumerateFiles(folder, "*", enumeration)
            .Where(path =>
            {
                if (indexedNotices is not null)
                {
                    var relative = Path.GetRelativePath(folder, path).Replace('\\', '/');
                    if ((relative.StartsWith("managed/", StringComparison.OrdinalIgnoreCase)
                        || relative.StartsWith("dotnet/", StringComparison.OrdinalIgnoreCase))
                        && !indexedNotices.Contains(relative)) return false;
                }
                var name = Path.GetFileName(path);
                var extension = Path.GetExtension(path);
                return extension.ToLowerInvariant() is ".txt" or ".md"
                    || extension.Length == 0 && (name.Contains("LICENSE", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("COPYING", StringComparison.OrdinalIgnoreCase));
            })
            .OrderBy(path => path != overview)
            .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private sealed record PackageNotices([property: JsonPropertyName("notices")] string[]? Notices);

    private static HashSet<string>? ReadNoticeIndex(string folder)
    {
        var index = Path.Combine(folder, "managed", "packages.json");
        if (!File.Exists(index)) return null;
        try
        {
            return JsonSerializer.Deserialize<PackageNotices[]>(File.ReadAllText(index))?
                .SelectMany(package => package?.Notices ?? [])
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }
}
