using System.Globalization;
using System.Resources;
using System.Text.Json;
using ImageReducer.Batch;
using static ImageReducer.App.ProfileNames;

namespace ImageReducer.App;

internal sealed record ProfileEntry(ProcessingProfile Rules, bool Recursive = true, bool RecycleOther = false,
    bool MoveOtherImages = true, bool MoveOtherFiles = false)
{
    internal static ProfileEntry FromPreset(ProcessingProfile profile) => new(profile,
        MoveOtherImages: profile.TransferOtherImages, MoveOtherFiles: profile.TransferOtherFiles);
}

internal static class ProfileNames
{
    internal const int MaximumLength = 80;

    internal static bool SameName(string? left, string? right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    internal static string NextAvailable(string name, Func<string, bool> exists)
    {
        var suffixStart = name.LastIndexOf(" (", StringComparison.Ordinal);
        if (suffixStart > 0 && name.EndsWith(')') && int.TryParse(name.AsSpan(suffixStart + 2, name.Length - suffixStart - 3),
                NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= 2)
            name = name[..suffixStart];

        for (var copy = 2; ; copy++)
        {
            var suffix = " (" + copy.ToString(CultureInfo.InvariantCulture) + ")";
            var length = Math.Min(name.Length, MaximumLength - suffix.Length);
            if (length < name.Length && char.IsHighSurrogate(name[length - 1])) length--;
            var candidate = name[..length].TrimEnd() + suffix;
            if (!exists(candidate)) return candidate;
        }
    }
}

internal sealed class AppState
{
    private const string DefaultAccentTheme = "orange";
    private const string DefaultColorIntensity = "mid";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly string StatePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ImageReducer", "settings.json");
    internal static string? PicturesFolder => Environment.GetFolderPath(Environment.SpecialFolder.MyPictures,
        Environment.SpecialFolderOption.DoNotVerify) is { Length: > 0 } path ? path : null;

    public int Version { get; init; } = 1;
    public List<ProfileEntry> Profiles { get; init; } = [];
    public string? ActiveProfile { get; set; }
    public string Theme { get; set; } = "system";
    public string AccentTheme { get; set; } = DefaultAccentTheme;
    public string ColorIntensity { get; set; } = DefaultColorIntensity;
    public bool RememberInputFolder { get; set; } = true;
    public bool RememberOutputFolder { get; set; } = true;
    public bool RememberSourcesPanelState { get; set; } = true;
    public bool RememberFileHandlingPanelState { get; set; } = true;
    public bool SourcesPanelExpanded { get; set; } = true;
    public bool FileHandlingPanelExpanded { get; set; } = true;
    public bool FixMismatchedExtensions { get; set; }
    public string? FixedInputFolder { get; set; }
    public string? FixedOutputFolder { get; set; }
    public string LastMode { get; set; } = "copy";
    public string? LastSource { get; set; }
    public string? LastOutput { get; set; }
    public bool Background { get; set; }
    public bool LimitCpuCores { get; set; }
    public int? MaxCpuCores { get; set; }
    public bool PreventSleep { get; set; } = true;

    internal static AppState Load(out string? notice)
    {
        notice = null;
        try
        {
            if (!File.Exists(StatePath)) return new();
            using var document = JsonDocument.Parse(File.ReadAllText(StatePath));
            var settings = document.RootElement;
            var loaded = settings.Deserialize<AppState>(JsonOptions);
            if (loaded is not { Version: 1 } || loaded.Profiles is null || loaded.Profiles.Any(profile =>
                profile?.Rules is not { Name.Length: > 0 }))
                throw new JsonException(UiText.Get("The settings version or profile data is invalid."));
            if (settings.TryGetProperty("RememberFolders", out var legacyPreference))
            {
                var remember = legacyPreference.Deserialize<bool>();
                if (!settings.TryGetProperty(nameof(RememberInputFolder), out _))
                    loaded.RememberInputFolder = remember;
                if (!settings.TryGetProperty(nameof(RememberOutputFolder), out _))
                    loaded.RememberOutputFolder = remember;
            }
            if (loaded.ColorIntensity == "grayscale")
                loaded.AccentTheme = "gray";
            if (loaded.AccentTheme is not ("green" or "orange" or "blue" or "teal" or "purple" or "rose" or "gray" or "system"))
                loaded.AccentTheme = DefaultAccentTheme;
            loaded.ColorIntensity = loaded.ColorIntensity switch
            {
                "high" or "standard" => "high",
                "low" or "muted" => "low",
                _ => DefaultColorIntensity
            };
            loaded.ReconcileBuiltInProfiles();
            return loaded;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            notice = string.Format(UiText.Get("Saved settings could not be loaded. {0}"), exception.Message);
            return new();
        }
    }

    private void ReconcileBuiltInProfiles()
    {
        var builtIn = Presets.All.ToDictionary(profile => profile.Name, ProfileEntry.FromPreset, StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(builtIn.Keys.Concat(Profiles.Select(profile => profile.Rules.Name)), StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < Profiles.Count;)
        {
            var custom = Profiles[i];
            if (!builtIn.TryGetValue(custom.Rules.Name, out var preset)) { i++; continue; }
            var active = SameName(ActiveProfile, custom.Rules.Name);
            var normalized = custom with { Rules = custom.Rules with { Name = preset.Rules.Name } };
            if (normalized == preset)
            {
                Profiles.RemoveAt(i);
                if (active) ActiveProfile = preset.Rules.Name;
            }
            else
            {
                var name = NextAvailable(custom.Rules.Name, names.Contains);
                names.Add(name);
                Profiles[i++] = custom with { Rules = custom.Rules with { Name = name } };
                if (active) ActiveProfile = name;
            }
        }
    }

    internal void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(StatePath)!);
        var temporary = StatePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(this, JsonOptions));
            File.Move(temporary, StatePath, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}

internal static class UiText
{
    private static readonly ResourceManager Resources = new("ImageReducer.App.Strings", typeof(UiText).Assembly);

    internal static string Get(string english) => Resources.GetString(english) ?? english;
}
